using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;

namespace Haul.Core.Net;

internal readonly record struct FtpReply(int Code, string Text)
{
    public bool Is(int first) => Code / 100 == first;
    public override string ToString() => $"{Code} {Text}";
}

/// <summary>
/// A minimal FTP client (RFC 959, 2228, 2389, 2428, 3659) for downloading: one control connection, passive
/// data connections (EPSV, then PASV), binary mode, SIZE/MDTM/REST, UTF-8 names, and FTPS: <c>ftps://</c> uses
/// explicit TLS (AUTH TLS, then PROT P for data), port 990 means implicit TLS. Through a manual proxy both
/// connections are tunnelled (SOCKS5/SOCKS4/HTTP CONNECT). Used by one worker at a time; <see cref="Dispose"/>
/// may be called from another thread to stop it.
/// </summary>
internal sealed partial class FtpSession : IDisposable
{
    /// <summary>Tests only: accept the test server's self-signed certificate.</summary>
    internal static RemoteCertificateValidationCallback? CertificateValidation;

    internal const string AnonymousUser = "anonymous";
    internal const string AnonymousPassword = "haul@";

    readonly string _host;
    readonly int _port;
    readonly bool _tls;
    readonly bool _implicitTls;
    readonly ProxyRoute? _route;
    IPAddress? _serverAddress;
    ProxyTunnel.Connection? _connection;
    Stream? _control;
    readonly byte[] _buffer = new byte[8192];
    int _bufferStart, _bufferEnd;
    bool _protectData;
    bool _noEpsv;
    Socket? _dataSocket;
    Stream? _data;
    int _disposed;

    /// <summary>Set after an error that leaves the control connection in an unknown state; open a new session.</summary>
    public bool Broken { get; private set; }

    FtpSession(Uri url, NetworkConfig config)
    {
        _host = url.IdnHost.Trim('[', ']');
        _tls = url.Scheme == "ftps";
        _port = url.Port > 0 ? url.Port : 21;
        _implicitTls = _tls && _port == 990;
        _route = config.RouteFor(url);
    }

    /// <summary>The file's path for FTP commands: the link's path relative to the login folder (RFC 1738); "/%2F…" is absolute.</summary>
    internal static string PathOf(Uri url)
    {
        string raw = url.AbsolutePath;
        if (raw.StartsWith('/')) raw = raw[1..];
        int type = raw.IndexOf(";type=", StringComparison.OrdinalIgnoreCase);
        if (type >= 0) raw = raw[..type];
        string path = Uri.UnescapeDataString(raw);
        if (path.Length == 0) throw HaulException.Ftp(550, "No file name in the link.", "file");
        if (path.Contains('\r') || path.Contains('\n') || path.Contains('\0')) throw HaulException.NotHttp();
        return path;
    }

