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
        var result = await SendAsync("/api/validate", new { token, deviceId = DeviceId }, cancellationToken);
        if (result.Valid)
        {
            LocalSecretStore.Save("license-last-validated", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
            LocalSecretStore.Save("license-duration-days", result.DurationDays?.ToString() ?? "perpetual");
            LocalSecretStore.Save("license-is-trial", result.IsTrial ? "1" : "0");
            LocalSecretStore.Save("license-expires-at", result.ExpiresAt?.ToString() ?? "perpetual");
        }
        return result;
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
