using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Haul.Core;
using Haul.Core.App;
using Xunit;

namespace Haul.Core.Tests;

/// <summary>One lookup per video: shared, remembered for a short time in memory, repeated once when links are refused.</summary>
public class LookupTests
{
    static readonly Uri Page = new("https://youtu.be/abc");

    static MediaInfo Info(string id = "abc", string? page = null, string? link = null) => new()
    {
        Id = id, Title = "T", WebpageUrl = page ?? Page.AbsoluteUri,
        Formats = [new MediaFormat { FormatId = "18", Ext = "mp4", VCodec = "avc1", ACodec = "mp4a", Height = 360, Url = link ?? "https://cdn.example/v" }],
    };

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static MediaLookups Lookups(Func<Uri, MediaInfo> answer, List<Uri> asked, TimeProvider? clock = null, Func<Uri, string?, string>? key = null) =>
        new((url, _, _) => { lock (asked) asked.Add(url); return Task.FromResult(answer(url)); }, key ?? ((u, c) => u.AbsoluteUri + c), clock);

    [Fact]
    public async Task RememberedUntilItExpires()
    {
        var clock = new Clock();
        List<Uri> asked = [];
        var l = Lookups(_ => Info(), asked, clock);
        var first = await l.GetAsync(Page);
        clock.Now += TimeSpan.FromMinutes(9);
        Assert.Same(first, await l.GetAsync(Page));
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.NotSame(first, await l.GetAsync(Page));
        Assert.Equal(2, asked.Count);
    }

    [Theory]
    [InlineData("https://r1.example/videoplayback?expire={0}&sig=x")]
    [InlineData("https://m.example/api/manifest/expire/{0}/x.m3u8")]
    public async Task NotKeptLongerThanItsLinks(string link)
    {
        var clock = new Clock();
        List<Uri> asked = [];
        var l = Lookups(_ => Info(link: string.Format(link, (clock.Now + TimeSpan.FromMinutes(5)).ToUnixTimeSeconds())), asked, clock);
        await l.GetAsync(Page);
        clock.Now += TimeSpan.FromMinutes(3);
        await l.GetAsync(Page);
        Assert.Single(asked);
        clock.Now += TimeSpan.FromMinutes(1.5);
        await l.GetAsync(Page);
        Assert.Equal(2, asked.Count);
    }

    [Fact]
    public async Task FoundUnderThePagesOwnAddressToo()
    {
        List<Uri> asked = [];
        var l = Lookups(_ => Info(page: "https://www.youtube.com/watch?v=abc"), asked);
        var info = await l.GetAsync(Page);
        Assert.Same(info, await l.GetAsync(new Uri("https://www.youtube.com/watch?v=abc")));
        Assert.Single(asked);
    }

    [Fact]
    public async Task OtherCookiesOrSettingsAreAnotherLookup()
    {
        List<Uri> asked = [];
        string proxy = "a";
        var l = Lookups(_ => Info(), asked, key: (u, c) => $"{proxy}|{c}|{u}");
        await l.GetAsync(Page);
        await l.GetAsync(Page, "firefox");
        proxy = "b";
        await l.GetAsync(Page);
        Assert.Equal(3, asked.Count);
    }

    [Fact]
    public void TheRealKeyHoldsProxyAndUserAgent()
    {
        var before = Http.CurrentNetwork;
        try
        {
            Http.Configure(new NetworkSettings { UserAgent = "Test/1", Mode = ProxyMode.None });
            var args = MediaDownload.LookupArguments(Page, "firefox");
            Assert.Contains("Test/1", args);
            Assert.Contains("--proxy", args);
            Assert.Contains("firefox", args);
            Assert.Equal(Page.AbsoluteUri, args[^1]);
        }
        finally { Http.Configure(before); }
    }

