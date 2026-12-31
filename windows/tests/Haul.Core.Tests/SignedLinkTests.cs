using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Haul.Core;
using Xunit;

namespace Haul.Core.Tests;

/// <summary>Signed stream links: never written to disk, renewed when refused, and never a video with missing parts.</summary>
public sealed class SignedLinkTests : IDisposable
{
    const string Secret = "sig=SECRET123";
    readonly string _dir = Directory.CreateTempSubdirectory("haul-signed").FullName;
    readonly Site _site = new();

    public void Dispose()
    {
        _site.Dispose();
        Directory.Delete(_dir, true);
    }

    static string Media(string name) => Path.Combine(AppContext.BaseDirectory, "media", name);

    /// <summary>
    /// /page.m3u8 is the page: lookup N (yt-dlp GETs it twice in each) gives links to /N/media.m3u8. /big/… is a direct
    /// file of 3 MB, sent slowly enough to pause it.
    /// </summary>
    sealed class Site : IDisposable
    {
        readonly HttpListener _listener = new();
        public readonly int Port;
        public int PageRequests;
        public int Lookups => (PageRequests + 1) / 2;
        public Func<string, int?> Refuse = _ => null;
        public string? ETag;
        public volatile bool Slow = true;
        public readonly byte[] Big = new byte[3_000_000];
        public readonly ConcurrentBag<string> Gets = [];
        /// <summary>Replaced, not emptied, by a test that counts afresh: requests of a paused download may still be writing.</summary>
        public volatile ConcurrentBag<(string Path, long From, long Count)> Sent = [];

        public Site()
        {
            new Random(7).NextBytes(Big);
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            _listener.Prefixes.Add($"http://localhost:{Port}/");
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

        /// <summary>The same files on "another server". Only where needed: the name lookup can take seconds.</summary>
        public void AlsoAs(string host) { if (host != "localhost") _listener.Prefixes.Add($"http://{host}:{Port}/"); }

        public string Url(string path, string host = "localhost") => $"http://{host}:{Port}/{path}";

        void Answer(HttpListenerContext c)
        {
            try
            {
                var sent = Sent;
                bool slow = Slow;
                string path = c.Request.Url!.AbsolutePath;
                bool get = c.Request.HttpMethod == "GET";
                if (Refuse(path) is { } code) { c.Response.StatusCode = code; c.Response.Close(); return; }
                byte[] data;
                if (path == "/page.m3u8")
                {
                    int n = ((get ? Interlocked.Increment(ref PageRequests) : PageRequests + 1) + 1) / 2;
                    data = Encoding.ASCII.GetBytes("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=300000,RESOLUTION=640x360,CODECS=\"avc1.4d401e,mp4a.40.2\"\n" + $"{n}/media.m3u8?{Secret}\n");
                }
                else if (path == "/watch.html")
                    data = Encoding.ASCII.GetBytes("<!DOCTYPE html><html><head><title>Clip</title></head><body><video controls><source src=\"test.mpd\" type=\"application/dash+xml\"></video></body></html>");
                else if (path == "/typed") { c.Response.Redirect(Url("watch.html")); c.Response.Close(); return; }
                else if (path.StartsWith("/big/")) data = Big;
                else data = File.ReadAllBytes(Media(Path.GetFileName(path)));
                long from = 0, to = data.Length - 1;
                if (c.Request.Headers["Range"] is { } r)
                {
                    var p = r["bytes=".Length..].Split('-');
                    from = long.Parse(p[0]);
                    if (p[1].Length > 0) to = Math.Min(to, long.Parse(p[1]));
                    c.Response.StatusCode = 206;
                    c.Response.Headers["Content-Range"] = $"bytes {from}-{to}/{data.Length}";
                }
                if (ETag is not null) c.Response.Headers["ETag"] = ETag;
                c.Response.ContentType = Path.GetExtension(path) switch { ".m3u8" => "application/vnd.apple.mpegurl", ".html" => "text/html", ".mpd" => "application/dash+xml", _ => "video/mp4" };
                if (get) Gets.Add(path);
                c.Response.ContentLength64 = to - from + 1;
                if (get)
                    for (long at = from; at <= to;)
                    {
                        int count = (int)Math.Min(50_000, to - at + 1);
                        c.Response.OutputStream.Write(data, (int)at, count);
                        sent.Add((path, at, count));
                        at += count;
                        if (data == Big && slow) Thread.Sleep(50);
                    }
                c.Response.Close();
            }
            catch (Exception) { }
        }

        public void Dispose() => _listener.Close();
    }

