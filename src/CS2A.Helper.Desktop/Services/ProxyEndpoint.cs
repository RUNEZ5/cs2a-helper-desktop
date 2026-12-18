using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CS2A.Helper.Desktop.Services;

public sealed record ProxyEndpoint(
    string Scheme, string Host, int Port, string? Username, string? Password)
{
    public bool IsSocks => Scheme is "socks4" or "socks4a" or "socks5";
    public bool HasCredentials => Username is not null || Password is not null;
    public string Address => $"{Scheme}://{FormatHost(Host)}:{Port}";

    public static ProxyEndpoint? Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var value = input.Trim();

        if (!value.Contains("://", StringComparison.Ordinal))
        {
            var fields = value.Split(':');
            if (!value.Contains('@') && fields.Length == 4 &&
                int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var port) &&
                port is >= 1 and <= 65535 && !LooksLikeHost(fields[0]) && LooksLikeHost(fields[2]))
            {
                // username:password:host:port
                value = $"http://{Uri.EscapeDataString(fields[0])}:{Uri.EscapeDataString(fields[1])}@{FormatHost(fields[2])}:{port}";
            }
            else if (!value.Contains('@') && fields.Length >= 4 &&
                int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
                port is >= 1 and <= 65535)
            {
                // host:port:username:password (password may itself contain colons).
                var inlineUsername = fields[2];
                var inlinePassword = string.Join(':', fields.Skip(3));
                value = $"http://{Uri.EscapeDataString(inlineUsername)}:{Uri.EscapeDataString(inlinePassword)}@{FormatHost(fields[0])}:{port}";
            }
            else if (!value.Contains('@') && fields.Length == 3 &&
                int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
                port is >= 1 and <= 65535)
            {
                // host:port:username
                value = $"http://{Uri.EscapeDataString(fields[2])}:@{FormatHost(fields[0])}:{port}";
            }
            else if (!value.Contains('@') && fields.Length == 4 &&
                int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
                port is >= 1 and <= 65535)
            {
                // username:password:host:port (hostname may be a short local name).
                value = $"http://{Uri.EscapeDataString(fields[0])}:{Uri.EscapeDataString(fields[1])}@{FormatHost(fields[2])}:{port}";
            }
            else
            {
                value = "http://" + value;
            }
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            throw new UriFormatException("Неверный формат прокси. Примеры: host:port, host:port:login:password или socks5://login:password@host:port.");

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is "socks5h" or "socks") scheme = "socks5";
        if (scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5"))
            throw new UriFormatException("Поддерживаются HTTP, HTTPS, SOCKS4, SOCKS4a и SOCKS5.");

        if (string.IsNullOrWhiteSpace(uri.Host) || uri.Port is < 1 or > 65535)
            throw new UriFormatException("Укажи корректный адрес прокси и порт от 1 до 65535.");

        string? username = null;
        string? password = null;
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var credentials = uri.UserInfo.Split(':', 2);
            username = Uri.UnescapeDataString(credentials[0]);
            password = credentials.Length > 1 ? Uri.UnescapeDataString(credentials[1]) : "";
        }

        if ((scheme is "socks4" or "socks4a") && !string.IsNullOrEmpty(password))
            throw new UriFormatException("SOCKS4 не поддерживает пароль. Используй SOCKS4a или SOCKS5.");

        if (scheme == "socks5" && (Encoding.UTF8.GetByteCount(username ?? "") > 255 ||
                                   Encoding.UTF8.GetByteCount(password ?? "") > 255))
            throw new UriFormatException("Логин или пароль SOCKS5 превышает ограничение в 255 байт.");

        return new ProxyEndpoint(scheme, uri.Host, uri.Port, username, password);
    }

    public static IReadOnlyList<string> ParseCandidates(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return Array.Empty<string>();
        var candidates = new List<string>();
        foreach (var rawLine in input.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = rawLine.Trim().TrimStart('-', '•', '\t', ' ');
            var metadataSeparator = candidate.LastIndexOf(": ", StringComparison.Ordinal);
            if (metadataSeparator >= 0)
                candidate = candidate[(metadataSeparator + 2)..].Trim();
            candidate = candidate.Trim('"');
            if (candidate.Length == 0) continue;

            try
            {
                var parsed = Parse(candidate);
                if (parsed is null) continue;
                AddCandidate(FormatProxyUri(parsed));

                // A scheme-less IP:port is ambiguous. Free proxy lists commonly publish
                // SOCKS5 endpoints as bare host:port, while the legacy parser assumed HTTP.
                // Probe HTTP, HTTPS-proxy and SOCKS5 instead of silently choosing HTTP.
                if (!candidate.Contains("://", StringComparison.Ordinal))
                {
                    AddCandidate(FormatProxyUri(parsed with { Scheme = "https" }));
                    AddCandidate(FormatProxyUri(parsed with { Scheme = "socks5" }));
                }
            }
            catch (FormatException) { }

            void AddCandidate(string value)
            {
                if (!candidates.Contains(value, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(value);
            }
        }
        return candidates;
    }

    private static string FormatProxyUri(ProxyEndpoint endpoint)
    {
        var credentials = endpoint.HasCredentials
            ? $"{Uri.EscapeDataString(endpoint.Username ?? "")}:{Uri.EscapeDataString(endpoint.Password ?? "")}@"
            : "";
        return $"{endpoint.Scheme}://{credentials}{FormatHost(endpoint.Host)}:{endpoint.Port}";
    }

    private static bool LooksLikeHost(string value) =>
        IPAddress.TryParse(value, out _) || value.Equals("localhost", StringComparison.OrdinalIgnoreCase) || value.Contains('.');

    private static string FormatHost(string host) =>
        host.Contains(':') && !host.StartsWith("[", StringComparison.Ordinal)
            ? $"[{host}]"
            : host;

    public static async Task<long> MeasureTcpPingAsync(ProxyEndpoint proxy, CancellationToken token)
    {
        using var client = new TcpClient();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await client.ConnectAsync(proxy.Host, proxy.Port, token);
        stopwatch.Stop();
        return stopwatch.ElapsedMilliseconds;
    }

    public static async Task<Stream> ConnectSocksAsync(
        ProxyEndpoint proxy, DnsEndPoint destination, CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(proxy.Host, proxy.Port, cancellationToken);
            var stream = client.GetStream();
            if (proxy.Scheme == "socks5")
                await NegotiateSocks5Async(stream, proxy, destination, cancellationToken);
            else
                await NegotiateSocks4Async(stream, proxy, destination, cancellationToken);
            return stream;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task NegotiateSocks5Async(
        Stream stream, ProxyEndpoint proxy, DnsEndPoint destination, CancellationToken token)
    {
        var hasAuth = proxy.HasCredentials;
        await stream.WriteAsync(hasAuth
            ? new byte[] { 5, 2, 0, 2 }
            : new byte[] { 5, 1, 0 }, token);
        var method = new byte[2];
        await ReadExactlyAsync(stream, method, token);
        if (method[0] != 5 || method[1] == 0xFF)
            throw new IOException("SOCKS5: сервер не принял доступные методы авторизации.");

        if (method[1] == 2)
        {
            if (!hasAuth) throw new IOException("SOCKS5: сервер требует логин и пароль.");
            var user = Encoding.UTF8.GetBytes(proxy.Username ?? "");
            var pass = Encoding.UTF8.GetBytes(proxy.Password ?? "");
            if (user.Length > 255 || pass.Length > 255) throw new IOException("Слишком длинные данные авторизации SOCKS5.");
            var auth = new byte[3 + user.Length + pass.Length];
            auth[0] = 1; auth[1] = (byte)user.Length;
            Buffer.BlockCopy(user, 0, auth, 2, user.Length);
            auth[2 + user.Length] = (byte)pass.Length;
            Buffer.BlockCopy(pass, 0, auth, 3 + user.Length, pass.Length);
            await stream.WriteAsync(auth, token);
            var authReply = new byte[2];
            await ReadExactlyAsync(stream, authReply, token);
            if (authReply[1] != 0) throw new IOException("SOCKS5: неверный логин или пароль.");
        }
        else if (method[1] != 0)
            throw new IOException($"SOCKS5: неподдерживаемый метод авторизации {method[1]}.");

        using var buffer = new MemoryStream();
        buffer.Write(new byte[] { 5, 1, 0 });
        if (IPAddress.TryParse(destination.Host, out var ip))
        {
            var bytes = ip.GetAddressBytes();
            buffer.WriteByte(bytes.Length == 4 ? (byte)1 : (byte)4);
            buffer.Write(bytes);
        }
        else
        {
            var host = Encoding.ASCII.GetBytes(destination.Host);
            if (host.Length > 255) throw new IOException("Слишком длинное имя хоста для SOCKS5.");
            buffer.WriteByte(3); buffer.WriteByte((byte)host.Length); buffer.Write(host);
        }
        buffer.WriteByte((byte)(destination.Port >> 8));
        buffer.WriteByte((byte)destination.Port);
        await stream.WriteAsync(buffer.ToArray(), token);

        var reply = new byte[4];
        await ReadExactlyAsync(stream, reply, token);
        if (reply[0] != 5 || reply[1] != 0)
            throw new IOException($"SOCKS5: ошибка подключения к сайту (код {reply[1]}).");
        var addressLength = reply[3] switch
        {
            1 => 4,
            4 => 16,
            3 => (await ReadOneAsync(stream, token))[0],
            _ => throw new IOException("SOCKS5: неверный тип адреса в ответе.")
        };
        var tail = new byte[addressLength + 2];
        await ReadExactlyAsync(stream, tail, token);
    }

    private static async Task NegotiateSocks4Async(
        Stream stream, ProxyEndpoint proxy, DnsEndPoint destination, CancellationToken token)
    {
        var user = Encoding.UTF8.GetBytes(proxy.Username ?? "");
        if (user.Length > 255) throw new IOException("Слишком длинный SOCKS4 user ID.");
        var useRemoteDns = proxy.Scheme == "socks4a";
        var isIpv4 = IPAddress.TryParse(destination.Host, out var parsed) &&
            parsed.AddressFamily == AddressFamily.InterNetwork;
        IPAddress address;
        if (isIpv4)
            address = parsed!;
        else if (useRemoteDns)
            address = IPAddress.Parse("0.0.0.1");
        else
        {
            var resolved = await Dns.GetHostAddressesAsync(destination.Host, token);
            address = resolved.FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork)
                ?? throw new IOException("SOCKS4 требует IPv4. Используй socks4a для DNS через прокси.");
        }

        using var request = new MemoryStream();
        request.WriteByte(4); request.WriteByte(1);
        request.WriteByte((byte)(destination.Port >> 8)); request.WriteByte((byte)destination.Port);
        request.Write(address.GetAddressBytes()); request.Write(user); request.WriteByte(0);
        if (useRemoteDns && !isIpv4)
        {
            request.Write(Encoding.ASCII.GetBytes(destination.Host));
            request.WriteByte(0);
        }
        await stream.WriteAsync(request.ToArray(), token);
        var reply = new byte[8];
        await ReadExactlyAsync(stream, reply, token);
        if (reply[1] != 0x5A) throw new IOException($"SOCKS4: сервер отклонил соединение (код {reply[1]}).");
    }

    private static async Task<byte[]> ReadOneAsync(Stream stream, CancellationToken token)
    {
        var value = new byte[1];
        await ReadExactlyAsync(stream, value, token);
        return value;
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), token);
            if (read == 0) throw new EndOfStreamException("Прокси закрыл соединение во время согласования.");
            offset += read;
        }
    }
}
