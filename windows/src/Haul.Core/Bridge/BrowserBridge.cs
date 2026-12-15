using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Haul.Core;

/// <summary>A download handed over by the browser extension (<c>POST /add</c>). Empty strings arrive as null.</summary>
public sealed record BridgeAddRequest(string Url, string? Filename, string? Referrer, string? Cookies, string? UserAgent, string? PageTitle, bool Direct);

/// <summary>
/// The tiny local web server the browser extension talks to (only on this PC, 127.0.0.1:17823).
/// Port of the Mac's BrowserBridge.swift with the same protocol, so the extension works unchanged.
/// <list type="bullet">
/// <item>Only browser extensions may use it: requests must carry an extension Origin (chrome-extension://,
/// moz-extension://, safari-web-extension://). Web pages always send their own Origin and cannot fake it,
/// so a website cannot trigger downloads through Haul. Everything else gets 403.</item>
/// <item>A plain <see cref="TcpListener"/> and a small HTTP/1.1 parser: HttpListener (http.sys) would need an
/// admin URL reservation, and listening on loopback only never triggers a Windows Firewall prompt.</item>
/// <item>One request per connection (Connection: close), size limits and a read timeout, so a stuck or
/// hostile client can't hold anything up.</item>
/// </list>
/// </summary>
public sealed class BrowserBridge : IDisposable
{
    public const int DefaultPort = 17823;
    internal const int MaxHeaderBytes = 64 * 1024;
    internal const int MaxBodyBytes = 1024 * 1024;
    internal const int MaxConnections = 64;
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);
    static readonly string[] ExtensionOrigins = ["chrome-extension://", "moz-extension://", "safari-web-extension://"];

    readonly string _version;
    readonly Func<BridgeAddRequest, Task> _onAdd;
    readonly int _requestedPort;
    readonly Lock _lock = new();
    readonly CancellationTokenSource _cts = new();
    readonly SemaphoreSlim _slots = new(MaxConnections, MaxConnections);
    TcpListener? _listener;
    bool _disposed;

    /// <summary>Raised (on a background thread) whenever the extension pings, so the app can show that setup worked.</summary>
    public event Action? ExtensionSeen;

    /// <summary>The port actually listened on (useful with port 0 in tests).</summary>
    public int Port { get; private set; }

    /// <summary>Where the listener is bound, once started.</summary>
    internal IPEndPoint? LocalEndpoint { get; private set; }

    /// <param name="version">Reported by /ping, e.g. "0.1.0".</param>
    /// <param name="onAdd">Called for every valid /add. The extension waits for it to finish, so return quickly
    /// (queue the download, show the dialog later). If it throws, the extension gets a 500 and lets the browser download.</param>
    public BrowserBridge(string version, Func<BridgeAddRequest, Task> onAdd, int port = DefaultPort)
    {
        _version = version;
        _onAdd = onAdd;
        _requestedPort = port;
        Port = port;
    }

    /// <summary>Starts listening. Returns false if the port is taken (usually another Haul already running).</summary>
    public bool Start()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is not null) return true;
            var listener = new TcpListener(IPAddress.Loopback, _requestedPort);
            // Without this, Windows lets another program bind the same port with SO_REUSEADDR and steal requests.
            if (OperatingSystem.IsWindows()) listener.ExclusiveAddressUse = true;
            try
            {
                listener.Start(MaxConnections);
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                listener.Dispose();
                return false;
            }
            _listener = listener;
            LocalEndpoint = (IPEndPoint)listener.LocalEndpoint;
            Port = LocalEndpoint.Port;
            _ = AcceptLoopAsync(listener, _cts.Token);
            return true;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _cts.Cancel();
            _listener?.Stop();
            _listener = null;
        }
    }

    async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(token); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) when (!token.IsCancellationRequested) { continue; } // a client that gave up while queued
            catch (SocketException) { return; }

            if (!_slots.Wait(0))
            {
                client.Dispose(); // too many at once: drop instead of queuing without bound
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(client, token); }
                catch (Exception) { /* one bad connection never takes the bridge down */ }
                finally
                {
                    client.Dispose();
                    _slots.Release();
                }
            }, CancellationToken.None);
        }
    }

    async Task HandleAsync(TcpClient client, CancellationToken token)
    {
        client.NoDelay = true;
        using var stream = client.GetStream();
        HttpRequest? request;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(ReadTimeout);
            try
            {
                request = await HttpRequest.ReadAsync(stream, timeout.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                await WriteAsync(stream, new Response(408, Error("request timed out")), null, token);
                return;
            }
            catch (BadRequest e)
            {
                await WriteAsync(stream, new Response(e.Status, Error(e.Message)), null, token);
                return;
            }
        }
        if (request is null) return; // closed before sending anything
        var response = await RespondAsync(request);
        await WriteAsync(stream, response, response.AllowOrigin, token);
    }

    async Task<Response> RespondAsync(HttpRequest request)
    {
        string origin = request.Header("origin") ?? "";
        if (!ExtensionOrigins.Any(p => origin.StartsWith(p, StringComparison.Ordinal)) || origin.Any(char.IsControl))
            return new Response(403, Error("only the Haul browser extension may use this"));

        switch (request.Method, request.Path)
        {
            case ("OPTIONS", _):
                return new Response(204, "") { AllowOrigin = origin };
            case ("GET" or "POST", "/ping"):
                try { ExtensionSeen?.Invoke(); }
                catch (Exception) { /* the app's handler must not break the bridge */ }
                return new Response(200, $$"""{"app":"Haul","version":{{JsonSerializer.Serialize(_version)}}}""") { AllowOrigin = origin };
            case ("POST", "/add"):
                if (ParseAdd(request.Body) is not { } add)
                    return new Response(400, Error("bad request")) { AllowOrigin = origin };
                try { await _onAdd(add); }
                catch (Exception) { return new Response(500, Error("Haul could not take the download")) { AllowOrigin = origin }; }
                return new Response(200, """{"ok":true}""") { AllowOrigin = origin };
            default:
                return new Response(404, Error("not found")) { AllowOrigin = origin };
        }
    }

    /// <summary>Reads the /add JSON. Null when it isn't an object with an http(s) "url".</summary>
    internal static BridgeAddRequest? ParseAdd(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            // Missing, null or "" → null; any other non-string → a bad request.
            string? Text(string name)
            {
                if (!root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
                if (v.ValueKind != JsonValueKind.String) throw new FormatException(name);
                return v.GetString() is { Length: > 0 } s ? s : null;
            }

            string? url = Text("url");
            if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var parsed)
                || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) || string.IsNullOrEmpty(parsed.Host))
                return null;
            bool direct = root.TryGetProperty("direct", out var d) && d.ValueKind == JsonValueKind.True;
            return new BridgeAddRequest(url, Text("filename"), Text("referrer"), Text("cookies"), Text("userAgent"), Text("pageTitle"), direct);
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException) { return null; }
    }

    static string Error(string message) => $$"""{"error":{{JsonSerializer.Serialize(message)}}}""";

    static async Task WriteAsync(Stream stream, Response response, string? origin, CancellationToken token)
    {
        byte[] body = Encoding.UTF8.GetBytes(response.Body);
        var head = new StringBuilder();
        head.Append($"HTTP/1.1 {response.Status} {Reason(response.Status)}\r\n");
        head.Append($"Content-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n");
        if (origin is not null)
        {
            head.Append($"Access-Control-Allow-Origin: {origin}\r\nVary: Origin\r\n");
            head.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\nAccess-Control-Allow-Headers: Content-Type\r\n");
            head.Append("Access-Control-Allow-Private-Network: true\r\n");
        }
        head.Append("\r\n");
        using var write = CancellationTokenSource.CreateLinkedTokenSource(token);
        write.CancelAfter(ReadTimeout);
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), write.Token);
            await stream.WriteAsync(body, write.Token);
            await stream.FlushAsync(write.Token);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { /* client left */ }
    }

    static string Reason(int status) => status switch
    {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        408 => "Request Timeout",
        411 => "Length Required",
        413 => "Content Too Large",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        _ => "Unknown",
    };

    sealed record Response(int Status, string Body)
    {
        public string? AllowOrigin { get; init; }
    }

    sealed class BadRequest(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    /// <summary>Minimal HTTP/1.1 request: request line, headers, and a Content-Length body.</summary>
    internal sealed class HttpRequest
    {
        public required string Method { get; init; }
        public required string Path { get; init; }
        public required Dictionary<string, string> Headers { get; init; }
        public required ReadOnlyMemory<byte> Body { get; init; }

        public string? Header(string name) => Headers.GetValueOrDefault(name);

        static readonly byte[] HeaderEnd = "\r\n\r\n"u8.ToArray();

        /// <summary>Returns null if the client closed the connection without sending a request.</summary>
        public static async Task<HttpRequest?> ReadAsync(Stream stream, CancellationToken token)
        {
            var buffer = new byte[8192];
            int filled = 0, headerEnd;
            while ((headerEnd = buffer.AsSpan(0, filled).IndexOf(HeaderEnd)) < 0)
            {
                if (filled >= MaxHeaderBytes) throw new BadRequest(431, "headers too large");
                if (filled == buffer.Length) Array.Resize(ref buffer, Math.Min(buffer.Length * 2, MaxHeaderBytes + HeaderEnd.Length));
                int read = await stream.ReadAsync(buffer.AsMemory(filled), token);
                if (read == 0)
                {
                    if (filled == 0) return null;
                    throw new BadRequest(400, "incomplete request");
                }
                filled += read;
            }
            if (headerEnd > MaxHeaderBytes) throw new BadRequest(431, "headers too large");

            string head = Encoding.Latin1.GetString(buffer, 0, headerEnd);
            string[] lines = head.Split("\r\n");
            string[] first = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) throw new BadRequest(400, "bad request line");

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in lines.Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0) throw new BadRequest(400, "bad header");
                string name = line[..colon].Trim();
                string value = line[(colon + 1)..].Trim();
                // Two different Origin or Content-Length headers: refuse rather than guess which one counts.
                if (headers.TryGetValue(name, out string? earlier) && earlier != value
                    && (name.Equals("origin", StringComparison.OrdinalIgnoreCase) || name.Equals("content-length", StringComparison.OrdinalIgnoreCase)))
                    throw new BadRequest(400, "conflicting headers");
                headers[name] = value;
            }

            if (headers.ContainsKey("transfer-encoding")) throw new BadRequest(411, "send a Content-Length");
            long length = 0;
            if (headers.TryGetValue("content-length", out string? lengthText)
                && (!long.TryParse(lengthText, System.Globalization.NumberStyles.None, null, out length)))
                throw new BadRequest(400, "bad Content-Length");
            if (length > MaxBodyBytes) throw new BadRequest(413, "request too large");

            var body = new byte[length];
            int bodyStart = headerEnd + HeaderEnd.Length;
            int already = Math.Min(filled - bodyStart, (int)length);
            buffer.AsSpan(bodyStart, already).CopyTo(body);
            int got = already;
            while (got < length)
            {
                int read = await stream.ReadAsync(body.AsMemory(got), token);
                if (read == 0) throw new BadRequest(400, "incomplete body");
                got += read;
            }

            string target = first[1];
            int query = target.IndexOfAny(['?', '#']);
            return new HttpRequest
            {
                Method = first[0],
                Path = query < 0 ? target : target[..query],
                Headers = headers,
                Body = body,
            };
        }
    }
}
