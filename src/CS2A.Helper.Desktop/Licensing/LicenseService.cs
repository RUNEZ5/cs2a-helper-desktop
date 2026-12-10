using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CS2A.Helper.Desktop.Services;

namespace CS2A.Helper.Desktop.Licensing;

public sealed record LicenseResult(bool Valid, string Message = "", string Token = "", long? ExpiresAt = null, int? DurationDays = null, bool IsTrial = false, bool NetworkError = false)
{
    public bool MultiAccountEnabled => Valid && !IsTrial && (DurationDays is null || DurationDays >= 365);
}

public sealed record AccountLinkResult(bool Linked, string Message = "", bool NetworkError = false, bool MultiAccountAllowed = false);

public static class LicenseService
{
    private const string BaseUrl = "https://cs2a-license-server.smirnov-pashaqw.workers.dev";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private static string DeviceId
    {
        get
        {
            var id = LocalSecretStore.Load("license-device-id");
            if (id.Length >= 16) return id;
            id = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            LocalSecretStore.Save("license-device-id", id);
            return id;
        }
    }

    public static async Task<LicenseResult> ActivateAsync(string key, CancellationToken cancellationToken = default)
    {
        var payload = new { key = key.Trim(), deviceId = DeviceId, deviceLabel = Environment.MachineName + " · Windows" };
        return await SendAsync("/api/activate", payload, cancellationToken);
    }

    public static async Task<LicenseResult> ValidateAsync(CancellationToken cancellationToken = default)
    {
        var token = LocalSecretStore.Load("license-token");
        if (string.IsNullOrWhiteSpace(token)) return new(false, "Лицензия ещё не активирована.");
        var jwt = CredentialStore.Load();
        var userId = string.IsNullOrWhiteSpace(jwt) ? null : ReadAccountIdentity(jwt).UserId;
        var result = await SendAsync("/api/validate", new { token, deviceId = DeviceId, userId }, cancellationToken);
        if (result.Valid)
        {
            LocalSecretStore.Save("license-last-validated", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
            LocalSecretStore.Save("license-duration-days", result.DurationDays?.ToString() ?? "perpetual");
            LocalSecretStore.Save("license-is-trial", result.IsTrial ? "1" : "0");
            LocalSecretStore.Save("license-expires-at", result.ExpiresAt?.ToString() ?? "perpetual");
        }
        return result;
    }

    public static async Task<AccountLinkResult> LinkAccountAsync(string jwt, string? usernameOverride = null, CancellationToken cancellationToken = default)
    {
        var licenseToken = LocalSecretStore.Load("license-token");
        if (string.IsNullOrWhiteSpace(licenseToken))
            return new(false, "Сначала активируй лицензию.");

        var identity = ReadAccountIdentity(jwt);
        if (string.IsNullOrWhiteSpace(identity.UserId))
            return new(false, "Не удалось определить ID аккаунта из JWT. Войди в CS2A заново и повтори подключение.");

        var username = string.IsNullOrWhiteSpace(usernameOverride) ? identity.Username : usernameOverride.Trim();
        var payload = new
        {
            licenseToken,
            deviceId = DeviceId,
            userId = identity.UserId,
            username,
            jwt
        };

        try
        {
            using var response = await Http.PostAsJsonAsync(BaseUrl + "/api/account/link", payload, cancellationToken);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
            if (response.IsSuccessStatusCode && ReadBool(json, "ok") && ReadBool(json, "linked"))
                return new(true, "Аккаунт CS2A привязан к лицензии.", MultiAccountAllowed: ReadBool(json, "multiAccountAllowed"));

            var error = json.TryGetProperty("error", out var err) ? err.GetString() : null;
            var message = error switch
            {
                "user_banned" => "Этот аккаунт CS2A заблокирован администратором.",
                "license_multi_account_not_allowed" => "Для этого ключа доступен только один аккаунт CS2A. Несколько аккаунтов открываются на годовом и бессрочном тарифе.",
                "license_already_linked_to_another_account" => "Текущий сервер лицензий ещё не поддерживает несколько аккаунтов на одной активации. Локальные профили сохранены, но серверную привязку второго аккаунта нужно обновить.",
                "license_invalid" => "Лицензия недействительна, отозвана или привязана к другому устройству.",
                "invalid_jwt" => "JWT CS2A недействителен или устарел. Войди в аккаунт заново.",
                "invalid_device" => "Не удалось подтвердить это устройство.",
                _ => "Сервер не привязал аккаунт: " + (error ?? "HTTP " + (int)response.StatusCode)
            };
            return new(false, message, NetworkError: (int)response.StatusCode >= 500 || (int)response.StatusCode == 429);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, "Истекло время ожидания привязки аккаунта.", NetworkError: true);
        }
        catch (HttpRequestException)
        {
            return new(false, "Нет соединения с сервером лицензий.", NetworkError: true);
        }
        catch (Exception ex)
        {
            return new(false, "Ошибка привязки аккаунта: " + ex.Message, NetworkError: true);
        }
    }

