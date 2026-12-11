using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;

namespace CS2A.Helper.Desktop.Services;

public sealed class TelegramMonitorService : IDisposable
{
    private const string ChannelUsername = "@promo_runs";
    private readonly PromoActivationService _promo;
    private readonly AppLogger _logger;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pending = new();
    private readonly HashSet<string> _processedMessages = new(StringComparer.Ordinal);
    private readonly object _processedLock = new();
    private IntPtr _client;
    private CancellationTokenSource? _readerCts;
    private Task? _readerTask;
    private long _chatId;
    private int _apiId;
    private string _apiHash = "";
    private string _phone = "";
    private string _mirror = "cs2a.run";
    private int _interval = 1;
    private int _scanDays = 7;
    private bool _monitoring;
    private bool _parametersSent;
    private bool _channelSearchStarted;
    private string _databaseKey = "";

    public event Action<string>? StatusChanged;
    public event Action<string>? CodeFound;
    public bool IsReady { get; private set; }
    public bool IsMonitoring => _monitoring;

    public TelegramMonitorService(PromoActivationService promo, AppLogger logger)
    {
        _promo = promo;
        _logger = logger;
    }

    public async Task StartAsync(int apiId, string apiHash, string phone, string mirror, int intervalSeconds, int scanDays, bool startMonitoring, CancellationToken cancellationToken = default)
    {
        if (apiId <= 0 || string.IsNullOrWhiteSpace(apiHash) || string.IsNullOrWhiteSpace(phone))
            throw new ArgumentException("Для Telegram нужны API ID, API Hash и номер телефона.");

        await StopAsync();
        _apiId = apiId;
        _apiHash = apiHash.Trim();
        _phone = phone.Trim();
        _mirror = mirror;
        _interval = Math.Clamp(intervalSeconds, 1, 86400);
        _scanDays = Math.Clamp(scanDays, 1, 36500);
        _monitoring = startMonitoring;
        _parametersSent = false;
        _channelSearchStarted = false;
        IsReady = false;
        _chatId = 0;

        try
        {
            Directory.CreateDirectory(SessionFolder);
            _databaseKey = LocalSecretStore.Load("telegram-database-key");
            if (string.IsNullOrWhiteSpace(_databaseKey))
            {
                _databaseKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                LocalSecretStore.Save("telegram-database-key", _databaseKey);
            }

            var verbosityRequest = Utf8("{\"@type\":\"setLogVerbosityLevel\",\"new_verbosity_level\":0}");
            try { TDJson.td_json_client_execute(IntPtr.Zero, verbosityRequest); }
            finally { Marshal.FreeHGlobal(verbosityRequest); }
            _client = TDJson.td_json_client_create();
            if (_client == IntPtr.Zero) throw new InvalidOperationException("TDLib не создала клиент.");

            _readerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _readerTask = Task.Factory.StartNew(
                () => ReceiveLoop(_readerCts.Token),
                _readerCts.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            Publish("Подключаюсь к Telegram…");
        }
        catch (Exception ex)
        {
            Publish($"Не удалось запустить Telegram: {ex.Message}");
            throw;
        }
    }

    public async Task SubmitCodeAsync(string code, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("Введите код Telegram.");
        await SendAsync("checkAuthenticationCode", new { code = code.Trim() }, token);
    }

    public async Task SubmitPasswordAsync(string password, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Введите пароль 2FA.");
        await SendAsync("checkAuthenticationPassword", new { password }, token);
    }

    public async Task ScanHistoryAsync(CancellationToken token = default)
    {
        if (!IsReady || _chatId == 0) { Publish("Сначала подключите Telegram и дождитесь поиска канала."); return; }
        Publish($"Проверяю историю канала за {_scanDays} дн.…");
        var cutoff = DateTimeOffset.UtcNow.AddDays(-_scanDays).ToUnixTimeSeconds();
        var fromId = 0L;
        var scanned = 0;
        var pages = 0;

        try
        {
            while (!token.IsCancellationRequested && pages++ < 100)
            {
                var response = await SendAsync("getChatHistory", new
                {
                    chat_id = _chatId,
                    from_message_id = fromId,
                    offset = 0,
                    limit = 100,
                    only_local = false
                }, token);

                if (GetType(response) == "error")
                    throw new InvalidOperationException(ReadString(response, "message", "ошибка чтения истории"));

                if (!response.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() == 0)
                    break;

                long oldestId = long.MaxValue;
                long oldestDate = long.MaxValue;
                foreach (var message in messages.EnumerateArray())
                {
                    var date = ReadLong(message, "date");
                    var id = ReadLong(message, "id");
                    if (id > 0) oldestId = Math.Min(oldestId, id);
                    if (date > 0) oldestDate = Math.Min(oldestDate, date);
                    scanned++;
                    if (date >= cutoff)
                        await ProcessMessageAsync(message, true, token);
                }

                Publish($"История: просмотрено {scanned:N0} сообщений · страница {pages}/100");
                if (oldestId == long.MaxValue || oldestDate < cutoff || oldestId == fromId) break;
                fromId = oldestId;
            }

            Publish($"Проверка истории завершена · просмотрено {scanned:N0} сообщений");
            _logger.Write("promo", $"Проверка истории Telegram завершена: {scanned} сообщений", "ok");
        }
        catch (OperationCanceledException) { Publish("Проверка истории остановлена."); }
        catch (Exception ex) { Publish($"Ошибка проверки истории: {ex.Message}"); _logger.Write("promo", ex.Message, "bad"); }
    }

    public void SetMonitoring(bool enabled)
    {
        _monitoring = enabled;
        Publish(enabled ? "Мониторинг Telegram включён." : "Мониторинг Telegram приостановлен.");
    }

    public async Task StopAsync()
    {
        _monitoring = false;
        IsReady = false;
        var client = _client;
        _readerCts?.Cancel();

        if (_readerTask is not null)
        {
            try { await _readerTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }

        _client = IntPtr.Zero;
        if (client != IntPtr.Zero)
        {
            try { TDJson.td_json_client_destroy(client); } catch { }
        }

        _readerCts?.Dispose();
        _readerCts = null;
        _readerTask = null;
        _chatId = 0;
        _pending.Clear();
        Publish("Telegram отключён.");
    }

    private void ReceiveLoop(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && _client != IntPtr.Zero)
            {
                var ptr = TDJson.td_json_client_receive(_client, 0.5);
                if (ptr == IntPtr.Zero) continue;
                var json = Marshal.PtrToStringUTF8(ptr);
                if (string.IsNullOrWhiteSpace(json)) continue;

                JsonDocument doc;
                try { doc = JsonDocument.Parse(json); }
                catch (JsonException) { continue; }

                var root = doc.RootElement.Clone();
                doc.Dispose();

                var extra = ReadString(root, "@extra", "");
                if (!string.IsNullOrEmpty(extra) && _pending.TryRemove(extra, out var completion))
                {
                    completion.TrySetResult(root.GetRawText());
                    continue;
                }

                var type = GetType(root);
                if (type.StartsWith("update", StringComparison.Ordinal))
                    _ = Task.Run(() => HandleUpdateAsync(root, token), token);
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) Publish($"Соединение Telegram прервано: {ex.Message}");
        }
    }

