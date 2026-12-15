using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Haul.Core.Tests;

/// <summary><c>POST /links</c> ("Download all links on this page"): parsing, limits, the event, and no handler → 501.</summary>
public sealed class BridgeLinksTests : IDisposable
{
    const string ExtensionOrigin = "moz-extension://0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0";
    readonly ConcurrentQueue<BridgeLinksRequest> _received = new();
    readonly BrowserBridge _bridge;

    public BridgeLinksTests()
    {
        _bridge = new BrowserBridge("1.2.3", _ => Task.CompletedTask, port: 0);
        Assert.True(_bridge.Start());
    }

    public void Dispose() => _bridge.Dispose();

    void Listen() => _bridge.LinksReceived += r => _received.Enqueue(r);

    async Task<(int Status, string Body, string? AllowOrigin)> Post(string path, string body, string origin = ExtensionOrigin)
    {
        byte[] content = Encoding.UTF8.GetBytes(body);
        string head = $"POST {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nOrigin: {origin}\r\nContent-Type: application/json\r\n" +
                      $"Content-Length: {content.Length}\r\n\r\n";
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _bridge.Port);
        var stream = client.GetStream();
        byte[] request = [.. Encoding.ASCII.GetBytes(head), .. content];
        try { await stream.WriteAsync(request); }
        catch (IOException) { /* answered before reading everything (413) */ }
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var answer = new MemoryStream();
        try { await stream.CopyToAsync(answer, cts.Token); }
        catch (IOException) when (answer.Length > 0) { }
        string text = Encoding.UTF8.GetString(answer.ToArray());
        int split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        string[] lines = text[..split].Split("\r\n");
        string? allow = lines.Skip(1).Where(l => l.StartsWith("Access-Control-Allow-Origin:", StringComparison.OrdinalIgnoreCase))
            .Select(l => l[(l.IndexOf(':') + 1)..].Trim()).FirstOrDefault();
        return (int.Parse(lines[0].Split(' ')[1]), text[(split + 4)..], allow);
    }

    static string Body(object links, object? extra = null)
    {
        var dict = new Dictionary<string, object?> { ["links"] = links };
        if (extra is not null)
            foreach (var p in extra.GetType().GetProperties()) dict[p.Name] = p.GetValue(extra);
        return JsonSerializer.Serialize(dict);
    }

    [Fact]
    public async Task WithoutAHandlerTheExtensionIsToldItIsNotSupported()
    {
        var reply = await Post("/links", Body(new[] { new { url = "https://example.com/a.zip" } }));
        Assert.Equal(501, reply.Status);
        Assert.Equal(ExtensionOrigin, reply.AllowOrigin);   // the extension can read the answer
        Assert.Contains("error", reply.Body);
    }

    [Fact]
    public async Task LinksArriveCleanedWithThePageDetails()
    {
        Listen();
        var links = new object[]
        {
            new { url = "https://example.com/a.zip", text = "  Setup\n\t  file   (64-bit) " },
            new { url = "https://example.com/a.zip", text = "again" },            // repeat: dropped, first text kept
            new { url = "javascript:void(0)", text = "x" },                       // not a web link: skipped
            new { url = "mailto:me@example.com" },
            new { url = "/relative.zip" },
            "http://cdn.example.com/b.iso",                                        // a bare string is accepted too
            new { url = "https://example.com/東京.mp4", text = "" },
            42,
            new { text = "no url" },
        };
        var reply = await Post("/links", Body(links, new
        {
            pageUrl = "https://example.com/downloads", pageTitle = "Downloads — Ünïcødé", referrer = "https://example.com/downloads",
            cookies = "a=1", userAgent = "Mozilla/5.0 Test",
        }));
        Assert.Equal(200, reply.Status);
        Assert.Equal("""{"ok":true,"count":3}""", reply.Body);
        var r = Assert.Single(_received);
        Assert.Equal([
            new BridgeLink("https://example.com/a.zip", "Setup file (64-bit)"),
            new BridgeLink("http://cdn.example.com/b.iso", null),
            new BridgeLink("https://example.com/東京.mp4", null),
        ], r.Links);
        Assert.Equal(("https://example.com/downloads", "Downloads — Ünïcødé", "https://example.com/downloads", "a=1", "Mozilla/5.0 Test"),
            (r.PageUrl, r.PageTitle, r.Referrer, r.Cookies, r.UserAgent));
    }

    [Fact]
    public void PageCookiesGoOnlyToThePagesOwnHost()
    {
        var r = new BridgeLinksRequest([], "https://Example.com/downloads", null, null, "a=1", null);
        Assert.Equal("a=1", r.CookiesFor("https://example.com/files/a.zip"));
        Assert.Equal("a=1", r.CookiesFor("https://EXAMPLE.com:8443/b.zip"));
        Assert.Null(r.CookiesFor("http://example.com/b.zip"));   // not over plain http
        Assert.Null(r.CookiesFor("https://cdn.example.com/a.zip"));
        Assert.Null(r.CookiesFor("https://evil.example/a.zip"));
        Assert.Null(r.CookiesFor("not a url"));
        Assert.Null((r with { PageUrl = null }).CookiesFor("https://example.com/a.zip"));
    }

    [Fact]
    public async Task TextIsCutAndLinksAreCapped()
    {
        Listen();
        var many = Enumerable.Range(0, BrowserBridge.MaxLinks + 50)
            .Select(i => new { url = $"https://example.com/f{i}.bin", text = i == 0 ? new string('x', 1000) : null }).ToArray();
        var reply = await Post("/links", Body(many, new { pageUrl = "file:///C:/x.html" }));
        Assert.Equal(200, reply.Status);
        var r = Assert.Single(_received);
        Assert.Equal(BrowserBridge.MaxLinks, r.Links.Count);
        Assert.Equal(300, r.Links[0].Text!.Length);
        Assert.Null(r.PageUrl);   // only http(s) page addresses are kept
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"url":"https://example.com/a.zip"}""")]
    [InlineData("""{"links":"https://example.com/a.zip"}""")]
    [InlineData("""{"links":[]}""")]
    [InlineData("""{"links":["ftp://example.com/a","file:///etc/passwd"]}""")]
    [InlineData("""{"links":["https://example.com/a"],"pageTitle":{"x":1}}""")]
    public async Task BadListsAreRefused(string body)
    {
        Listen();
        var reply = await Post("/links", body);
        Assert.Equal(400, reply.Status);
        Assert.Empty(_received);
    }

    [Fact]
    public async Task WebPagesCannotSendLinks()
    {
        Listen();
        var reply = await Post("/links", Body(new[] { "https://example.com/a.zip" }), origin: "https://evil.example");
        Assert.Equal(403, reply.Status);
        Assert.Empty(_received);
    }

    [Fact]
    public async Task ListsMayBeUpTo2MBButAddStays1MB()
    {
        Listen();
        string pad = new('p', 200);
        var big = Enumerable.Range(0, 5000).Select(i => new { url = $"https://example.com/{i}/{pad}.bin" }).ToArray();
        string body = Body(big);
        Assert.InRange(Encoding.UTF8.GetByteCount(body), BrowserBridge.MaxBodyBytes + 1, BrowserBridge.MaxLinksBodyBytes);
        Assert.Equal(200, (await Post("/links", body)).Status);
        Assert.Equal(413, (await Post("/add", body)).Status);
        Assert.Equal(413, (await Post("/links", body + new string(' ', BrowserBridge.MaxLinksBodyBytes))).Status);
    }

    [Fact]
    public async Task FailingHandlerGives500()
    {
        _bridge.LinksReceived += _ => throw new InvalidOperationException("window closed");
        Assert.Equal(500, (await Post("/links", Body(new[] { "https://example.com/a.zip" }))).Status);
    }
}
