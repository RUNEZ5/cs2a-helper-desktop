using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace CS2A.Helper.Desktop.Services;

/// <summary>
/// A per-profile loopback HTTP proxy. Chromium talks to this local endpoint;
/// this bridge performs upstream HTTP(S), SOCKS4/4a and authenticated SOCKS5.
/// Credentials are never written to diagnostics.
/// </summary>
public sealed class LocalProxyBridge : IAsyncDisposable
{
    private readonly ProxyEndpoint _upstream;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Action<string>? _diagnostic;
    private readonly Task _acceptTask;
    private long _routedConnections;

    private LocalProxyBridge(ProxyEndpoint upstream, Action<string>? diagnostic)
    {
        _upstream = upstream;
        _diagnostic = diagnostic;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(32);
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Address = $"http://127.0.0.1:{port}";
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public string Address { get; }
    public long RoutedConnections => Interlocked.Read(ref _routedConnections);

    public static Task<LocalProxyBridge> StartAsync(
        ProxyEndpoint upstream, Action<string>? diagnostic = null)
    {
        ArgumentNullException.ThrowIfNull(upstream);
        return Task.FromResult(new LocalProxyBridge(upstream, diagnostic));
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _diagnostic?.Invoke($"Локальный прокси: ошибка приёма соединения ({ex.GetType().Name}).");
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, _stop.Token));
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            try
            {
                var clientStream = client.GetStream();
                var header = await ReadHeaderAsync(clientStream, token);
                if (header.Length == 0) return;

                var text = Encoding.Latin1.GetString(header);
                var lines = text.Split("\r\n", StringSplitOptions.None);
                var requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (requestLine.Length < 3)
                {
                    await WriteErrorAsync(clientStream, 400, "Bad Request", token);
                    return;
                }

                if (requestLine[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    var target = ParseAuthority(requestLine[1], 443);
                    await using var upstream = await OpenTunnelAsync(target.Host, target.Port, token);
                    Interlocked.Increment(ref _routedConnections);
                    await clientStream.WriteAsync(
                        Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\nProxy-Agent: CS2A-Helper\r\n\r\n"), token);
                    await RelayAsync(clientStream, upstream, token);
                    return;
                }

                if (!Uri.TryCreate(requestLine[1], UriKind.Absolute, out var destination) ||
                    (destination.Scheme != Uri.UriSchemeHttp && destination.Scheme != Uri.UriSchemeHttps))
                {
                    await WriteErrorAsync(clientStream, 400, "Absolute URI required", token);
                    return;
                }

                var port = destination.IsDefaultPort
                    ? (destination.Scheme == Uri.UriSchemeHttps ? 443 : 80)
                    : destination.Port;

                if (_upstream.IsSocks)
                {
                    await using var upstream = await ProxyEndpoint.ConnectSocksAsync(
                        _upstream, new DnsEndPoint(destination.Host, port), token);
                    Interlocked.Increment(ref _routedConnections);
                    var rewritten = RewriteForOrigin(header, destination);
                    await upstream.WriteAsync(rewritten, token);
                    await RelayAsync(clientStream, upstream, token);
                }
                else
                {
                    await using var upstream = await OpenProxyStreamAsync(token);
                    var forwarded = AddUpstreamAuthentication(header);
                    await upstream.WriteAsync(forwarded, token);
                    Interlocked.Increment(ref _routedConnections);
                    await RelayAsync(clientStream, upstream, token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _diagnostic?.Invoke($"Локальный прокси: {DescribeFailure(ex)}");
                try { await WriteErrorAsync(client.GetStream(), 502, "Bad Gateway", CancellationToken.None); }
                catch { }
            }
        }
    }

    private async Task<Stream> OpenTunnelAsync(string host, int port, CancellationToken token)
    {
        if (_upstream.IsSocks)
            return await ProxyEndpoint.ConnectSocksAsync(_upstream, new DnsEndPoint(host, port), token);

        var stream = await OpenProxyStreamAsync(token);
        try
        {
            var request = new StringBuilder()
                .Append($"CONNECT {FormatAuthority(host, port)} HTTP/1.1\r\n")
                .Append($"Host: {FormatAuthority(host, port)}\r\n")
                .Append("Proxy-Connection: Keep-Alive\r\n");
            AppendProxyAuthentication(request);
            request.Append("\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()), token);
            await stream.FlushAsync(token);

            var response = await ReadHeaderAsync(stream, token);
            var status = GetStatusCode(response);
            if (status is < 200 or >= 300)
            {
                var reason = status == 407 ? "Прокси отклонил логин/пароль (407)." :
                    status == 502 ? "Прокси вернул 502 при создании HTTPS-туннеля." :
                    $"Прокси отклонил HTTPS-туннель (HTTP {status}).";
                throw new IOException(reason);
            }
            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    private async Task<Stream> OpenProxyStreamAsync(CancellationToken token)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(_upstream.Host, _upstream.Port, token);
            Stream stream = client.GetStream();
            if (_upstream.Scheme == "https")
            {
                var secure = new SslStream(stream, leaveInnerStreamOpen: false);
                await secure.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions { TargetHost = _upstream.Host }, token);
                stream = secure;
            }
            return stream;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private byte[] AddUpstreamAuthentication(byte[] request)
    {
        var text = Encoding.Latin1.GetString(request);
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (split < 0) return request;
        var lines = text[..split].Split("\r\n");
        var output = new StringBuilder(lines[0]);
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase) ||
                lines[i].StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase))
                continue;
            output.Append("\r\n").Append(lines[i]);
        }
        AppendProxyAuthentication(output);
        output.Append("\r\n\r\n");
        return Encoding.Latin1.GetBytes(output.ToString());
    }