    private async Task HandleUpdateAsync(JsonElement update, CancellationToken token)
    {
        try
        {
            var type = GetType(update);
            if (type == "updateAuthorizationState")
            {
                if (!update.TryGetProperty("authorization_state", out var state)) return;
                await HandleAuthorizationStateAsync(state, token);
            }
            else if (type == "updateNewMessage" && update.TryGetProperty("message", out var message))
            {
                if (ReadLong(message, "chat_id") == _chatId && _monitoring)
                    await ProcessMessageAsync(message, false, token);
            }
            else if ((type == "updateMessageEdited" || type == "updateMessageContent") && ReadLong(update, "chat_id") == _chatId && _monitoring)
            {
                var messageId = ReadLong(update, "message_id");
                var fetchedMessage = await SendAsync("getMessage", new { chat_id = _chatId, message_id = messageId }, token);
                await ProcessMessageAsync(fetchedMessage, false, token);
            }
            else if (type == "updateConnectionState")
            {
                Publish("Telegram: " + GetType(update.TryGetProperty("state", out var s) ? s : default));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.Write("promo", $"Ошибка Telegram update: {ex.Message}", "bad"); }
    }

    private async Task HandleAuthorizationStateAsync(JsonElement state, CancellationToken token)
    {
        var stateType = GetType(state);
        switch (stateType)
        {
            case "authorizationStateWaitTdlibParameters":
                if (_parametersSent) return;
                _parametersSent = true;
                Directory.CreateDirectory(Path.Combine(SessionFolder, "files"));
                await SendAsync("setTdlibParameters", new
                {
                    database_directory = SessionFolder,
                    files_directory = Path.Combine(SessionFolder, "files"),
                    use_file_database = true,
                    use_chat_info_database = true,
                    use_message_database = true,
                    use_secret_chats = false,
                    api_id = _apiId,
                    api_hash = _apiHash,
                    system_language_code = "ru",
                    device_model = "Windows PC",
                    system_version = Environment.OSVersion.VersionString,
                    application_version = "0.2.0",
                    database_encryption_key = _databaseKey
                }, token);
                break;
            case "authorizationStateWaitPhoneNumber":
                await SendAsync("setAuthenticationPhoneNumber", new { phone_number = _phone }, token);
                Publish("Telegram отправил запрос авторизации на номер.");
                break;
            case "authorizationStateWaitCode":
                Publish("Telegram подключён к серверу. Введите код из SMS/Telegram.");
                break;
            case "authorizationStateWaitPassword":
                Publish("Требуется пароль двухэтапной аутентификации.");
                break;
            case "authorizationStateReady":
                IsReady = true;
                Publish("Аккаунт Telegram авторизован · ищу канал мониторинга…");
                await FindChannelAsync(token);
                break;
            case "authorizationStateLoggingOut":
                Publish("Выход из Telegram…");
                break;
            case "authorizationStateClosed":
                IsReady = false;
                Publish("Сессия Telegram закрыта.");
                break;
        }
    }

    private async Task FindChannelAsync(CancellationToken token)
    {
        if (_channelSearchStarted) return;
        _channelSearchStarted = true;
        try
        {
            var chat = await SendAsync("searchPublicChat", new { username = ChannelUsername }, token);
            if (GetType(chat) == "error")
                throw new InvalidOperationException(ReadString(chat, "message", "канал не найден"));

            _chatId = ReadLong(chat, "id");
            if (_chatId == 0) throw new InvalidOperationException("Telegram не вернул ID канала.");
            await SendAsync("openChat", new { chat_id = _chatId }, token);
            Publish(_monitoring ? "Канал подключён · мониторинг активен." : "Telegram подключён · канал готов.");
            _logger.Write("promo", "Telegram-сессия авторизована, канал подключён", "ok");
        }
        catch (Exception ex)
        {
            _channelSearchStarted = false;
            Publish($"Не удалось открыть канал: {ex.Message}");
            _logger.Write("promo", ex.Message, "bad");
        }
    }

    private async Task ProcessMessageAsync(JsonElement message, bool fromHistory, CancellationToken token)
    {
        var messageId = ReadLong(message, "id");
        var chatId = ReadLong(message, "chat_id");
        if (chatId != _chatId) return;

        var (body, entities) = ReadFormattedText(message);
        var codes = PromoCodeParser.Extract(body, entities);
        foreach (var code in codes)
        {
            var messageKey = $"{messageId}:{code}";
            lock (_processedLock)
            {
                if (!_processedMessages.Add(messageKey)) continue;
                if (_processedMessages.Count > 5000) _processedMessages.Clear();
            }

            var jwt = CredentialStore.Load();
            var profileId = CredentialStore.GetActiveAccount()?.Id;
            if (string.IsNullOrWhiteSpace(jwt))
            {
                Publish("Найден промокод, но не подключён аккаунт CS2A.");
                CodeFound?.Invoke($"{code} · нужен вход CS2A");
                continue;
            }

            if (_promo.WasAttempted(code, jwt)) continue;

            if (!fromHistory)
            {
                CodeFound?.Invoke(code);
                _logger.Write("promo", $"Найден код: {code} · новый пост", "ok");
            }

            var result = await _promo.ActivateAsync(code, _mirror, jwt, _interval, token, profileId);
            CodeFound?.Invoke($"{result.Code}: {result.Message}");
        }
    }

    private static (string Text, List<string> Entities) ReadFormattedText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return ("", []);
        JsonElement formatted = default;
        foreach (var key in new[] { "text", "caption" })
        {
            if (content.TryGetProperty(key, out var candidate) && candidate.ValueKind == JsonValueKind.Object &&
                candidate.TryGetProperty("text", out var textValue))
            {
                formatted = candidate;
                break;
            }
        }

        if (formatted.ValueKind != JsonValueKind.Object) return ("", []);
        var body = ReadString(formatted, "text", "");
        var entities = new List<string>();
        if (formatted.TryGetProperty("entities", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var entity in array.EnumerateArray())
            {
                if (!entity.TryGetProperty("type", out var entityType)) continue;
                var typeName = GetType(entityType);
                if (typeName is not ("textEntityTypeCode" or "textEntityTypePre" or "textEntityTypePreCode")) continue;
                var offset = (int)ReadLong(entity, "offset");
                var length = (int)ReadLong(entity, "length");
                if (offset >= 0 && length > 0 && offset + length <= body.Length)
                    entities.Add(body.Substring(offset, length));
            }
        }
        return (body, entities);
    }