    // Parts that can't be had, with the real yt-dlp and ffmpeg

    static bool HaveTools => Tools.Find("yt-dlp") is not null && Tools.Find("ffmpeg") is not null;

    async Task<string> DownloadStream(string folder)
    {
        var info = await MediaDownload.FetchInfoAsync(new Uri(_site.Url("page.m3u8")));
        var option = QualityPicker.Options(info).First(o => o.Id == "360p");
        return await new MediaDownload(info, option, Path.Combine(_dir, folder), 2).RunAsync();
    }

    [Theory]
    [InlineData("/1/seg0.ts")]
    [InlineData("/1/seg1.ts")]
    [InlineData("/1/media.m3u8")]
    public async Task RefusedPartIsFetchedAgainFromThePage(string refused)
    {
        if (!HaveTools) return;
        long whole = new FileInfo(await DownloadStream("reference")).Length;
        Assert.Equal(1, _site.Lookups);
        _site.PageRequests = 0;
        _site.Refuse = p => p == refused ? 403 : null;
        string saved = await DownloadStream("out");
        Assert.Equal(whole, new FileInfo(saved).Length);
        Assert.Equal(2, _site.Lookups);
        Assert.Equal([saved], Directory.GetFileSystemEntries(Path.Combine(_dir, "out")));
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    public async Task PartThatStaysRefusedIsAClearFailure(int code)
    {
        if (!HaveTools) return;
        _site.Refuse = p => p.EndsWith("seg1.ts") ? code : null;
        var e = await Assert.ThrowsAsync<HaulException>(() => DownloadStream("out"));
        Assert.Equal(HaulErrorKind.Tool, e.Kind);
        Assert.DoesNotContain("SECRET", e.Message);
        Assert.Equal(2, _site.Lookups);   // once more, not again and again
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "out"), "*.mp4"));
    }

    /// <summary>The Add window's way: look up what was typed, then the store runs the item saved under the page's own address.</summary>
    [Theory]
    [InlineData("watch.html")]
    [InlineData("typed")]   // redirects to watch.html
    public async Task DashPageChosenInTheAddWindowIsLookedUpOnce(string typed)
    {
        if (!HaveTools) return;
        // The app's own shared one, not a new one: it once forgot everything at once (its lifetime was still 0 when it was made).
        var info = await MediaLookups.Shared.GetAsync(new Uri(_site.Url(typed)));
        var option = QualityPicker.Options(info).First(o => o.Id == "360p");
        Assert.True(option.Video!.IsDirectHttp);
        using var store = new App.DownloadStore(new App.SettingsStore(Path.Combine(_dir, "settings.json")), new App.EngineRunner(), Path.Combine(_dir, "downloads.json"));
        var item = store.Add(new App.AddRequest
        {
            Url = new Uri(info.WebpageUrl!).AbsoluteUri, Kind = App.DownloadKind.Video, Title = info.DisplayTitle, QualityId = option.Id,
            VideoId = info.Id, Folder = Path.Combine(_dir, "out"), Start = true,
        });
        store.Start();
        for (int i = 0; i < 300 && !Directory.EnumerateFiles(_dir, "*.mp4", SearchOption.AllDirectories).Any(f => !f.Contains(".haul-media")); i++) await Task.Delay(100);
        string seen = $"{store.Get(item.Id)?.State} {store.Get(item.Id)?.Error}; {string.Join(" ", _site.Gets.Reverse())}";
        Assert.True(_site.Gets.Count(p => p == "/test.mpd") == 1 && Directory.Exists(Path.Combine(_dir, "out")), seen);
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "out"), "*.mp4"));
    }

    [Fact]
    public void TheAnswerGivenBackHasNoPageAddress()
    {
        string answer = MediaDownload.WithoutPage("""{"id":"x","webpage_url":"https://a/b","n":1.50,"formats":[{"url":"https://c/é?a=1&b=2"}]}""")!;
        using var doc = JsonDocument.Parse(answer);
        Assert.False(doc.RootElement.TryGetProperty("webpage_url", out _));
        Assert.Equal("https://c/é?a=1&b=2", doc.RootElement.GetProperty("formats")[0].GetProperty("url").GetString());
        Assert.Null(MediaDownload.WithoutPage("[]"));
        Assert.Null(MediaDownload.WithoutPage("{"));
    }

    // The flow, with a stand-in yt-dlp that notes how it was called

    async Task<(Exception? Error, string[] Calls, string? Saved)> WithFakeYtdlp(string script, Action<MediaDownload>? started = null)
    {
        string tools = Directory.CreateDirectory(Path.Combine(_dir, "tools")).FullName, log = Path.Combine(_dir, "calls");
        string exe = Path.Combine(tools, "yt-dlp");
        File.WriteAllText(exe, $"""
            #!/bin/sh
            case "$*" in *--load-info-json*) kind=answer; cat > '{_dir}/stdin';; *) kind=page;; esac
            echo "$kind $*" >> '{log}'
            while [ $# -gt 0 ]; do [ "$1" = -P ] && work="$2"; shift; done
            {script}
            """);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string? before = Environment.GetEnvironmentVariable("HAUL_TOOLS_DIR");
        Environment.SetEnvironmentVariable("HAUL_TOOLS_DIR", tools);
        try
        {
            var info = MediaInfo.Parse("""{"id":"v","webpage_url":"https://site.example/v"}""");
            info.Raw = """{"id":"v","webpage_url":"https://site.example/v"}""";
            var hls = new MediaFormat { FormatId = "1", Ext = "mp4", Protocol = "m3u8_native", Url = "https://cdn.example/x" };
            var option = new QualityOption { Id = "360p", Kind = QualityKind.Video, Label = "", Detail = "", Video = hls, FileExtension = "mp4" };
            var media = new MediaDownload(info, option, Path.Combine(_dir, "out"), 2);
            var run = media.RunAsync();
            started?.Invoke(media);
            Exception? error = null;
            string? saved = null;
            try { saved = await run; } catch (Exception e) { error = e; }
            return (error, File.Exists(log) ? File.ReadAllLines(log) : [], saved);
        }
        finally { Environment.SetEnvironmentVariable("HAUL_TOOLS_DIR", before); }
    }

    [Fact]
    public async Task SecondTryStartsWithoutTheFirstOnesPartialFiles()
    {
        if (OperatingSystem.IsWindows()) return;   // a script can't be an .exe
        var (error, calls, saved) = await WithFakeYtdlp("""
            if [ $kind = answer ]; then echo first > "$work/output.mp4.part"; echo x > "$work/output.mp4.part-Frag2"; exit 1; fi
            if [ -n "$(ls "$work")" ]; then echo "ERROR: not empty" >&2; exit 1; fi
            echo second > "$work/output.mp4"
            """);
        Assert.Null(error);
        Assert.Equal(["answer", "page"], calls.Select(c => c.Split(' ')[0]));
        Assert.All(calls, c => Assert.Contains("--abort-on-error --abort-on-unavailable-fragments", c));
        Assert.Equal("second\n", File.ReadAllText(saved!));
        Assert.DoesNotContain("webpage_url", File.ReadAllText(Path.Combine(_dir, "stdin")));
    }

    [Fact]
    public async Task BothFailingKeepsTheFirstPartialFileForResume()
    {
        if (OperatingSystem.IsWindows()) return;
        var (error, calls, _) = await WithFakeYtdlp("""echo part > "$work/output.mp4.part"; echo "ERROR: no network" >&2; exit 1""");
        Assert.Equal("no network", Assert.IsType<HaulException>(error).Message);
        Assert.Equal(2, calls.Length);
        Assert.True(File.Exists(Path.Combine(_dir, "out", ".haul-media", "v-360p", "output.mp4.part")));
    }

    [Fact]
    public async Task PauseDoesNotStartASecondTry()
    {
        if (OperatingSystem.IsWindows()) return;
        var (error, calls, _) = await WithFakeYtdlp("sleep 30", m => _ = Task.Run(async () =>
        {
            while (!File.Exists(Path.Combine(_dir, "calls"))) await Task.Delay(20);
            m.Pause();
        }));
        Assert.Equal(HaulErrorKind.Paused, Assert.IsType<HaulException>(error).Kind);
        Assert.Single(calls);
    }

    [Fact]
    public async Task BlockedHelperDoesNotStartASecondTry()
    {
        if (OperatingSystem.IsWindows()) return;
        var (error, calls, _) = await WithFakeYtdlp("""echo "[PYI-1:ERROR] Failed to load Python shared library '/x/_internal/python313.dll': LoadLibrary: An Application Control policy has blocked this file." >&2; exit 1""");
        Assert.NotNull(HelperProblem.In(error));
        Assert.Single(calls);
    }

    [Fact]
    public async Task HalfJoinedFileIsNotTakenAsFinished()
    {
        if (OperatingSystem.IsWindows()) return;
        string work = Directory.CreateDirectory(Path.Combine(_dir, "out", ".haul-media", "v-360p")).FullName;
        File.WriteAllText(Path.Combine(work, "output.mp4"), "half");
        var (error, _, _) = await WithFakeYtdlp("exit 0");
        Assert.Contains("no file was produced", error!.Message);
    }

    [Theory]
    [InlineData("ERROR: [generic] x: Unable to download https://u:pw@r1.cdn.example:8443/videoplayback?expire=1&sig=SECRET (caused by 403)", "Unable to download https://r1.cdn.example:8443/… (caused by 403)")]
    [InlineData("ERROR: failed for 'https://cdn.example/expire/9/sig/SECRET/x.m3u8'", "failed for 'https://cdn.example/…'")]
    [InlineData("ERROR: see https://example.com", "see https://example.com")]
    public void ErrorsKeepOnlyTheServerOfALink(string stderr, string shown) => Assert.Equal(shown, MediaDownload.CleanError(stderr));

    // The state file

    string Target => Path.Combine(_dir, "stream0.mp4");
    string StateFile => Target + ".haul-state";

    SegmentedDownload Engine(string url, string key = "vid-18") =>
        new(new Uri(url), Target, new SegmentedDownload.Options { Connections = 2, Adaptive = false, ResumeKey = key, SignedLink = true });

    async Task<long> DownloadHalf(string url)
    {
        var first = Engine(url);
        var run = first.RunAsync();
        for (int i = 0; i < 200 && _site.Sent.Sum(s => s.Count) < 1_200_000; i++) await Task.Delay(20);
        first.Pause();
        await Assert.ThrowsAsync<HaulException>(() => run);
        AssertNoLink();
        return Read().Segments.Sum(s => s.Received);
    }

    PersistedState Read() => JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(StateFile))!;

    void AssertNoLink()
    {
        string text = File.ReadAllText(StateFile);
        Assert.DoesNotContain("SECRET", text);
        Assert.DoesNotContain("?", text);
        Assert.DoesNotContain("/big", text);
    }

    async Task Finish(string url, long expectedToFetch, string key = "vid-18")
    {
        _site.Sent = [];
        _site.Slow = false;
        await Engine(url, key).RunAsync();
        Assert.Equal(_site.Big, File.ReadAllBytes(Target));
        // The probe asks for at most a byte or so.
        // Each byte once: a free connection takes over half of what another still has to get, and the server had already
        // put some of that on its way.
        long sent = 0, end = 0;
        foreach (var (_, from, count) in _site.Sent.OrderBy(s => s.From))
        {
            sent += Math.Max(0, from + count - Math.Max(from, end));
            end = Math.Max(end, from + count);
        }
        Assert.InRange(sent, expectedToFetch, expectedToFetch + 60_000);
        Assert.False(File.Exists(StateFile));
    }

    [Theory]
    [InlineData("localhost", null, null)]
    [InlineData("127.0.0.1", null, null)]
    [InlineData("127.0.0.1", "\"server-a\"", "\"server-b\"")]   // another server's ETag for the same file
    public async Task NewLinkContinues(string newHost, string? oldTag, string? newTag)
    {
        _site.AlsoAs(newHost);
        _site.ETag = oldTag;
        long got = await DownloadHalf(_site.Url($"big/a?{Secret}"));
        Assert.True(got > 500_000);
        _site.ETag = newTag;
        await Finish(_site.Url("big/b?sig=OTHER", newHost), _site.Big.Length - got);
    }

    [Fact]
    public async Task OtherFormatOrChangedFileStartsOver()
    {
        _site.ETag = "\"one\"";
        await DownloadHalf(_site.Url($"big/a?{Secret}"));
        string part = Target + ".haul", keepPart = part + ".copy", keepState = StateFile + ".copy";
        File.Copy(part, keepPart);
        File.Copy(StateFile, keepState);
        await Finish(_site.Url("big/b"), _site.Big.Length, key: "vid-22");
        File.Delete(Target);
        File.Copy(keepPart, part);
        File.Copy(keepState, StateFile);
        _site.ETag = "\"two\"";   // same server, other contents
        await Finish(_site.Url("big/b"), _site.Big.Length);
    }

    /// <summary>What 0.1.1 wrote: the same fields, with the whole link.</summary>
    [Fact]
    public async Task StateFileOf011ContinuesAndLosesItsLinkEvenIfTheServerRefuses()
    {
        long got = await DownloadHalf(_site.Url("big/a"));
        var old = Read();
        old.Url = _site.Url($"big/a?expire=1&{Secret}");
        File.WriteAllText(StateFile, JsonSerializer.Serialize(old));
        File.WriteAllText(StateFile + ".tmp", old.Url);
        _site.Refuse = p => p.StartsWith("/big/") ? 403 : null;
        Assert.Equal(403, (await Assert.ThrowsAsync<HaulException>(() => Engine(_site.Url("big/a?old")).RunAsync())).StatusCode);
        AssertNoLink();
        Assert.False(File.Exists(StateFile + ".tmp"));
        _site.Refuse = _ => null;
        await Finish(_site.Url("big/b?new"), _site.Big.Length - got);
    }

    [Theory]
    [InlineData("{\"url\":\"http://x/?sig=SECRET\",\"segm")]
    [InlineData("null")]
    [InlineData("{\"version\":1,\"url\":null,\"size\":3000000,\"segments\":null}")]
    [InlineData("{\"version\":1,\"url\":\"http://x/?sig=SECRET\",\"key\":\"vid-18\",\"size\":3000000,\"segments\":[]}")]
    public async Task DamagedStateFileStartsOver(string text)
    {
        File.WriteAllText(StateFile, text);
        File.WriteAllBytes(Target + ".haul", new byte[10]);
        await Finish(_site.Url("big/b"), _site.Big.Length);
    }

    [Fact]
    public async Task LinkRefusedInTheMiddleContinuesWithTheNewOne()
    {
        if (Tools.Find("ffmpeg") is null) return;
        // A real video, padded so that it takes a while; the first link stops working half way.
        MediaInfo Info(int n) => new()
        {
            Id = "vid", Title = "T", WebpageUrl = _site.Url("page"),
            Formats = [new MediaFormat { FormatId = "18", Ext = "mp4", VCodec = "avc1", ACodec = "mp4a", Height = 360, Url = _site.Url($"big/{n}?{Secret}") }],
        };
        Array.Clear(_site.Big);
        byte[] video = File.ReadAllBytes(Media("v360.mp4"));
        video.CopyTo(_site.Big, 0);
        // The rest is one "free" box, which players and ffmpeg skip.
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(_site.Big.AsSpan(video.Length), _site.Big.Length - video.Length);
        "free"u8.CopyTo(_site.Big.AsSpan(video.Length + 4));

        _site.Refuse = p => p == "/big/1" && _site.Sent.Sum(s => s.Count) > 1_000_000 ? 403 : null;
        int refreshed = 0;
        long before = 0;
        var info = Info(1);
        // Pieces of 200 KB, as YouTube asks for: the next piece meets the refusal.
        info.Formats![0].DownloaderOptions = new() { HttpChunkSize = 200_000 };
        var media = new MediaDownload(info, QualityPicker.Options(info).First(o => o.Id == "360p"), Path.Combine(_dir, "out"), 2)
        {
            Refresh = (_, _) =>
            {
                refreshed++;
                string state = Directory.GetFiles(_dir, "*.haul-state", SearchOption.AllDirectories).Single();
                Assert.DoesNotContain("SECRET", File.ReadAllText(state));
                before = JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(state))!.Segments.Sum(s => s.Received);
                return Task.FromResult(Info(2));
            },
        };
        string saved = await media.RunAsync();
        Assert.True(new FileInfo(saved).Length > 10_000);
        Assert.Equal(1, refreshed);
        Assert.InRange(before, 900_000, _site.Big.Length - 1);
        long second = _site.Sent.Where(s => s.Path == "/big/2").Sum(s => s.Count);
        Assert.InRange(second, _site.Big.Length - before, _site.Big.Length - before + 60_000);
    }
}