    private static (string? UserId, string Username) ReadAccountIdentity(string jwt)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return (null, "");
            var encoded = parts[1].Replace('-', '+').Replace('_', '/');
            encoded = encoded.PadRight(encoded.Length + ((4 - encoded.Length % 4) % 4), '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(encoded));
            var root = document.RootElement;
            JsonElement? nested = null;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object) nested = user;
                else if (root.TryGetProperty("profile", out var profile) && profile.ValueKind == JsonValueKind.Object) nested = profile;
            }

            static string? Claim(JsonElement source, string[] names)
            {
                if (source.ValueKind != JsonValueKind.Object) return null;
                foreach (var name in names)
                {
                    if (!source.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) continue;
                    var text = value.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(text) && text != "0" && text != "false") return text;
                }
                return null;
            }

            var userId = Claim(root, ["id", "userId", "user_id", "sub"])
                ?? (nested is JsonElement n ? Claim(n, ["id", "userId", "user_id", "sub"]) : null);
            var username = Claim(root, ["username", "userName", "login", "nickname", "preferred_username", "displayName", "name"])
                ?? (nested is JsonElement p ? Claim(p, ["username", "userName", "login", "nickname", "preferred_username", "displayName", "name"]) : null)
                ?? "";
            return (userId, username);
        }
        catch { return (null, ""); }
    }

    public static void SaveToken(string token) => LocalSecretStore.Save("license-token", token);
    public static void ClearToken() => LocalSecretStore.Clear("license-token");

    public static LicenseResult GetCachedEntitlements()
    {
        var raw = LocalSecretStore.Load("license-duration-days");
        int? days = int.TryParse(raw, out var value) ? value : raw == "perpetual" ? null : 0;
        var trial = LocalSecretStore.Load("license-is-trial") == "1";
        var expiryRaw = LocalSecretStore.Load("license-expires-at");
        long? expiresAt = long.TryParse(expiryRaw, out var expiry) ? expiry : null;
        return new(true, ExpiresAt: expiresAt, DurationDays: days, IsTrial: trial);
    }

    public static bool HasOfflineGrace()
    {
        var raw = LocalSecretStore.Load("license-last-validated");
        return long.TryParse(raw, out var last) &&
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() - last < 72 * 60 * 60;
    }

    private static async Task<LicenseResult> SendAsync(string path, object payload, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http.PostAsJsonAsync(BaseUrl + path, payload, cancellationToken);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
            if (path.EndsWith("/activate", StringComparison.Ordinal) && response.IsSuccessStatusCode &&
                json.TryGetProperty("ok", out var ok) && ok.GetBoolean())
            {
                return new(true, Token: json.GetProperty("token").GetString() ?? "",
                    ExpiresAt: ReadLong(json, "expiresAt"), DurationDays: ReadNullableInt(json, "durationDays"),
                    IsTrial: ReadBool(json, "isTrial"));
            }
            if (path.EndsWith("/validate", StringComparison.Ordinal) &&
                response.IsSuccessStatusCode && ReadBool(json, "valid"))
            {
                return new(true, ExpiresAt: ReadLong(json, "expiresAt"),
                    DurationDays: ReadNullableInt(json, "durationDays"), IsTrial: ReadBool(json, "isTrial"));
            }
            var error = json.TryGetProperty("error", out var err) ? err.GetString() : null;
            return new(false, error switch
            {
                "key_unavailable" => "Ключ недействителен, уже использован или заблокирован.",
                "invalid_key" => "Проверьте правильность введённого ключа.",
                "invalid_device" => "Не удалось определить устройство. Перезапустите приложение.",
                "invalid_token" or "license_invalid" => "Лицензия недействительна или отозвана.",
                "user_banned" => "Этот аккаунт CS2A заблокирован администратором.",
                _ => "Сервер отклонил запрос: " + (error ?? "HTTP " + (int)response.StatusCode)
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, "Истекло время ожидания ответа сервера.", NetworkError: true);
        }
        catch (HttpRequestException)
        {
            return new(false, "Нет соединения с сервером лицензий.", NetworkError: true);
        }
        catch (TaskCanceledException)
        {
            return new(false, "Истекло время ожидания ответа сервера.", NetworkError: true);
        }
        catch (Exception ex)
        {
            return new(false, "Ошибка проверки лицензии: " + ex.Message, NetworkError: true);
        }
    }

    private static bool ReadBool(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    private static long? ReadLong(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : null;
    private static int? ReadNullableInt(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : null;
}