    private async Task<JsonElement> SendAsync(string type, object parameters, CancellationToken token)
    {
        var client = _client;
        if (client == IntPtr.Zero) throw new InvalidOperationException("Клиент TDLib не запущен.");
        var extra = Guid.NewGuid().ToString("N");
        var props = JsonSerializer.SerializeToElement(parameters);
        var payload = new Dictionary<string, JsonElement>
        {
            ["@type"] = JsonSerializer.SerializeToElement(type),
            ["@extra"] = JsonSerializer.SerializeToElement(extra)
        };
        if (props.ValueKind == JsonValueKind.Object)
            foreach (var property in props.EnumerateObject()) payload[property.Name] = property.Value;

        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[extra] = completion;
        try
        {
            var requestPtr = Utf8(JsonSerializer.Serialize(payload));
            try { TDJson.td_json_client_send(client, requestPtr); }
            finally { Marshal.FreeHGlobal(requestPtr); }
            var response = await completion.Task.WaitAsync(TimeSpan.FromSeconds(60), token);
            using var doc = JsonDocument.Parse(response);
            return doc.RootElement.Clone();
        }
        catch
        {
            _pending.TryRemove(extra, out _);
            throw;
        }
    }

    private static string GetType(JsonElement element) => ReadString(element, "@type", "");
    private static string ReadString(JsonElement element, string name, string fallback) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value.ToString() : fallback;
    private static long ReadLong(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : 0;

    private static IntPtr Utf8(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value + "\0");
        var ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return ptr;
    }

