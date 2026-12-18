using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Net.Sockets;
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

    private static async Task<string?> ProbeHttpConnectAsync(
        ProxyEndpoint endpoint, string destinationHost, int destinationPort, CancellationToken token)
    {
        if (endpoint.IsSocks) return null;

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(endpoint.Host, endpoint.Port, token);
        Stream stream = tcp.GetStream();
        SslStream? secureStream = null;
        if (endpoint.Scheme == "https")
        {
            secureStream = new SslStream(stream, leaveInnerStreamOpen: false);
            await secureStream.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions { TargetHost = endpoint.Host }, token);
            stream = secureStream;
        }

        try
        {
            var request = new StringBuilder()
                .Append($"CONNECT {destinationHost}:{destinationPort} HTTP/1.1\r\n")
                .Append($"Host: {destinationHost}:{destinationPort}\r\n")
                .Append("Proxy-Connection: Keep-Alive\r\n");
            if (endpoint.HasCredentials)
            {
                var rawCredentials = Encoding.UTF8.GetBytes($"{endpoint.Username ?? ""}:{endpoint.Password ?? ""}");
                request.Append("Proxy-Authorization: Basic ")
                    .Append(Convert.ToBase64String(rawCredentials)).Append("\r\n");
            }
            request.Append("\r\n");
            var bytes = Encoding.ASCII.GetBytes(request.ToString());
            await stream.WriteAsync(bytes, token);
            await stream.FlushAsync(token);

            using var headerBuffer = new MemoryStream();
            var one = new byte[1];
            while (headerBuffer.Length < 32768)
            {
                var read = await stream.ReadAsync(one, token);
                if (read == 0) throw new EndOfStreamException("Прокси закрыл соединение до ответа на CONNECT.");
                headerBuffer.WriteByte(one[0]);
                var data = headerBuffer.GetBuffer();
                var n = (int)headerBuffer.Length;
                if (n >= 4 && data[n - 4] == 13 && data[n - 3] == 10 && data[n - 2] == 13 && data[n - 1] == 10)
                    break;
            }

            var headerText = Encoding.Latin1.GetString(headerBuffer.ToArray());
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) throw new IOException("Прокси вернул пустой ответ на CONNECT.");
            var statusLine = lines[0];
            var details = lines.Skip(1)
                .Where(line => line.StartsWith("Proxy-Authenticate:", StringComparison.OrdinalIgnoreCase) ||
                               line.StartsWith("Server:", StringComparison.OrdinalIgnoreCase) ||
                               line.StartsWith("Via:", StringComparison.OrdinalIgnoreCase) ||
                               line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                .Take(4);
            var detailText = string.Join("; ", details);
            return string.IsNullOrEmpty(detailText) ? statusLine : $"{statusLine}; {detailText}";
        }
        finally
        {
            if (secureStream is not null) await secureStream.DisposeAsync();
        }
    }

    public async Task<(bool Success, string Message, long ElapsedMs)> TestProxyAsync(
        string profileId, string proxyUrl, CancellationToken token = default)
    {
        _ = profileId; // Browser proxy is profile-scoped; the diagnostic bridge is temporary.
        var stopwatch = Stopwatch.StartNew();
        long tcpPing = -1;
        try
        {
            var endpoint = ProxyEndpoint.Parse(proxyUrl)
                ?? throw new UriFormatException("Не удалось распознать адрес прокси.");

            // This is the same local HTTP bridge used by Chromium. Do not couple proxy
            // availability to cs2a.run: public proxies often block individual domains.
            tcpPing = await ProxyEndpoint.MeasureTcpPingAsync(endpoint, token);
            await using var bridge = await LocalProxyBridge.StartAsync(endpoint);
            using var handler = new HttpClientHandler
            {
                UseProxy = true,
                Proxy = new WebProxy(bridge.Address),
                UseCookies = false,
                AllowAutoRedirect = true
            };

            var targets = new[]
            {
                "https://api.ipify.org?format=json",
                "https://www.cloudflare.com/cdn-cgi/trace",
                "https://example.com/",
                "https://cs2a.run/"
            };
            var failures = new List<string>();
            foreach (var target in targets)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var client = new HttpClient(handler, disposeHandler: false)
                    {
                        Timeout = TimeSpan.FromSeconds(6)
                    };
                    using var response = await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, token);
                    var body = await response.Content.ReadAsStringAsync(token);
                    var externalIp = TryExtractExternalIp(body);
                    stopwatch.Stop();

                    var ipText = string.IsNullOrWhiteSpace(externalIp) ? "" : $" · внешний IP {externalIp}";
                    return (true,
                        $"Прокси и браузерный HTTP(S)-маршрут доступны · TCP ping {tcpPing} мс · {new Uri(target).Host} · HTTP {(int)response.StatusCode}{ipText}.",
                        stopwatch.ElapsedMilliseconds);
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
                                           IOException or SocketException or AuthenticationException)
                {
                    if (ex is OperationCanceledException && token.IsCancellationRequested) throw;
                    failures.Add($"{new Uri(target).Host}: {ex.Message}");
                }
            }

            stopwatch.Stop();
            var pingText = tcpPing >= 0 ? $"TCP до прокси {tcpPing} мс, но " : "";
            return (false,
                $"{pingText}ни один независимый HTTPS-проверочный адрес не ответил через прокси. " +
                string.Join(" | ", failures.Take(3)),
                stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or UriFormatException or
                                   ArgumentException or IOException or SocketException or AuthenticationException)
        {
            stopwatch.Stop();
            var detail = ex is HttpRequestException http && http.InnerException is not null
                ? $"{http.Message} Причина: {http.InnerException.Message}"
                : ex is OperationCanceledException
                    ? "истекло время ожидания ответа от прокси."
                    : ex.Message;
            var ping = tcpPing >= 0 ? $"TCP ping: {tcpPing} мс. " : "";
            return (false, $"{ping}Проверка прокси-маршрута не пройдена: {detail}", stopwatch.ElapsedMilliseconds);
        }
    }

    private static string? TryExtractExternalIp(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("ip", out var ip) &&
                ip.ValueKind == JsonValueKind.String)
                return ip.GetString();
        }
        catch (JsonException) { }

        foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("ip=", StringComparison.OrdinalIgnoreCase))
                return line[3..].Trim();
        }
        return null;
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
        lock (_sync)
        {
            if (_clients.TryGetValue(profileId, out var existing) && existing.ProxyUrl.Length == 0)
                return existing.Client;
            if (existing is not null) existing.Client.Dispose();

            // Profile proxies are intentionally isolated to that profile's Chromium browser.
            // CS2A Helper API requests continue through the user's normal network connection.
            var client = CreateClient(TimeSpan.FromSeconds(45));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            _clients[profileId] = new ClientEntry("", client);
            return client;
        }
    }

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = timeout
        };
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
