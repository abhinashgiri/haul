using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Haul.Core.Tests;

/// <summary>The extension bridge, spoken to over raw sockets like a browser would (port 0: a free port).</summary>
public sealed class BridgeTests : IDisposable
{
    const string ExtensionOrigin = "chrome-extension://abcdefghijklmnopabcdefghijklmnop";
    readonly ConcurrentQueue<BridgeAddRequest> _adds = new();
    readonly BrowserBridge _bridge;
    int _seen;

    public BridgeTests()
    {
        _bridge = new BrowserBridge("1.2.3", add => { _adds.Enqueue(add); return Task.CompletedTask; }, port: 0);
        _bridge.ExtensionSeen += () => Interlocked.Increment(ref _seen);
        Assert.True(_bridge.Start());
    }

    public void Dispose() => _bridge.Dispose();

    sealed record Reply(int Status, Dictionary<string, string> Headers, string Body)
    {
        public string? Header(string name) => Headers.GetValueOrDefault(name);
    }

    static async Task<Reply> SendRaw(int port, byte[] request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        try { await stream.WriteAsync(request); }
        catch (IOException) { /* the server may answer and close before reading everything */ }
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var answer = new MemoryStream();
        try { await stream.CopyToAsync(answer, cts.Token); }
        catch (IOException) when (answer.Length > 0) { /* reset after the answer */ }
        string text = Encoding.UTF8.GetString(answer.ToArray());
        int split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(split > 0, "no HTTP answer: " + text);
        string[] lines = text[..split].Split("\r\n");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1)) headers[line[..line.IndexOf(':')]] = line[(line.IndexOf(':') + 1)..].Trim();
        return new Reply(int.Parse(lines[0].Split(' ')[1]), headers, text[(split + 4)..]);
    }

    Task<Reply> Send(string method, string path, string? origin, string? body = null, string? extraHeaders = null)
    {
        byte[] content = body is null ? [] : Encoding.UTF8.GetBytes(body);
        var head = new StringBuilder($"{method} {path} HTTP/1.1\r\nHost: 127.0.0.1:{_bridge.Port}\r\n");
        if (origin is not null) head.Append($"Origin: {origin}\r\n");
        if (body is not null) head.Append($"Content-Type: application/json\r\nContent-Length: {content.Length}\r\n");
        head.Append(extraHeaders);
        head.Append("\r\n");
        return SendRaw(_bridge.Port, [.. Encoding.ASCII.GetBytes(head.ToString()), .. content]);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("GET")]
    public async Task PingFromExtensionAnswersAndIsSeen(string method)
    {
        var reply = await Send(method, "/ping", ExtensionOrigin);
        Assert.Equal(200, reply.Status);
        using var json = JsonDocument.Parse(reply.Body);
        Assert.Equal("Haul", json.RootElement.GetProperty("app").GetString());
        Assert.Equal("1.2.3", json.RootElement.GetProperty("version").GetString());
        Assert.Equal(ExtensionOrigin, reply.Header("Access-Control-Allow-Origin"));
        Assert.Equal("application/json", reply.Header("Content-Type"));
        Assert.Equal(1, Volatile.Read(ref _seen));
    }

    [Theory]
    [InlineData("moz-extension://1234-5678")]
    [InlineData("safari-web-extension://ABCD")]
    public async Task OtherExtensionOriginsAreAccepted(string origin)
    {
        Assert.Equal(200, (await Send("POST", "/ping", origin)).Status);
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("http://127.0.0.1:8780")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("https://chrome-extension://x")]
    [InlineData("CHROME-EXTENSION://abc")]
    [InlineData(null)]
    public async Task WebPagesAndMissingOriginAreRefused(string? origin)
    {
        foreach (var (method, path, body) in new[] { ("POST", "/ping", (string?)null), ("POST", "/add", """{"url":"http://example.com/a.zip"}"""), ("OPTIONS", "/add", null) })
        {
            var reply = await Send(method, path, origin, body);
            Assert.Equal(403, reply.Status);
            Assert.Null(reply.Header("Access-Control-Allow-Origin")); // the page can't even read the refusal
        }
        Assert.Empty(_adds);
        Assert.Equal(0, Volatile.Read(ref _seen));
    }

    [Fact]
    public async Task PreflightAllowsTheExtensionIncludingPrivateNetwork()
    {
        var reply = await Send("OPTIONS", "/add", ExtensionOrigin, extraHeaders:
            "Access-Control-Request-Method: POST\r\nAccess-Control-Request-Headers: content-type\r\nAccess-Control-Request-Private-Network: true\r\n");
        Assert.Equal(204, reply.Status);
        Assert.Equal(ExtensionOrigin, reply.Header("Access-Control-Allow-Origin"));
        Assert.Contains("POST", reply.Header("Access-Control-Allow-Methods"));
        Assert.Contains("OPTIONS", reply.Header("Access-Control-Allow-Methods"));
        Assert.Equal("Content-Type", reply.Header("Access-Control-Allow-Headers"));
        Assert.Equal("true", reply.Header("Access-Control-Allow-Private-Network"));
        Assert.Equal("close", reply.Header("Connection"));
        Assert.Equal(0, Volatile.Read(ref _seen));
    }

    [Fact]
    public async Task AddPassesEveryFieldIncludingNonAscii()
    {
        string body = JsonSerializer.Serialize(new
        {
            url = "https://example.com/files/%E6%9D%B1%E4%BA%AC.zip?x=1",
            filename = "видео 東京 🎬.zip",
            referrer = "https://example.com/page",
            cookies = "a=1; b=ü",
            userAgent = "Mozilla/5.0 Test",
            pageTitle = "Ünïcødé — 東京",
            direct = true,
        });
        var reply = await Send("POST", "/add", ExtensionOrigin, body);
        Assert.Equal(200, reply.Status);
        Assert.Equal("""{"ok":true}""", reply.Body);
        var add = Assert.Single(_adds);
        Assert.Equal(new BridgeAddRequest("https://example.com/files/%E6%9D%B1%E4%BA%AC.zip?x=1", "видео 東京 🎬.zip",
            "https://example.com/page", "a=1; b=ü", "Mozilla/5.0 Test", "Ünïcødé — 東京", true), add);
    }

    [Fact]
    public async Task AddWithOnlyUrlLeavesTheRestEmpty()
    {
        // What background.js sends for a right-click: no filename (undefined is dropped), empty cookies.
        var reply = await Send("POST", "/add", ExtensionOrigin, """{"url":"http://127.0.0.1:8765/odd.bin","cookies":"","pageTitle":null,"direct":false}""");
        Assert.Equal(200, reply.Status);
        Assert.Equal(new BridgeAddRequest("http://127.0.0.1:8765/odd.bin", null, null, null, null, null, false), Assert.Single(_adds));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"filename":"a.zip"}""")]
    [InlineData("""{"url":""}""")]
    [InlineData("""{"url":42}""")]
    [InlineData("""{"url":"ftp://example.com/a.zip"}""")]
    [InlineData("""{"url":"file:///C:/Windows/win.ini"}""")]
    [InlineData("""{"url":"javascript:alert(1)"}""")]
    [InlineData("""{"url":"/relative/path"}""")]
    [InlineData("""{"url":"http://example.com/a","filename":{"x":1}}""")]
    public async Task BadAddIsRefused(string body)
    {
        var reply = await Send("POST", "/add", ExtensionOrigin, body);
        Assert.Equal(400, reply.Status);
        Assert.Equal(ExtensionOrigin, reply.Header("Access-Control-Allow-Origin")); // the extension can read why
        Assert.Empty(_adds);
    }

    [Fact]
    public async Task UnknownRoutesAndMethodsAre404()
    {
        Assert.Equal(404, (await Send("GET", "/add", ExtensionOrigin)).Status);
        Assert.Equal(404, (await Send("POST", "/shutdown", ExtensionOrigin, "{}")).Status);
        Assert.Equal(200, (await Send("POST", "/ping?x=1", ExtensionOrigin)).Status); // query ignored, like the Mac
    }

    [Fact]
    public async Task OversizedBodyIsRefusedWithoutReadingIt()
    {
        var reply = await SendRaw(_bridge.Port, Encoding.ASCII.GetBytes(
            $"POST /add HTTP/1.1\r\nOrigin: {ExtensionOrigin}\r\nContent-Length: {BrowserBridge.MaxBodyBytes + 1}\r\n\r\n{{"));
        Assert.Equal(413, reply.Status);
        Assert.Empty(_adds);
    }

    [Fact]
    public async Task OversizedHeadersAreRefused()
    {
        string huge = new('a', BrowserBridge.MaxHeaderBytes + 10);
        var reply = await SendRaw(_bridge.Port, Encoding.ASCII.GetBytes($"POST /ping HTTP/1.1\r\nOrigin: {ExtensionOrigin}\r\nX-Big: {huge}\r\n\r\n"));
        Assert.Equal(431, reply.Status);
        Assert.Equal(0, Volatile.Read(ref _seen));
    }

    [Theory]
    [InlineData("Content-Length: abc\r\n")]
    [InlineData("Content-Length: -5\r\n")]
    [InlineData("Transfer-Encoding: chunked\r\n")]
    [InlineData("Origin: https://evil.example\r\n")] // a second, different Origin
    public async Task SmugglingTricksAreRefused(string extra)
    {
        var reply = await SendRaw(_bridge.Port, Encoding.ASCII.GetBytes($"POST /ping HTTP/1.1\r\nOrigin: {ExtensionOrigin}\r\n{extra}\r\n"));
        Assert.InRange(reply.Status, 400, 411);
        Assert.Equal(0, Volatile.Read(ref _seen));
    }

    [Fact]
    public async Task BodyMayArriveInPieces()
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _bridge.Port);
        var stream = client.GetStream();
        byte[] body = Encoding.UTF8.GetBytes("""{"url":"https://example.com/slow.bin"}""");
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST /add HTTP/1.1\r\nOrigin: {ExtensionOrigin}\r\nContent-Length: {body.Length}\r\n"));
        await Task.Delay(100);
        await stream.WriteAsync(Encoding.ASCII.GetBytes("\r\n"));
        await stream.WriteAsync(body.AsMemory(0, 10));
        await Task.Delay(100);
        await stream.WriteAsync(body.AsMemory(10));
        string answer = await new StreamReader(stream).ReadToEndAsync();
        Assert.StartsWith("HTTP/1.1 200", answer);
        Assert.Equal("https://example.com/slow.bin", Assert.Single(_adds).Url);
    }

    [Fact]
    public async Task FailingHandlerGives500()
    {
        using var bridge = new BrowserBridge("1", _ => throw new InvalidOperationException("boom"), port: 0);
        Assert.True(bridge.Start());
        var reply = await SendRaw(bridge.Port, Encoding.ASCII.GetBytes(
            $"POST /add HTTP/1.1\r\nOrigin: {ExtensionOrigin}\r\nContent-Length: 28\r\n\r\n{{\"url\":\"http://example.com\"}}"));
        Assert.Equal(500, reply.Status);
    }

    [Fact]
    public async Task ManyConnectionsAtOnceAndIdleOnesDontBlock()
    {
        // A few clients that connect and say nothing must not hold up the others.
        var idle = Enumerable.Range(0, 5).Select(_ => new TcpClient()).ToList();
        foreach (var c in idle) await c.ConnectAsync(IPAddress.Loopback, _bridge.Port);
        try
        {
            var replies = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Send("POST", "/ping", ExtensionOrigin)));
            Assert.All(replies, r => Assert.Equal(200, r.Status));
            Assert.Equal(40, Volatile.Read(ref _seen));
        }
        finally
        {
            foreach (var c in idle) c.Dispose();
        }
    }

    [Fact]
    public void PortInUseReturnsFalse()
    {
        using var second = new BrowserBridge("1", _ => Task.CompletedTask, _bridge.Port);
        Assert.False(second.Start());

        // Something else (not Haul) holding the port.
        var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        try
        {
            using var third = new BrowserBridge("1", _ => Task.CompletedTask, ((IPEndPoint)other.LocalEndpoint).Port);
            Assert.False(third.Start());
        }
        finally { other.Stop(); }
    }

    [Fact]
    public async Task ListensOnLoopbackOnly()
    {
        Assert.Equal(IPAddress.Loopback, _bridge.LocalEndpoint!.Address);
        var outside = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        if (outside is null) return; // no network on this machine: nothing more to check
        using var client = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(async () =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(outside, _bridge.Port, cts.Token);
        });
    }

    [Fact]
    public async Task DisposeStopsListening()
    {
        var bridge = new BrowserBridge("1", _ => Task.CompletedTask, port: 0);
        Assert.True(bridge.Start());
        int port = bridge.Port;
        bridge.Dispose();
        using var client = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => client.ConnectAsync(IPAddress.Loopback, port));
    }
}

public class ExtensionSetupTests
{
    static BrowserLookup Fake(Dictionary<string, string> appPaths, HashSet<string> files, Dictionary<string, string>? env = null)
    {
        env ??= new()
        {
            ["ProgramFiles"] = @"C:\Program Files",
            ["ProgramW6432"] = @"C:\Program Files",
            ["ProgramFiles(x86)"] = @"C:\Program Files (x86)",
            ["LOCALAPPDATA"] = @"C:\Users\Ana\AppData\Local",
        };
        return new BrowserLookup(appPaths.GetValueOrDefault, p => files.Contains(p, StringComparer.OrdinalIgnoreCase), env.GetValueOrDefault);
    }

    [Fact]
    public void FindsBrowsersFromAppPathsAndUsualPlaces()
    {
        var lookup = Fake(
            new()
            {
                ["chrome.exe"] = "\"C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe\"", // quoted, as some installers write it
                ["brave.exe"] = @"C:\Old\brave.exe",                                                 // uninstalled: falls back
            },
            [
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Users\Ana\AppData\Local\BraveSoftware\Brave-Browser\Application\brave.exe",
                @"C:\Users\Ana\AppData\Local\Programs\Opera\opera.exe",
                @"C:\Users\Ana\AppData\Local\Vivaldi\Application\vivaldi.exe",
            ]);
        var found = ExtensionSetup.FindBrowsers(lookup);
        Assert.Equal(
        [
            new ChromiumBrowser("Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "chrome://extensions"),
            new ChromiumBrowser("Edge", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", "edge://extensions"),
            new ChromiumBrowser("Brave", @"C:\Users\Ana\AppData\Local\BraveSoftware\Brave-Browser\Application\brave.exe", "brave://extensions"),
            new ChromiumBrowser("Opera", @"C:\Users\Ana\AppData\Local\Programs\Opera\opera.exe", "opera://extensions"),
            new ChromiumBrowser("Vivaldi", @"C:\Users\Ana\AppData\Local\Vivaldi\Application\vivaldi.exe", "vivaldi://extensions"),
        ], found);
    }

    [Fact]
    public void OnlyEdgeOnAFreshWindows()
    {
        var found = ExtensionSetup.FindBrowsers(Fake(
            new() { ["msedge.exe"] = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe" },
            [@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"]));
        var edge = Assert.Single(found);
        Assert.Equal("Edge", edge.Name);
        Assert.Equal("edge://extensions", edge.ExtensionsPage);
    }

    [Fact]
    public void IgnoresAppPathsForAnotherProgramAndMissingVariables()
    {
        // App Paths for chrome.exe pointing at some other exe is not Chrome; no ProgramW6432 on 32-bit Windows.
        var found = ExtensionSetup.FindBrowsers(Fake(
            new() { ["chrome.exe"] = @"C:\Tools\launcher.exe" },
            [@"C:\Tools\launcher.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe"],
            new() { ["ProgramFiles"] = @"C:\Program Files\" }));
        Assert.Equal(@"C:\Program Files\Google\Chrome\Application\chrome.exe", Assert.Single(found).ExePath);
    }

    [Fact]
    public void NothingInstalledFindsNothing()
    {
        Assert.Empty(ExtensionSetup.FindBrowsers(Fake([], [])));
    }

    [Fact]
    public void RealLookupNeverThrows()
    {
        var found = ExtensionSetup.FindBrowsers();
        if (!OperatingSystem.IsWindows()) Assert.Empty(found);
    }

    [Fact]
    public void FolderIsUnderLocalAppData()
    {
        Assert.EndsWith(Path.Combine("Haul", "Browser Extension"), ExtensionSetup.Folder);
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "BrowserExtension"), ExtensionSetup.BundledFolder);
    }

    [Fact]
    public void SyncCopiesOnlyChangesAndNeverDeletes()
    {
        string root = Path.Combine(Path.GetTempPath(), "haul-ext-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(root, "BrowserExtension"), target = Path.Combine(root, "Browser Extension");
        try
        {
            Directory.CreateDirectory(Path.Combine(source, "icons"));
            File.WriteAllText(Path.Combine(source, "manifest.json"), """{"version":"0.1.0"}""");
            File.WriteAllText(Path.Combine(source, "background.js"), "// v1");
            File.WriteAllBytes(Path.Combine(source, "icons", "16.png"), [1, 2, 3]);

            Assert.Equal(3, ExtensionSetup.Sync(source, target));
            Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(target, "icons", "16.png")));

            File.WriteAllText(Path.Combine(target, "notes.txt"), "mine"); // something the user put there
            Assert.Equal(0, ExtensionSetup.Sync(source, target));        // nothing changed: nothing copied

            File.WriteAllText(Path.Combine(source, "background.js"), "// v2"); // same length, new content
            Assert.Equal(1, ExtensionSetup.Sync(source, target));
            Assert.Equal("// v2", File.ReadAllText(Path.Combine(target, "background.js")));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(target, "notes.txt")));
            Assert.Empty(Directory.GetFiles(target, "*.haul-new", SearchOption.AllDirectories));

            Assert.Equal(0, ExtensionSetup.Sync(Path.Combine(root, "missing"), target));
            Assert.True(File.Exists(Path.Combine(target, "manifest.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SyncOfTheRealExtensionMatchesTheRepo()
    {
        string repoExtension = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "BrowserExtension"));
        if (!Directory.Exists(repoExtension)) return;
        string target = Path.Combine(Path.GetTempPath(), "haul-ext-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.True(ExtensionSetup.Sync(repoExtension, target) >= 5);
            Assert.Equal(File.ReadAllBytes(Path.Combine(repoExtension, "background.js")), File.ReadAllBytes(Path.Combine(target, "background.js")));
        }
        finally
        {
            Directory.Delete(target, recursive: true);
        }
    }
}