    private static string SessionFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CS2A Helper", "telegram-session");

    private void Publish(string message)
    {
        StatusChanged?.Invoke(message);
        _logger.Write("promo", message, message.Contains("ошиб", StringComparison.OrdinalIgnoreCase) ? "bad" : "info");
    }

    public void Dispose()
    {
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
    }

    private static class TDJson
    {
        [DllImport("tdjson", CallingConvention = CallingConvention.Cdecl, EntryPoint = "td_json_client_create")]
        internal static extern IntPtr td_json_client_create();

        [DllImport("tdjson", CallingConvention = CallingConvention.Cdecl, EntryPoint = "td_json_client_send")]
        internal static extern void td_json_client_send(IntPtr client, IntPtr request);

        [DllImport("tdjson", CallingConvention = CallingConvention.Cdecl, EntryPoint = "td_json_client_receive")]
        internal static extern IntPtr td_json_client_receive(IntPtr client, double timeout);

        [DllImport("tdjson", CallingConvention = CallingConvention.Cdecl, EntryPoint = "td_json_client_execute")]
        internal static extern IntPtr td_json_client_execute(IntPtr client, IntPtr request);

        [DllImport("tdjson", CallingConvention = CallingConvention.Cdecl, EntryPoint = "td_json_client_destroy")]
        internal static extern void td_json_client_destroy(IntPtr client);
    }
}
