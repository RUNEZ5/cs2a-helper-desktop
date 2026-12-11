using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CS2A.Helper.Desktop.Services;

public sealed record PromoActivationResult(string Code, bool Activated, string Message, int StatusCode);

public sealed class PromoActivationService
{
    private readonly Cs2aApiClient _api;
    private readonly AppLogger _logger;
    private readonly SemaphoreSlim _queue = new(1, 1);
    private DateTimeOffset _lastSent = DateTimeOffset.MinValue;
    private DateTimeOffset _blockedUntil = DateTimeOffset.MinValue;

    public PromoActivationService(Cs2aApiClient api, AppLogger logger) { _api = api; _logger = logger; }

    public async Task<PromoActivationResult> ActivateAsync(string rawCode, string mirror, string jwt, int intervalSeconds, CancellationToken token = default, string? profileId = null)
    {
        var code = PromoCodeParser.Normalize(rawCode);
        if (code is null) return new(rawCode, false, "текст не распознан как промокод", 0);
        if (string.IsNullOrWhiteSpace(jwt)) return new(code, false, "сначала подключите аккаунт CS2A", 0);
        await _queue.WaitAsync(token);
        try
        {
            var interval = TimeSpan.FromSeconds(Math.Clamp(intervalSeconds, 1, 86400));
            while (true)
            {
                var readyAt = _lastSent + interval;
                if (_blockedUntil > readyAt) readyAt = _blockedUntil;
                var wait = readyAt - DateTimeOffset.UtcNow;
                if (wait <= TimeSpan.Zero) break;
                await Task.Delay(wait, token);
            }
            _lastSent = DateTimeOffset.UtcNow;

            var (status, body) = await _api.PostAsync("/discount", jwt, new { code }, mirror, token, profileId);
            using var doc = TryJson(body);
            var root = doc?.RootElement ?? default;
            var data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : root;
            var activated = (int)status is >= 200 and <= 299 && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("isActivate", out var activatedValue) && activatedValue.ValueKind == JsonValueKind.True;
            var codeNumber = (int)status;
            if (codeNumber == 429) _blockedUntil = DateTimeOffset.UtcNow.AddSeconds(15);
            var error = ReadString(data, "error");
            var message = activated ? "активирован" : codeNumber == 429 ? "HTTP 429: ограничение частоты, очередь приостановлена" :
                !string.IsNullOrWhiteSpace(error) ? error[..Math.Min(error.Length, 120)] :
                $"HTTP {codeNumber}: {body[..Math.Min(body.Length, 120)]}";
            if (codeNumber != 429 && codeNumber is not (>= 500 and <= 599))
                await SaveHistoryAsync(code, mirror, activated, message, jwt, token);
            _logger.Write("promo", $"{code}: {message}", activated ? "ok" : "info");
            return new(code, activated, message, codeNumber);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Write("promo", $"Ошибка активации {code}: {ex.Message}", "bad");
            return new(code, false, ex.Message, 0);
        }
        finally { _queue.Release(); }
    }


    public bool WasAttempted(string code, string jwt)
    {
        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(jwt))).ToLowerInvariant();
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CS2A Helper", "promo-history");
            var path = Path.Combine(folder, hash + ".jsonl");
            if (!File.Exists(path)) return false;
            foreach (var line in File.ReadLines(path, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var item = JsonDocument.Parse(line);
                    if (item.RootElement.TryGetProperty("code", out var value) &&
                        string.Equals(value.ToString(), code, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (JsonException) { }
            }
        }
        catch (IOException) { }
        return false;
    }

    private static JsonDocument? TryJson(string value) { try { return JsonDocument.Parse(value); } catch (JsonException) { return null; } }
    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value.ToString() : "";

    private static async Task SaveHistoryAsync(string code, string mirror, bool activated, string message, string jwt, CancellationToken token)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(jwt))).ToLowerInvariant();
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CS2A Helper", "promo-history");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, hash + ".jsonl");
        var entry = JsonSerializer.Serialize(new { code, mirror, activated, message, time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        await File.AppendAllTextAsync(path, entry + Environment.NewLine, Encoding.UTF8, token);
    }
}