    /// <summary>
    /// Connects and logs in, binary mode. Login: <paramref name="credential"/> (the download's own), else the link's
    /// user:password, else a saved site login, else anonymous.
    /// </summary>
    public static async Task<FtpSession> OpenAsync(Uri url, TimeSpan timeout, CancellationToken cancellationToken,
        NetworkCredential? credential = null)
    {
        var config = NetworkConfig.Current;
        var session = new FtpSession(url, config);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            await session.LoginAsync(credential ?? config.LoginFor(url), cts.Token).ConfigureAwait(false);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    async Task LoginAsync(NetworkCredential? login, CancellationToken ct)
    {
        _connection = await ProxyTunnel.ConnectAsync(_host, _port, _route, ct).ConfigureAwait(false);
        _connection.Socket.NoDelay = true;
        _serverAddress = _connection.RemoteAddress;
        _control = _connection.Stream;
        if (_implicitTls) _control = await StartTlsAsync(_control, ct).ConfigureAwait(false);

        var greeting = await ReadReplyAsync(ct).ConfigureAwait(false);
        while (greeting.Code == 120) greeting = await ReadReplyAsync(ct).ConfigureAwait(false);
        if (greeting.Code != 220) throw HaulException.Ftp(greeting.Code, greeting.Text);

        if (_tls && !_implicitTls)
        {
            var auth = await CommandAsync("AUTH TLS", ct).ConfigureAwait(false);
            if (auth.Code != 234)
                throw new HaulException(HaulErrorKind.BadStatus,
                    $"The FTP server does not offer encrypted (FTPS) connections ({auth}). Try the link with ftp:// instead.", auth.Code);
            _control = await StartTlsAsync(_control, ct).ConfigureAwait(false);
        }

        string user = login is { UserName.Length: > 0 } ? login.UserName : AnonymousUser;
        string password = login is { UserName.Length: > 0 } ? login.Password : AnonymousPassword;
        var reply = await CommandAsync("USER " + user, ct).ConfigureAwait(false);
        if (reply.Code == 331) reply = await CommandAsync("PASS " + password, ct).ConfigureAwait(false);
        if (reply.Code == 332) throw HaulException.LoginFailed($"The FTP server wants an account name, which Haul doesn't support ({reply}).");
        if (reply.Code is not (230 or 202))
        {
            if (reply.Code == 530 || reply.Is(5)) throw HaulException.Ftp(530, reply.Text);
            throw HaulException.Ftp(reply.Code, reply.Text);
        }

        if (_tls)
        {
            // Never fall back to unencrypted file data on an ftps:// link.
            var pbsz = await CommandAsync("PBSZ 0", ct).ConfigureAwait(false);
            if (!pbsz.Is(2))
                throw new HaulException(HaulErrorKind.BadStatus,
                    $"The FTP server did not accept encrypting the file transfer ({pbsz}). Haul won't download an ftps:// link unencrypted.", pbsz.Code);
            var prot = await CommandAsync("PROT P", ct).ConfigureAwait(false);
            if (!prot.Is(2))
                throw new HaulException(HaulErrorKind.BadStatus,
                    $"The FTP server did not accept encrypting the file transfer ({prot}). Haul won't download an ftps:// link unencrypted.", prot.Code);
            _protectData = true;
        }
        await CommandAsync("OPTS UTF8 ON", ct).ConfigureAwait(false); // ignored by servers that are UTF-8 anyway
        var type = await CommandAsync("TYPE I", ct).ConfigureAwait(false);
        if (!type.Is(2)) throw HaulException.Ftp(type.Code, type.Text);
    }

    async Task<Stream> StartTlsAsync(Stream inner, CancellationToken ct)
    {
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = _host,
                RemoteCertificateValidationCallback = CertificateValidation,
            }, ct).ConfigureAwait(false);
        }
        catch (AuthenticationException e)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw HaulException.Network($"The FTP server's encrypted connection could not be trusted ({e.Message}).", e);
        }
        return ssl;
    }

    // MARK: Commands

    public async Task<FtpReply> CommandAsync(string command, CancellationToken ct)
    {
        if (command.Contains('\r') || command.Contains('\n')) throw new ArgumentException("bad FTP command");
        var control = _control ?? throw new ObjectDisposedException(nameof(FtpSession));
        try
        {
            await control.WriteAsync(Encoding.UTF8.GetBytes(command + "\r\n"), ct).ConfigureAwait(false);
            await control.FlushAsync(ct).ConfigureAwait(false);
            return await ReadReplyAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            Broken = true;
            throw; // errors never include the command text: it may hold the password
        }
    }

    async Task<FtpReply> ReadReplyAsync(CancellationToken ct)
    {
        string first = await ReadLineAsync(ct).ConfigureAwait(false);
        if (first.Length < 3 || !int.TryParse(first.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out int code))
        {
            Broken = true;
            throw HaulException.Network($"The FTP server sent something unexpected: {Shorten(first)}");
        }
        string text = first.Length > 4 ? first[4..] : "";
        if (first.Length > 3 && first[3] == '-')
        {
            string end = first[..3] + " ";
            while (true)
            {
                string line = await ReadLineAsync(ct).ConfigureAwait(false);
                if (line.StartsWith(end, StringComparison.Ordinal) || line == first[..3]) break;
            }
        }
        return new FtpReply(code, text.Trim());
    }

    static string Shorten(string s) => s.Length > 120 ? s[..120] + "…" : s;

    async Task<string> ReadLineAsync(CancellationToken ct)
    {
        var control = _control ?? throw new ObjectDisposedException(nameof(FtpSession));
        using var line = new MemoryStream();
        while (true)
        {
            int newline = Array.IndexOf(_buffer, (byte)'\n', _bufferStart, _bufferEnd - _bufferStart);
            if (newline >= 0)
            {
                line.Write(_buffer, _bufferStart, newline - _bufferStart);
                _bufferStart = newline + 1;
                return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
            }
            line.Write(_buffer, _bufferStart, _bufferEnd - _bufferStart);
            if (line.Length > 64 * 1024) { Broken = true; throw HaulException.Network("The FTP server sent a line that is too long."); }
            _bufferStart = _bufferEnd = 0;
            int read = await control.ReadAsync(_buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                Broken = true;
                throw HaulException.Network("The FTP server closed the connection.");
            }
            _bufferEnd = read;
        }
    }

    // MARK: File information

    /// <summary>Size in bytes, or null when the server has no SIZE command. 550 (not there) throws.</summary>
    public async Task<long?> SizeAsync(string path, CancellationToken ct)
    {
        var reply = await CommandAsync("SIZE " + path, ct).ConfigureAwait(false);
        if (reply.Code == 213 && long.TryParse(reply.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long size)) return size;
        if (reply.Code == 550) throw HaulException.Ftp(550, reply.Text, "file");
        return null;
    }

    /// <summary>Modification time from MDTM as an HTTP date (used like Last-Modified to check a resume), or null.</summary>
    public async Task<string?> ModifiedAsync(string path, CancellationToken ct)
    {
        var reply = await CommandAsync("MDTM " + path, ct).ConfigureAwait(false);
        if (reply.Code != 213) return null;
        string t = reply.Text.Trim();
        if (t.Length >= 14 && DateTime.TryParseExact(t[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var when))
            return when.ToString("r", CultureInfo.InvariantCulture);
        return null;
    }

    /// <summary>True when the server accepts REST in binary mode (needed to resume and to split the file).</summary>
    public async Task<bool> SupportsRestartAsync(CancellationToken ct)
    {
        var reply = await CommandAsync("REST 1", ct).ConfigureAwait(false);
        if (reply.Code != 350) return false;
        await CommandAsync("REST 0", ct).ConfigureAwait(false);
        return true;
    }

    // MARK: Transfers

    /// <summary>
    /// Starts sending the file from <paramref name="offset"/> and returns the data stream. Read it to the end and
    /// call <see cref="FinishTransferAsync"/>, or stop early with <see cref="AbortTransferAsync"/>.
    /// </summary>
    public async Task<Stream> RetrieveAsync(string path, long offset, CancellationToken ct)
    {
        if (offset > 0)
        {
            var rest = await CommandAsync("REST " + offset.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
            if (rest.Code != 350) throw HaulException.Ftp(rest.Code, rest.Text);
        }
        var (socket, stream) = await OpenDataConnectionAsync(ct).ConfigureAwait(false);
        _dataSocket = socket;
        _data = stream;
        var reply = await CommandAsync("RETR " + path, ct).ConfigureAwait(false);
        if (reply.Code is not (125 or 150))
        {
            CloseData(reset: true);
            if (reply.Is(2)) Broken = true; // finished without a transfer: we can't tell where we are
            throw HaulException.Ftp(reply.Code, reply.Text, "file");
        }
        if (_protectData)
        {
            var ssl = new SslStream(_data, leaveInnerStreamOpen: false);
            _data = ssl;
            try
            {
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = _host,
                    RemoteCertificateValidationCallback = CertificateValidation,
                }, ct).ConfigureAwait(false);
            }
            catch (AuthenticationException e)
            {
                Broken = true;
                throw HaulException.Network($"The FTP server's encrypted data connection failed ({e.Message}).", e);
            }
        }
        return _data;
    }

    async Task<(Socket, Stream)> OpenDataConnectionAsync(CancellationToken ct)
    {
        string dataHost = _serverAddress?.ToString() ?? _host;
        int port = -1;
        if (!_noEpsv)
        {
            var epsv = await CommandAsync("EPSV", ct).ConfigureAwait(false);
            if (epsv.Code == 229 && EpsvPort().Match(epsv.Text) is { Success: true } m) port = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            else _noEpsv = true;
        }
        if (port < 0)
        {
            var pasv = await CommandAsync("PASV", ct).ConfigureAwait(false);
            var m = PasvAddress().Match(pasv.Text);
            if (pasv.Code != 227 || !m.Success) throw HaulException.Ftp(pasv.Code, pasv.Text);
            // Use the control connection's address, not the one in the reply: servers behind NAT often report a
            // private address, and connecting elsewhere than the server is a known FTP abuse (like curl's default).
            port = int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture) * 256 + int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture);
        }
        if (port is <= 0 or > 65535) throw HaulException.Network("The FTP server gave a bad data port.");
        var connection = await ProxyTunnel.ConnectAsync(dataHost, port, _route, ct).ConfigureAwait(false);
        return (connection.Socket, connection.Stream);
    }

    [GeneratedRegex(@"\|\|\|(\d+)\|")]
    private static partial Regex EpsvPort();
    [GeneratedRegex(@"(\d+),(\d+),(\d+),(\d+),(\d+),(\d+)")]
    private static partial Regex PasvAddress();

    /// <summary>After the data stream ended: the server must confirm the transfer (226/250).</summary>
    public async Task FinishTransferAsync(CancellationToken ct)
    {
        CloseData(reset: false);
        var reply = await ReadReplyAsync(ct).ConfigureAwait(false);
        if (!reply.Is(2))
        {
            if (!reply.Is(4) && !reply.Is(5)) Broken = true;
            throw HaulException.Ftp(reply.Code, reply.Text);
        }
    }

    /// <summary>
    /// Stops a transfer early by resetting the data connection, then resynchronises the control connection: servers
    /// answer an interrupted RETR with 426 or 451, some with 426 and then 226, some with 226 alone (all data already
    /// sent). So Haul sends NOOP and reads until it has seen both the transfer's final reply and NOOP's 200; every
    /// reply before that is stale and dropped. If that doesn't work out within a few seconds, the session is marked
    /// broken and the next transfer logs in on a fresh connection, so a stale reply is never read as a new answer.
    /// </summary>
    public async Task AbortTransferAsync()
    {
        CloseData(reset: true);
        if (Broken || _control is null) return;
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await _control.WriteAsync("NOOP\r\n"u8.ToArray(), wait.Token).ConfigureAwait(false);
            await _control.FlushAsync(wait.Token).ConfigureAwait(false);
            bool transferEnded = false, noopAnswered = false;
            for (int replies = 0; !(transferEnded && noopAnswered); replies++)
            {
                if (replies >= 6) { Broken = true; return; }
                var reply = await ReadReplyAsync(wait.Token).ConfigureAwait(false);
                if (reply.Code == 200) noopAnswered = true;
                else if (reply.Is(2) || reply.Is(4) || reply.Is(5)) transferEnded = true;
                else if (reply.Is(1)) continue; // a late "150" can't happen after RETR's preliminary reply was read, but be safe
                else { Broken = true; return; }
            }
        }
        catch (Exception) { Broken = true; }
    }

    void CloseData(bool reset)
    {
        var socket = Interlocked.Exchange(ref _dataSocket, null);
        var data = Interlocked.Exchange(ref _data, null);
        try
        {
            if (reset && socket is not null) socket.LingerState = new LingerOption(true, 0);
        }
        catch (Exception) { }
        try { data?.Dispose(); } catch (Exception) { }
        try { socket?.Dispose(); } catch (Exception) { }
    }

    /// <summary>Says goodbye politely (best effort) and closes.</summary>
    public async Task QuitAsync()
    {
        if (!Broken && _control is not null)
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await CommandAsync("QUIT", wait.Token).ConfigureAwait(false); } catch (Exception) { }
        }
        Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Broken = true;
        CloseData(reset: true);
        try { _control?.Dispose(); } catch (Exception) { }
        try { _connection?.Socket.Dispose(); } catch (Exception) { }
    }
}

