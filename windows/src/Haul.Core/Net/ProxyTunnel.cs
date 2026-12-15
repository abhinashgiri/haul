using System.Net;
using System.Net.Sockets;
using System.Text;
using Haul.Core.App;

namespace Haul.Core.Net;

/// <summary>
/// Opens TCP connections for FTP (control and data), directly with Happy Eyeballs or through the manual proxy:
/// SOCKS5 (RFC 1928, user/password RFC 1929), SOCKS4 (user ID) or an HTTP proxy's CONNECT.
/// (HTTP downloads don't use this: .NET's handler does its own proxying.)
/// </summary>
internal static class ProxyTunnel
{
    public sealed record Connection(Socket Socket, Stream Stream, IPAddress? RemoteAddress);

    public static async Task<Connection> ConnectAsync(string host, int port, ProxyRoute? route, CancellationToken ct)
    {
        if (route is null)
        {
            var socket = await ConnectDirectAsync(host, port, ct).ConfigureAwait(false);
            return new Connection(socket, new NetworkStream(socket, ownsSocket: true), (socket.RemoteEndPoint as IPEndPoint)?.Address);
        }
        var proxySocket = await ConnectDirectAsync(route.Host, route.Port, ct).ConfigureAwait(false);
        var stream = new NetworkStream(proxySocket, ownsSocket: true);
        try
        {
            switch (route.Kind)
            {
                case ProxyKind.Socks5: await Socks5Async(stream, host, port, route.Credential, ct).ConfigureAwait(false); break;
                case ProxyKind.Socks4: await Socks4Async(stream, host, port, route.Credential, ct).ConfigureAwait(false); break;
                default: await HttpConnectAsync(stream, host, port, route.Credential, ct).ConfigureAwait(false); break;
            }
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        // Through a proxy the server's own address is unknown; passive data connections use the host name.
        return new Connection(proxySocket, stream, null);
    }

    static async Task<Socket> ConnectDirectAsync(string host, int port, CancellationToken ct)
    {
        IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        return await HappyEyeballs.ConnectAsync(addresses, port, ct).ConfigureAwait(false);
    }

    static HaulException ProxyError(string message) => HaulException.Network("Proxy: " + message);

    static async Task Socks5Async(Stream s, string host, int port, NetworkCredential? credential, CancellationToken ct)
    {
        bool withLogin = credential is { UserName.Length: > 0 };
        await s.WriteAsync(withLogin ? new byte[] { 5, 2, 0, 2 } : [5, 1, 0], ct).ConfigureAwait(false);
        byte[] choice = await ReadExactAsync(s, 2, ct).ConfigureAwait(false);
        if (choice[0] != 5) throw ProxyError("the proxy is not a SOCKS5 proxy.");
        if (choice[1] == 2)
        {
            if (!withLogin) throw ProxyError("the SOCKS5 proxy needs a user name and password.");
            byte[] user = Encoding.UTF8.GetBytes(credential!.UserName), pass = Encoding.UTF8.GetBytes(credential.Password);
            if (user.Length > 255 || pass.Length > 255) throw ProxyError("user name or password too long for SOCKS5.");
            var auth = new List<byte> { 1, (byte)user.Length };
            auth.AddRange(user);
            auth.Add((byte)pass.Length);
            auth.AddRange(pass);
            await s.WriteAsync(auth.ToArray(), ct).ConfigureAwait(false);
            byte[] answer = await ReadExactAsync(s, 2, ct).ConfigureAwait(false);
            if (answer[1] != 0) throw ProxyError("the SOCKS5 proxy did not accept the user name or password.");
        }
        else if (choice[1] != 0)
        {
            throw ProxyError("the SOCKS5 proxy accepts none of Haul's login methods.");
        }

        var request = new List<byte> { 5, 1, 0 };
        if (IPAddress.TryParse(host, out var ip))
        {
            request.Add(ip.AddressFamily == AddressFamily.InterNetworkV6 ? (byte)4 : (byte)1);
            request.AddRange(ip.GetAddressBytes());
        }
        else
        {
            byte[] name = Encoding.ASCII.GetBytes(new Uri("http://" + host).IdnHost);
            if (name.Length > 255) throw ProxyError("server name too long.");
            request.Add(3);
            request.Add((byte)name.Length);
            request.AddRange(name);
        }
        request.Add((byte)(port >> 8));
        request.Add((byte)port);
        await s.WriteAsync(request.ToArray(), ct).ConfigureAwait(false);

        byte[] head = await ReadExactAsync(s, 4, ct).ConfigureAwait(false);
        if (head[1] != 0) throw ProxyError(Socks5Reply(head[1]));
        int skip = head[3] switch
        {
            1 => 4,
            4 => 16,
            3 => (await ReadExactAsync(s, 1, ct).ConfigureAwait(false))[0],
            _ => throw ProxyError("unexpected answer."),
        };
        await ReadExactAsync(s, skip + 2, ct).ConfigureAwait(false);
    }

    static string Socks5Reply(byte code) => code switch
    {
        2 => "the proxy does not allow this connection.",
        3 => "the proxy can't reach that network.",
        4 => "the proxy can't reach the server.",
        5 => "the server refused the proxy's connection.",
        6 => "the connection timed out at the proxy.",
        _ => $"the proxy could not connect (SOCKS error {code}).",
    };

    static async Task Socks4Async(Stream s, string host, int port, NetworkCredential? credential, CancellationToken ct)
    {
        IPAddress? ip = IPAddress.TryParse(host, out var literal) ? literal
            : (await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        if (ip is null || ip.AddressFamily != AddressFamily.InterNetwork) throw ProxyError("SOCKS4 can only reach IPv4 addresses.");
        var request = new List<byte> { 4, 1, (byte)(port >> 8), (byte)port };
        request.AddRange(ip.GetAddressBytes());
        request.AddRange(Encoding.ASCII.GetBytes(credential?.UserName ?? ""));
        request.Add(0);
        await s.WriteAsync(request.ToArray(), ct).ConfigureAwait(false);
        byte[] answer = await ReadExactAsync(s, 8, ct).ConfigureAwait(false);
        if (answer[1] != 0x5A) throw ProxyError($"the SOCKS4 proxy refused the connection (code {answer[1]}).");
    }

    static async Task HttpConnectAsync(Stream s, string host, int port, NetworkCredential? credential, CancellationToken ct)
    {
        string authority = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
        var text = new StringBuilder($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\nUser-Agent: {Http.DefaultUserAgent}\r\n");
        if (credential is { UserName.Length: > 0 })
            text.Append("Proxy-Authorization: Basic ")
                .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credential.UserName}:{credential.Password}"))).Append("\r\n");
        text.Append("\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(text.ToString()), ct).ConfigureAwait(false);

        // Read the answer's header byte by byte so nothing of the tunnelled stream is swallowed.
        var header = new StringBuilder();
        var one = new byte[1];
        while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await s.ReadAsync(one, ct).ConfigureAwait(false) == 0) throw ProxyError("the proxy closed the connection.");
            header.Append((char)one[0]);
            if (header.Length > 16 * 1024) throw ProxyError("answer too long.");
        }
        string status = header.ToString().Split("\r\n")[0];
        string[] parts = status.Split(' ', 3);
        if (parts.Length < 2 || !int.TryParse(parts[1], out int code)) throw ProxyError("unexpected answer.");
        if (code == 407) throw ProxyError("the proxy needs a user name and password (or didn't accept them).");
        if (code is < 200 or >= 300) throw ProxyError($"the proxy refused the connection (HTTP {code}).");
    }

    internal static async Task<byte[]> ReadExactAsync(Stream s, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        try { await s.ReadExactlyAsync(buffer, ct).ConfigureAwait(false); }
        catch (EndOfStreamException) { throw ProxyError("the proxy closed the connection."); }
        return buffer;
    }
}
