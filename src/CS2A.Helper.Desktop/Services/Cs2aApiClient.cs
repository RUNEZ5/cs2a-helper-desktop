using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace CS2A.Helper.Desktop.Services;

public sealed class Cs2aApiClient : IDisposable
{
    private sealed record ClientEntry(string ProxyUrl, HttpClient Client);
    private readonly object _sync = new();
    private readonly Dictionary<string, ClientEntry> _clients = new(StringComparer.Ordinal);
    private readonly Func<string?> _profileIdProvider;

    public Cs2aApiClient(Func<string?>? profileIdProvider = null)
    {
        _profileIdProvider = profileIdProvider ?? (() => CredentialStore.GetActiveAccount()?.Id);
    }

    public async Task<(HttpStatusCode Status, string Body)> PostAsync(
        string path, string jwt, object payload, string mirror, CancellationToken token = default, string? profileId = null)
    {
        var origin = new Uri($"https://{mirror.TrimEnd('/')}/");
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://onemails.net" + path);
        request.Headers.TryAddWithoutValidation("Authorization", $"JWT {jwt}");
        request.Headers.TryAddWithoutValidation("Origin", origin.GetLeftPart(UriPartial.Authority));
        request.Headers.Referrer = origin;
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await GetClientForActiveProfile(profileId).SendAsync(request, token);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(token));
    }

    public async Task<(HttpStatusCode Status, string Body)> GetAsync(
        string path, string jwt, CancellationToken token = default, string? profileId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://onemails.net" + path);
        request.Headers.TryAddWithoutValidation("Authorization", $"JWT {jwt}");
        request.Headers.TryAddWithoutValidation("Origin", "https://cs2a.run");
        request.Headers.Referrer = new Uri("https://cs2a.run/");
        using var response = await GetClientForActiveProfile(profileId).SendAsync(request, token);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(token));
    }

    public async Task<(bool Success, string Message, long ElapsedMs)> TestProxyAsync(
        string profileId, string proxyUrl, CancellationToken token = default)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var client = CreateClient(proxyUrl, TimeSpan.FromSeconds(15));
            using var response = await client.GetAsync("https://api.ipify.org?format=json", token);
            stopwatch.Stop();
            return response.IsSuccessStatusCode
                ? (true, "Прокси отвечает", stopwatch.ElapsedMilliseconds)
                : (false, $"Прокси вернул HTTP {(int)response.StatusCode}", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or ArgumentException)
        {
            stopwatch.Stop();
            return (false, ex.Message, stopwatch.ElapsedMilliseconds);
        }
    }

    public void InvalidateProfile(string profileId)
    {
        lock (_sync)
        {
            if (_clients.Remove(profileId, out var old)) old.Client.Dispose();
        }
    }

    private HttpClient GetClientForActiveProfile(string? profileIdOverride = null)
    {
        var profileId = profileIdOverride ?? _profileIdProvider() ?? "default";
        var proxyUrl = profileId == "default" ? "" : AccountStore.GetProxy(profileId) ?? "";
        lock (_sync)
        {
            if (_clients.TryGetValue(profileId, out var existing) && existing.ProxyUrl == proxyUrl)
                return existing.Client;
            if (existing is not null) existing.Client.Dispose();
            var client = CreateClient(proxyUrl, TimeSpan.FromSeconds(45));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            _clients[profileId] = new ClientEntry(proxyUrl, client);
            return client;
        }
    }

    private static HttpClient CreateClient(string proxyUrl, TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            UseProxy = !string.IsNullOrWhiteSpace(proxyUrl),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            if (!Uri.TryCreate(proxyUrl.Trim(), UriKind.Absolute, out var proxyUri) ||
                (proxyUri.Scheme != Uri.UriSchemeHttp && proxyUri.Scheme != Uri.UriSchemeHttps))
                throw new UriFormatException("Укажи HTTP/HTTPS прокси в формате http://host:port.");
            var credentials = string.IsNullOrEmpty(proxyUri.UserInfo) ? null : proxyUri.UserInfo.Split(':', 2);
            var cleanBuilder = new UriBuilder(proxyUri) { UserName = "", Password = "" };
            var proxy = new WebProxy(cleanBuilder.Uri);
            if (credentials is { Length: > 0 })
                proxy.Credentials = new NetworkCredential(
                    Uri.UnescapeDataString(credentials[0]),
                    credentials.Length > 1 ? Uri.UnescapeDataString(credentials[1]) : "");
            handler.Proxy = proxy;
        }
        return new HttpClient(handler, disposeHandler: true) { Timeout = timeout };
    }

    public void Dispose()
    {
        lock (_sync)
        {
            foreach (var entry in _clients.Values) entry.Client.Dispose();
            _clients.Clear();
        }
    }
}