/// <summary>The FTP version of the probe: log in, SIZE, MDTM and whether REST works.</summary>
internal static class FtpProber
{
    public static async Task<RemoteInfo> ProbeAsync(Uri url, TimeSpan timeout, CancellationToken cancellationToken,
        NetworkCredential? credential = null)
    {
        string path = FtpSession.PathOf(url);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        FtpSession? session = null;
        try
        {
            session = await FtpSession.OpenAsync(url, timeout, cts.Token, credential).ConfigureAwait(false);
            long? size = await session.SizeAsync(path, cts.Token).ConfigureAwait(false);
            string? modified = await session.ModifiedAsync(path, cts.Token).ConfigureAwait(false);
            bool restart = size is > 1 && await session.SupportsRestartAsync(cts.Token).ConfigureAwait(false);
            string name = Prober.LastPathComponent(url);
            return new RemoteInfo
            {
                OriginalUrl = url,
                FinalUrl = url,
                Size = size,
                AcceptsRanges = restart,
                LastModified = modified,
                SuggestedFilename = FileNames.Sanitize(name.Length > 0 ? name : "download"),
            };
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            throw Error(e);
        }
        finally
        {
            if (session is not null) await session.QuitAsync().ConfigureAwait(false);
        }
    }

    internal static HaulException Error(Exception e) => e switch
    {
        HaulException h => h,
        OperationCanceledException or TimeoutException => HaulException.Network("The FTP server did not answer in time.", e),
        SocketException s => HaulException.Network($"Could not connect to the FTP server ({s.Message}).", e),
        _ => Http.NetworkError(e),
    };
}