    [Fact]
    public async Task TwoRequestsShareOneAndOnlyTheLastCancelStopsIt()
    {
        int started = 0;
        var stopped = new TaskCompletionSource();
        var l = new MediaLookups(async (_, _, token) =>
        {
            Interlocked.Increment(ref started);
            using var r = token.Register(() => stopped.TrySetResult());
            await Task.Delay(Timeout.Infinite, token);
            return Info();
        }, (u, _) => u.AbsoluteUri);
        using var a = new CancellationTokenSource();
        using var b = new CancellationTokenSource();
        var one = l.GetAsync(Page, cancellationToken: a.Token);
        var two = l.GetAsync(Page, cancellationToken: b.Token);
        await Task.Delay(200);
        a.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => one);
        Assert.False(stopped.Task.IsCompleted);
        Assert.False(two.IsCompleted);
        b.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => two);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, started);
    }

    [Fact]
    public async Task FailuresAreNotRemembered()
    {
        int n = 0;
        var l = new MediaLookups((_, _, _) => ++n == 1 ? throw HaulException.Tool("no") : Task.FromResult(Info()), (u, _) => u.AbsoluteUri);
        await Assert.ThrowsAsync<HaulException>(() => l.GetAsync(Page));
        Assert.Equal("abc", (await l.GetAsync(Page)).Id);
    }

    [Fact]
    public async Task RefreshReplacesOnlyTheRefusedResult()
    {
        List<Uri> asked = [];
        var l = Lookups(_ => Info(), asked);
        var old = await l.GetAsync(Page);
        var fresh = await l.RefreshAsync(Page, old);
        Assert.NotSame(old, fresh);
        Assert.Same(fresh, await l.RefreshAsync(Page, old));   // a second download with the same old links
        Assert.Equal(2, asked.Count);
    }

    // The runner, with real downloads from a local server

    /// <summary>Serves one byte array; the paths in Refused answer 403.</summary>
    sealed class Server : IDisposable
    {
        readonly HttpListener _listener = new();
        public readonly ConcurrentDictionary<string, int> Refused = [];
        public readonly byte[] Data;
        public string Base { get; }
        public Server(byte[] data)
        {
            Data = data;
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Base = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/";
            probe.Stop();
            _listener.Prefixes.Add(Base);
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    try { var c = await _listener.GetContextAsync(); _ = Task.Run(() => Answer(c)); }
                    catch (Exception) { return; }
                }
            });
        }
        void Answer(HttpListenerContext c)
        {
            try
            {
                if (Refused.TryGetValue(c.Request.Url!.AbsolutePath, out int code)) { c.Response.StatusCode = code; c.Response.Close(); return; }
                long from = 0, to = Data.Length - 1;
                if (c.Request.Headers["Range"] is { } r)
                {
                    var p = r["bytes=".Length..].Split('-');
                    from = long.Parse(p[0]);
                    if (p[1].Length > 0) to = Math.Min(to, long.Parse(p[1]));
                    c.Response.StatusCode = 206;
                    c.Response.Headers["Content-Range"] = $"bytes {from}-{to}/{Data.Length}";
                }
                c.Response.ContentType = "video/mp4";
                c.Response.ContentLength64 = to - from + 1;
                if (c.Request.HttpMethod != "HEAD") c.Response.OutputStream.Write(Data, (int)from, (int)(to - from + 1));
                c.Response.Close();
            }
            catch (Exception) { }
        }
        public void Dispose() => _listener.Close();
    }

    static string? Ffmpeg => Tools.Find("ffmpeg");

    static async Task<string> Download(MediaLookups lookups, string folder)
    {
        var item = new DownloadItem { Url = Page.AbsoluteUri, Kind = DownloadKind.Video, Folder = folder, QualityId = "360p" };
        var job = new DownloadJob { Item = item, Connections = 2, Adaptive = false, Limiters = [], Gate = new ConnectionGate(8), RememberedConnections = _ => null, Report = _ => { } };
        return (await new EngineRunner(lookups).RunAsync(job, CancellationToken.None)).SavedPath;
    }

    static byte[] Video() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "v360.mp4"));

    [Theory]
    [InlineData(0, 1)]     // lookup + download = one lookup
    [InlineData(403, 2)]   // links refused: exactly one more
    [InlineData(410, 2)]
    public async Task OneLookupForLookupAndDownload(int refusal, int expected)
    {
        if (Ffmpeg is null) return;   // needs the real ffmpeg to finish a video
        string folder = Directory.CreateTempSubdirectory("haul-one-lookup").FullName;
        using var server = new Server(Video());
        try
        {
            int n = 0;
            var l = new MediaLookups((_, _, _) => Task.FromResult(Info(link: $"{server.Base}v{++n}")), (u, _) => u.AbsoluteUri);
            var shown = await l.GetAsync(Page);   // the Add dialog
            Assert.Contains(QualityPicker.Options(shown), o => o.Id == "360p");
            if (refusal != 0) server.Refused["/v1"] = refusal;
            string saved = await Download(l, folder);
            Assert.True(new FileInfo(saved).Length > 10_000);
            Assert.Equal(expected, n);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task CancellingStopsTheWholeProcessTree()
    {
        if (OperatingSystem.IsWindows()) return;   // there: lookup_speed.py closes the real window and looks for yt-dlp
        string dir = Directory.CreateTempSubdirectory("haul-tree").FullName;
        try
        {
            string pidFile = Path.Combine(dir, "pid");
            var l = new MediaLookups(async (_, _, token) =>
            {
                await new ChildProcess("/bin/sh", ["-c", $"sleep 300 & echo $! > '{pidFile}'; wait"]).RunAsync(cancellationToken: token);
                token.ThrowIfCancellationRequested();
                return Info();
            }, (u, _) => u.AbsoluteUri);
            using var closeWindow = new CancellationTokenSource();
            var lookup = l.GetAsync(Page, cancellationToken: closeWindow.Token);
            for (int i = 0; i < 100 && (!File.Exists(pidFile) || File.ReadAllText(pidFile).Length == 0); i++) await Task.Delay(50);
            int pid = int.Parse(File.ReadAllText(pidFile));
            closeWindow.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
            bool gone = false;
            for (int i = 0; i < 100 && !gone; i++)
            {
                try { gone = Process.GetProcessById(pid).HasExited; } catch (ArgumentException) { gone = true; }
                await Task.Delay(50);
            }
            Assert.True(gone);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task InputReachesTheProgram()
    {
        if (OperatingSystem.IsWindows()) return;
        string big = new('x', 3_000_000);
        var r = await new ChildProcess("/bin/cat", [], big).RunAsync();
        Assert.Equal(big, r.Stdout);
    }
}
