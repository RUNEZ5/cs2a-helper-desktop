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
            var endpoint = ProxyEndpoint.Parse(proxyUrl)
                ?? throw new UriFormatException("Не удалось распознать адрес прокси.");
            using var client = CreateClient(proxyUrl, TimeSpan.FromSeconds(15));
            var authInfo = endpoint.HasCredentials
                ? "учётные данные распознаны"
                : "учётные данные не указаны";

            // First test the proxy itself against a neutral HTTPS endpoint. Then test
            // CS2A separately, so a provider-side 502 for one destination is not
            // misreported as an expired/dead proxy.
            using var connectivity = await client.GetAsync("https://api.ipify.org?format=json", token);
            if (!connectivity.IsSuccessStatusCode)
            {
                stopwatch.Stop();
                return (false, $"Прокси ответил, но проверочный HTTPS-сервис вернул HTTP {(int)connectivity.StatusCode}; {authInfo}.", stopwatch.ElapsedMilliseconds);
            }

            var publicIp = (await connectivity.Content.ReadAsStringAsync(token)).Trim();
            try
            {
                using var cs2a = await client.GetAsync("https://cs2a.run/", token);
                stopwatch.Stop();
                if (cs2a.IsSuccessStatusCode)
                    return (true, $"Прокси работает · {authInfo} · внешний IP {publicIp} · cs2a.run доступен (HTTP {(int)cs2a.StatusCode}).", stopwatch.ElapsedMilliseconds);

                return (false, $"Прокси работает ({authInfo}, внешний IP {publicIp}), но cs2a.run вернул HTTP {(int)cs2a.StatusCode}. Это ограничение/ошибка маршрута до сайта у прокси-провайдера, а не истечение срока прокси.", stopwatch.ElapsedMilliseconds);
            }
            catch (HttpRequestException ex)
            {
                stopwatch.Stop();
                return (false, $"Прокси работает ({authInfo}, внешний IP {publicIp}), но HTTPS-туннель к cs2a.run отклонён: {ex.Message}. Вероятно, прокси-провайдер блокирует этот домен или не может построить маршрут до него.", stopwatch.ElapsedMilliseconds);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or ArgumentException)
        {
            stopwatch.Stop();
            var detail = ex is HttpRequestException http && http.InnerException is not null
                ? $"{http.Message} Причина: {http.InnerException.Message}"
                : ex.Message;
            return (false, $"Не удалось проверить HTTPS cs2a.run: {detail}", stopwatch.ElapsedMilliseconds);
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
        var endpoint = ProxyEndpoint.Parse(proxyUrl);
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            UseProxy = endpoint is not null && !endpoint.IsSocks,
            PreAuthenticate = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = timeout
        };

        if (endpoint is { IsSocks: true } socks)
        {
            // SOCKS4/4a/5 are handled at the socket layer so TLS remains end-to-end.
            handler.ConnectCallback = async (context, token) =>
                await ProxyEndpoint.ConnectSocksAsync(socks, context.DnsEndPoint, token);
        }
        else if (endpoint is not null)
        {
            var proxy = new WebProxy(new Uri(endpoint.Address));
            if (endpoint.HasCredentials)
                proxy.Credentials = new NetworkCredential(endpoint.Username, endpoint.Password ?? "");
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