    private void AppendProxyAuthentication(StringBuilder request)
    {
        if (!_upstream.HasCredentials) return;
        var raw = Encoding.UTF8.GetBytes($"{_upstream.Username ?? ""}:{_upstream.Password ?? ""}");
        request.Append("Proxy-Authorization: Basic ")
            .Append(Convert.ToBase64String(raw)).Append("\r\n");
    }

    private static byte[] RewriteForOrigin(byte[] request, Uri destination)
    {
        var text = Encoding.Latin1.GetString(request);
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (split < 0) return request;
        var lines = text[..split].Split("\r\n");
        var first = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (first.Length < 3) return request;
        var path = string.IsNullOrEmpty(destination.PathAndQuery) ? "/" : destination.PathAndQuery;
        var output = new StringBuilder().Append(first[0]).Append(' ').Append(path).Append(' ').Append(first[2]);
        var hasHost = false;
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase) ||
                lines[i].StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase))
                continue;
            if (lines[i].StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) hasHost = true;
            output.Append("\r\n").Append(lines[i]);
        }
        if (!hasHost) output.Append("\r\nHost: ").Append(destination.Authority);
        output.Append("\r\n\r\n");
        return Encoding.Latin1.GetBytes(output.ToString());
    }

    private static (string Host, int Port) ParseAuthority(string value, int defaultPort)
    {
        if (!Uri.TryCreate("tcp://" + value, UriKind.Absolute, out var uri) ||
            string.IsNullOrWhiteSpace(uri.Host))
            throw new IOException("Некорректный адрес назначения в CONNECT.");
        return (uri.Host, uri.IsDefaultPort ? defaultPort : uri.Port);
    }

    private static string FormatAuthority(string host, int port) =>
        $"{(host.Contains(':') ? $"[{host}]" : host)}:{port}";

    private static int GetStatusCode(byte[] response)
    {
        var line = Encoding.Latin1.GetString(response).Split("\r\n", 2)[0];
        var fields = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        return fields.Length >= 2 && int.TryParse(fields[1], out var code) ? code : 0;
    }

    private static async Task<byte[]> ReadHeaderAsync(Stream stream, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var one = new byte[1];
        while (buffer.Length < 65536)
        {
            var read = await stream.ReadAsync(one, token);
            if (read == 0) break;
            buffer.WriteByte(one[0]);
            var data = buffer.GetBuffer();
            var length = (int)buffer.Length;
            if (length >= 4 && data[length - 4] == 13 && data[length - 3] == 10 &&
                data[length - 2] == 13 && data[length - 1] == 10)
                return buffer.ToArray();
        }
        if (buffer.Length >= 65536) throw new IOException("Слишком большой HTTP-заголовок прокси.");
        return buffer.ToArray();
    }

    private static async Task WriteErrorAsync(Stream stream, int status, string reason, CancellationToken token)
    {
        var body = Encoding.UTF8.GetBytes(reason);
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nConnection: close\r\nContent-Length: {body.Length}\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n");
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(body, token);
    }

    private static async Task RelayAsync(Stream client, Stream upstream, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var toUpstream = client.CopyToAsync(upstream, 81920, linked.Token);
        var toClient = upstream.CopyToAsync(client, 81920, linked.Token);
        await Task.WhenAny(toUpstream, toClient);
        linked.Cancel();
        try { await Task.WhenAll(toUpstream, toClient); } catch { }
    }

    private static string DescribeFailure(Exception ex) => ex switch
    {
        AuthenticationException => "не удалось установить TLS-соединение с HTTPS-прокси.",
        SocketException socket => $"TCP-соединение не установлено ({socket.SocketErrorCode}).",
        _ => ex.Message
    };

    public async ValueTask DisposeAsync()
    {
        if (!_stop.IsCancellationRequested) _stop.Cancel();
        _listener.Stop();
        try { await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        _stop.Dispose();
    }
}
