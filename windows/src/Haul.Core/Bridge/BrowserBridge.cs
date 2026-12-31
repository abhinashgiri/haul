using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Haul.Core;

/// <summary>A download handed over by the browser extension (<c>POST /add</c>). Empty strings arrive as null.</summary>
public sealed record BridgeAddRequest(string Url, string? Filename, string? Referrer, string? Cookies, string? UserAgent, string? PageTitle, bool Direct);

/// <summary>One link from a page: its http(s) address and the link's text (or alt/title), if any.</summary>
public sealed record BridgeLink(string Url, string? Text);

/// <summary>
/// "Download all links on this page" (<c>POST /links</c>): every link the extension found on a page, for the user to
/// pick from (IDM's import list). Links are http(s) only, without repeats, at most <see cref="BrowserBridge.MaxLinks"/>.
/// Cookies/UserAgent/Referrer are those of the page, to send with the downloads the user picks.
/// </summary>
public sealed record BridgeLinksRequest(IReadOnlyList<BridgeLink> Links, string? PageUrl, string? PageTitle, string? Referrer,
    string? Cookies, string? UserAgent)
{
    /// <summary>
    /// The Cookie header to send with a picked link: the page's cookies, but only to links on the page's own host and
    /// scheme (they are that site's cookies; sending them to other sites, or over http from an https page, would leak
    /// them). Null otherwise.
    /// </summary>
    public string? CookiesFor(string url) =>
        Cookies is not null && PageUrl is not null
        && Uri.TryCreate(url, UriKind.Absolute, out var link) && Uri.TryCreate(PageUrl, UriKind.Absolute, out var page)
        && link.Scheme == page.Scheme && string.Equals(link.IdnHost, page.IdnHost, StringComparison.OrdinalIgnoreCase)
            ? Cookies : null;
}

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
/// hostile client can't hold anything up. A request refused early is still read to its end, within limits
/// (<see cref="DrainAsync"/>), so the client gets to see the answer.</item>
/// </list>
/// </summary>
public sealed class BrowserBridge : IDisposable
{
    public const int DefaultPort = 17823;
    internal const int MaxHeaderBytes = 64 * 1024;
    internal const int MaxBodyBytes = 1024 * 1024;
    internal const int MaxLinksBodyBytes = 2 * 1024 * 1024;
    /// <summary>Most links one /links request may carry; more are dropped (the extension sends no more than this).</summary>
    public const int MaxLinks = 5000;
    const int MaxLinkText = 300;
    internal const int MaxConnections = 64;
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);
    /// <summary>After refusing a request early: how long, and how much, of the rest of it is still read (and thrown away).</summary>
    internal static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(3);
    internal const int MaxDrainBytes = 8 * 1024 * 1024;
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

    /// <summary>
    /// Raised (on a background thread) for every valid <c>POST /links</c>: show the list of links to pick from.
    /// Return quickly (dispatch to the UI). With no handler attached, /links answers 501 and the extension tells the
    /// user this Haul can't pick from page links (the same as older Haul versions, which answer 404).
    /// If the handler throws, the extension gets a 500.
    /// </summary>
    public event Action<BridgeLinksRequest>? LinksReceived;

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
                await DrainAsync(client.Client, token);
                return;
            }
            catch (BadRequest e)
            {
                await WriteAsync(stream, new Response(e.Status, Error(e.Message)), null, token);
                await DrainAsync(client.Client, token);
                return;
            }
        }
        if (request is null) return; // closed before sending anything
        var response = await RespondAsync(request);
        await WriteAsync(stream, response, response.AllowOrigin, token);
    }

    /// <summary>
    /// For an answer sent before the whole request was read: says "that's all" (FIN), then reads and drops what the
    /// client is still sending, until it closes. Closing a socket with unread data resets the connection instead, and
    /// Windows then throws away an answer the client hasn't read yet: the browser would report a network error, not
    /// our 413. Bounded in time and bytes, so a client that never stops can't keep its slot.
    /// </summary>
    static async Task DrainAsync(Socket socket, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(DrainTimeout);
        try
        {
            socket.Shutdown(SocketShutdown.Send);
            var scrap = new byte[64 * 1024];
            for (long total = 0; total < MaxDrainBytes;)
            {
                int read = await socket.ReceiveAsync(scrap.AsMemory(), SocketFlags.None, limit.Token);
                if (read == 0) return;
                total += read;
            }
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException) { /* client left, or took too long */ }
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
            case ("POST", "/links"):
                if (LinksReceived is not { } onLinks)
                    return new Response(501, Error("this Haul can't pick from page links")) { AllowOrigin = origin };
                if (ParseLinks(request.Body) is not { } links)
                    return new Response(400, Error("bad request")) { AllowOrigin = origin };
                try { onLinks(links); }
                catch (Exception) { return new Response(500, Error("Haul could not take the links")) { AllowOrigin = origin }; }
                return new Response(200, $$"""{"ok":true,"count":{{links.Links.Count}}}""") { AllowOrigin = origin };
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

    static bool IsWebUrl(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out var parsed)
        && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps) && !string.IsNullOrEmpty(parsed.Host);

    /// <summary>
    /// Reads the /links JSON. Null when it isn't an object with a "links" array holding at least one usable link.
    /// Entries that aren't http(s) links are skipped (not an error); repeats are dropped (first text wins);
    /// texts are trimmed, whitespace collapsed, cut to 300 characters; at most <see cref="MaxLinks"/> links.
    /// </summary>
    internal static BridgeLinksRequest? ParseLinks(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("links", out var array) || array.ValueKind != JsonValueKind.Array) return null;

            static string? Text(JsonElement obj, string name)
            {
                if (!obj.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
                if (v.ValueKind != JsonValueKind.String) throw new FormatException(name);
                return v.GetString() is { Length: > 0 } s ? s : null;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var links = new List<BridgeLink>();
            foreach (var entry in array.EnumerateArray())
            {
                if (links.Count >= MaxLinks) break;
                string? url;
                string? text = null;
                if (entry.ValueKind == JsonValueKind.String) url = entry.GetString();
                else if (entry.ValueKind == JsonValueKind.Object)
                {
                    url = entry.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                    if (entry.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) text = CleanText(t.GetString());
                }
                else continue;
                if (!IsWebUrl(url) || !seen.Add(url!)) continue;
                links.Add(new BridgeLink(url!, text));
            }
            if (links.Count == 0) return null;
            string? pageUrl = Text(root, "pageUrl");
            return new BridgeLinksRequest(links, IsWebUrl(pageUrl) ? pageUrl : null, Text(root, "pageTitle"), Text(root, "referrer"),
                Text(root, "cookies"), Text(root, "userAgent"));
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException) { return null; }
    }

    static string? CleanText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sb = new StringBuilder();
        bool space = false;
        foreach (char c in text.Trim())
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c)) { space = true; continue; }
            if (space && sb.Length > 0) sb.Append(' ');
            space = false;
            sb.Append(c);
            if (sb.Length >= MaxLinkText) break;
        }
        return sb.Length > 0 ? sb.ToString() : null;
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
            string target = first[1];
            int query = target.IndexOfAny(['?', '#']);
            string path = query < 0 ? target : target[..query];
            if (length > (path == "/links" ? MaxLinksBodyBytes : MaxBodyBytes)) throw new BadRequest(413, "request too large");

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

            return new HttpRequest
            {
                Method = first[0],
                Path = path,
                Headers = headers,
                Body = body,
            };
        }
    }
}
