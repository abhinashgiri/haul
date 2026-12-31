using System.Diagnostics;
using Haul.Core.App;
using Haul.Core.Grabber;

namespace Haul.Core.Tests;

public class GrabberTests
{
    // MARK: HTML parsing

    [Fact]
    public void ParsesTolerantHtml()
    {
        string html = """
            <html><head><base href="https://cdn.test/base/"><title><a href="t.html"></title>
            <script>document.write('<a href="s.html">')</script><style>a{background:url(x.png)}</style>
            <link rel="stylesheet" href="site.css"><link rel="shortcut icon" href="fav.ico"><link rel="next" href="page2.html">
            </head><body>
            <!-- <a href="c.html"> -->
            <A HREF=unquoted.html>One</A>
            <a href = 'single.html' class=x>Two <b>bold</b></a>
            <a href="amp.php?a=1&amp;b=2&#38;c=3">Amp</a>
            <a name="noref">no href</a>
            <img src="i.jpg" alt="Pic" srcset="i-1x.jpg 1x, i,2x.jpg 2x , i-3.jpg">
            <img data-src="lazy.jpg">
            <picture><source srcset="p.webp 1x, p2.webp 2x" type="image/webp"></picture>
            <video src="v.mp4" poster="v.jpg"><track src="v.vtt"></video><audio src="a.mp3"></audio>
            <iframe src="frame.html"></iframe><embed src="e.swf"><object data="o.pdf"></object>
            <input type="image" src="btn.png"><input type="text" src="no.png">
            <meta http-equiv="Refresh" content="5; URL='later.html'">
            <area href="map.html" alt="Map">
            <a href="broken.html" <a href="after-broken.html">x</a>
            </body></html>
            """;
        var page = HtmlLinks.Parse(html);
        Assert.Equal("https://cdn.test/base/", page.BaseHref);
        var urls = page.Links.Select(l => l.Url).ToList();
        Assert.Equal([
            "site.css", "fav.ico", "page2.html", "unquoted.html", "single.html", "amp.php?a=1&b=2&c=3",
            "i.jpg", "i-1x.jpg", "i,2x.jpg", "i-3.jpg", "lazy.jpg", "p.webp", "p2.webp", "v.mp4", "v.jpg", "v.vtt", "a.mp3",
            "frame.html", "e.swf", "o.pdf", "btn.png", "later.html", "map.html", "broken.html", "after-broken.html",
        ], urls);
        Assert.Equal(LinkSource.Stylesheet, page.Links[0].Source);
        Assert.Equal(LinkSource.Embedded, page.Links[1].Source);
        Assert.Equal(LinkSource.Anchor, page.Links[2].Source);
        Assert.Equal("Two bold", page.Links.Single(l => l.Url == "single.html").Text);
        Assert.Equal("Pic", page.Links.Single(l => l.Url == "i.jpg").Text);
        Assert.Equal(LinkSource.Frame, page.Links.Single(l => l.Url == "later.html").Source);
        Assert.Equal(LinkSource.Frame, page.Links.Single(l => l.Url == "frame.html").Source);
    }

    [Fact]
    public void SrcSetWithCommasInsideUrls()
    {
        Assert.Equal(["a.jpg", "b.jpg"], HtmlLinks.SrcSet("a.jpg 1x,b.jpg 2x"));
        Assert.Equal(["img,v=1.jpg", "c.jpg"], HtmlLinks.SrcSet("img,v=1.jpg 640w, c.jpg 1280w"));
        Assert.Equal(["x.jpg", "y.jpg"], HtmlLinks.SrcSet("x.jpg, y.jpg"));
        Assert.Empty(HtmlLinks.SrcSet("  , "));
    }

    [Fact]
    public void ResolvesAndSkipsLinks()
    {
        var page = new Uri("https://site.test/dir/page.html?q=1");
        Assert.Equal("https://site.test/dir/a.zip", HtmlLinks.Resolve(page, null, "a.zip")!.AbsoluteUri);
        Assert.Equal("https://site.test/a.zip", HtmlLinks.Resolve(page, null, "../a.zip#part")!.AbsoluteUri);
        Assert.Equal("https://cdn.test/x/a.zip", HtmlLinks.Resolve(page, "https://cdn.test/x/", "a.zip")!.AbsoluteUri);
        Assert.Equal("https://site.test/base/a.zip", HtmlLinks.Resolve(page, "/base/", "a.zip")!.AbsoluteUri);
        Assert.Equal("https://other.test/b", HtmlLinks.Resolve(page, null, "//other.test/b")!.AbsoluteUri);
        Assert.Equal("https://site.test/dir/a%20b.zip", HtmlLinks.Resolve(page, null, " a b.zip\n")!.AbsoluteUri);
        foreach (var skip in new[] { "mailto:a@b.c", "javascript:void(0)", "JavaScript:x()", "data:image/png;base64,xx", "tel:123", "#top", "", "file:///c:/x", "about:blank" })
            Assert.Null(HtmlLinks.Resolve(page, null, skip));
        Assert.Equal("ftp://x.test/f.zip", HtmlLinks.Resolve(page, null, "ftp://x.test/f.zip")!.AbsoluteUri);
        // A colon later in the link is not a scheme.
        Assert.Equal("https://site.test/dir/a:b.html", HtmlLinks.Resolve(page, null, "./a:b.html")!.AbsoluteUri);
    }

    [Fact]
    public void DecodesCharsets()
    {
        byte[] latin = [(byte)'<', (byte)'p', (byte)'>', 0xE9];
        Assert.EndsWith("é", SiteGrabber.Decode(latin, "iso-8859-1"));
        Assert.EndsWith("é", SiteGrabber.Decode(latin, "windows-1252"));
        Assert.EndsWith("é", SiteGrabber.Decode("<p>é"u8.ToArray(), null));
        Assert.Contains("é", SiteGrabber.Decode([.. "<meta charset=\"latin1\"><p>"u8.ToArray(), 0xE9], null));
    }

    // MARK: robots.txt

    [Fact]
    public void RobotsRules()
    {
        var r = Robots.Parse("""
            User-agent: googlebot
            Disallow: /

            User-agent: *
            User-agent: otherbot
            Disallow: /private/
            Allow: /private/open
            Disallow: /*.pdf$
            Disallow: /tmp
            Crawl-delay: 2
            Sitemap: https://x.test/sitemap.xml
            """);
        Assert.True(r.IsAllowed(new Uri("https://x.test/")));
        Assert.False(r.IsAllowed(new Uri("https://x.test/private/a.html")));
        Assert.True(r.IsAllowed(new Uri("https://x.test/private/open.html")));
        Assert.False(r.IsAllowed(new Uri("https://x.test/docs/a.pdf")));
        Assert.True(r.IsAllowed(new Uri("https://x.test/docs/a.pdf?x=1")));
        Assert.False(r.IsAllowed(new Uri("https://x.test/tmp-files/x")));
        Assert.Equal(2, r.CrawlDelay);

        var mine = Robots.Parse("User-agent: *\nDisallow: /\n\nUser-agent: Haul\nDisallow: /no-haul\n", "Haul/0.1.0");
        Assert.True(mine.IsAllowed(new Uri("https://x.test/page")));      // our own group replaces "*"
        Assert.False(mine.IsAllowed(new Uri("https://x.test/no-haul/x")));

        Assert.True(Robots.Parse("User-agent: *\nDisallow:\n").IsAllowed(new Uri("https://x.test/a")));
        Assert.True(Robots.Parse("garbage\n<html>").IsAllowed(new Uri("https://x.test/a")));
        Assert.True(Robots.AllowAll.IsAllowed(new Uri("https://x.test/a")));
        Assert.False(Robots.Parse("User-agent: *\nDisallow: /a%20b\n").IsAllowed(new Uri("https://x.test/a b/c")));
    }

    [Fact]
    public void UrlPatternsAndExtensions()
    {
        Assert.True(UrlPatterns.Matches("*.jpg", "https://x.test/a/B.JPG"));
        Assert.False(UrlPatterns.Matches("*.jpg", "https://x.test/a.jpg?x=1"));
        Assert.True(UrlPatterns.Matches("thumb", "https://x.test/thumbs/a.jpg"));
        Assert.True(UrlPatterns.Matches("https://x.test/img?/*", "https://x.test/img1/a.png"));
        Assert.False(UrlPatterns.Matches("", "https://x.test/"));
        Assert.Equal(["*.jpg", "thumb"], UrlPatterns.ParseList("*.jpg\r\n thumb ;"));
        Assert.True(FileTypes.ParseList(".JPG, *.png;gif").SetEquals(["jpg", "png", "gif"]));
        Assert.Equal("zip", FileTypes.Extension(new Uri("https://x.test/a.b/file.ZIP?x=1")));
        Assert.Equal("", FileTypes.Extension(new Uri("https://x.test/a.b/")));
    }

    // MARK: Crawling the test site

    static readonly string[] Depth0Files =
    [
        "/images/favicon.ico", "/files/a.zip", "/files/b.pdf?x=1&y=2", "/images/photo.jpg", "/images/small.png", "/images/large.png",
        "/images/lazy.webp", "/images/poster.jpg", "/media/clip.mp4", "/media/song.mp3",
    ];

    static readonly string[] Depth1Files =
    [
        .. Depth0Files, "/files/manual.pdf", "/docs/notes.txt", "/files/open.zip", "/download.php?f=report.zip", "/gallery/g1.jpg",
    ];

    static GrabberResult Grab(Uri start, Func<GrabberOptions, GrabberOptions>? change = null, CancellationToken token = default,
        List<GrabberProgress>? progress = null)
    {
        var o = new GrabberOptions { StartUrl = start, Depth = 0, PerHostDelay = TimeSpan.Zero, RequestTimeout = TimeSpan.FromSeconds(10) };
        if (change is not null) o = change(o);
        IProgress<GrabberProgress>? p = progress is null ? null : new SyncProgress(progress);
        return new SiteGrabber(o).RunAsync(p, token).GetAwaiter().GetResult();
    }

    sealed class SyncProgress(List<GrabberProgress> list) : IProgress<GrabberProgress>
    {
        public void Report(GrabberProgress value) { lock (list) list.Add(value); }
    }

    static string[] Paths(GrabberResult r) => r.Files.Select(f => f.Url.PathAndQuery).ToArray();

    [Fact]
    public void DepthZeroReadsOnlyTheStartPage()
    {
        using var site = new SiteServer();
        var r = Grab(site.Url());
        Assert.Equal(Depth0Files, Paths(r));
        Assert.Equal(1, r.PagesRead);
        Assert.False(r.Cancelled);
        var b = r.Files.Single(f => f.Url.AbsolutePath == "/files/b.pdf");
        Assert.Equal("b.pdf", b.FileName);
        Assert.Equal("Manual & guide", b.LinkText);
        Assert.Equal(site.Url().AbsoluteUri, b.FoundOn.AbsoluteUri);
        // No page was requested but the start page (robots.txt is only read for further pages).
        Assert.Equal(["GET 127.0.0.1:" + site.Port + " /"], site.Log());
    }

    [Fact]
    public void DepthOneFollowsLinksRespectsRobotsAndFindsDynamicFiles()
    {
        using var site = new SiteServer();
        var progress = new List<GrabberProgress>();
        var r = Grab(site.Url("index.html"), o => o with { Depth = 1 }, progress: progress);
        Assert.Equal(Depth1Files, Paths(r));
        Assert.Equal(7, r.PagesRead);   // index, about, docs, open, download.php, missing, gallery
        Assert.Equal(1, r.BlockedByRobots);
        Assert.Contains(r.Notes, n => n.Contains("missing.html") && n.Contains("404"));
        Assert.Contains(r.Notes, n => n.Contains("robots.txt"));

        var log = site.Log();
        Assert.DoesNotContain(log, l => l.Contains("/private/secret.html"));
        Assert.Contains(log, l => l.Contains("/private/open.html"));
        Assert.Single(log, l => l.Contains("/robots.txt"));
        Assert.Single(log, l => l.EndsWith(" /about.html"));        // the #fragment copy isn't read twice
        Assert.DoesNotContain(log, l => l.Contains("localhost"));     // other sites aren't read
        Assert.DoesNotContain(log, l => l.Contains("commented") || l.Contains("script-link") || l.Contains("not-a-link"));
        Assert.DoesNotContain(log, l => l.Contains("/files/"));       // files are listed, not fetched

        var report = r.Files.Single(f => f.Url.AbsolutePath == "/download.php");
        Assert.Equal("report.zip", report.FileName);                  // from Content-Disposition
        Assert.Equal(1500, report.Size);
        Assert.Equal(site.Url("index.html").AbsoluteUri, report.FoundOn.AbsoluteUri);
        Assert.Equal(site.Url("docs/index.html").AbsoluteUri, r.Files.Single(f => f.FileName == "manual.pdf").FoundOn.AbsoluteUri);

        Assert.Equal(GrabberPhase.Done, progress[^1].Phase);
        Assert.Equal(15, progress[^1].FilesFound);
        Assert.Contains(progress, p => p.Phase == GrabberPhase.ReadingPages && p.Current is not null);
    }

    [Fact]
    public void DeeperFollowsMetaRefreshAndRobotsCanBeIgnored()
    {
        using var site = new SiteServer();
        var r = Grab(site.Url(), o => o with { Depth = 3, RespectRobots = false });
        var paths = Paths(r);
        Assert.Contains("/files/deep.zip", paths);
        Assert.Contains("/files/deepest.zip", paths);
        Assert.Contains("/files/refresh.7z", paths);
        Assert.Contains("/gallery/sub/g2.jpg", paths);
        Assert.Contains("/files/secret.zip", paths);
        Assert.Equal(0, r.BlockedByRobots);
        Assert.DoesNotContain(site.Log(), l => l.Contains("robots.txt"));
        Assert.Equal(paths.Length, paths.Distinct().Count());
    }

    [Fact]
    public void FileTypeFilterIncludeAndExclude()
    {
        using var site = new SiteServer();
        var zips = Grab(site.Url(), o => o with { Depth = 1, Extensions = FileTypes.ParseList("zip") });
        Assert.Equal(["/files/a.zip", "/files/open.zip", "/download.php?f=report.zip"], Paths(zips));

        var images = Grab(site.Url(), o => o with { Depth = 1, Extensions = new HashSet<string>(FileTypes.Images), Include = ["*/images/*"] });
        Assert.Equal(["/images/favicon.ico", "/images/photo.jpg", "/images/small.png", "/images/large.png", "/images/lazy.webp", "/images/poster.jpg"], Paths(images));

        var css = Grab(site.Url(), o => o with { Extensions = FileTypes.ParseList("css") });
        Assert.Equal(["/style.css"], Paths(css));

        var noDeep = Grab(site.Url(), o => o with { Depth = 3, Exclude = ["deep", "*.mp?"] });
        Assert.DoesNotContain(Paths(noDeep), p => p.Contains("deep") || p.EndsWith(".mp4") || p.EndsWith(".mp3"));
        Assert.DoesNotContain(site.Log(), l => l.Contains("/deep/"));
    }

    [Fact]
    public void SameFolderScope()
    {
        using var site = new SiteServer();
        var r = Grab(site.Url("gallery/index.html"), o => o with { Depth = 5, Scope = GrabberScope.SameFolder });
        Assert.Equal(["/gallery/g1.jpg", "/gallery/sub/g2.jpg"], Paths(r));
        Assert.DoesNotContain(site.Log(), l => l.Contains("about.html"));

        var wide = Grab(site.Url("gallery/index.html"), o => o with { Depth = 1, Scope = GrabberScope.SameSite });
        Assert.Contains("/images/photo.jpg", Paths(wide));   // from ../about.html
    }

    [Fact]
    public void ExternalPagesOneLevelOnly()
    {
        using var site = new SiteServer();
        var r = Grab(site.Url(), o => o with { Depth = 1, ExternalPagesOneLevel = true });
        var ext = r.Files.Single(f => f.Url.AbsolutePath == "/files/ext.zip");
        Assert.Equal("localhost", ext.Url.Host);
        Assert.DoesNotContain(Paths(r), p => p.Contains("ext2"));
        var log = site.Log();
        Assert.Contains(log, l => l.Contains("localhost") && l.EndsWith("/ext.html"));
        Assert.DoesNotContain(log, l => l.Contains("ext2.html"));

        var sameSiteFiles = Grab(site.Url(), o => o with { Depth = 1, ExternalPagesOneLevel = true, FilesFromOtherSites = false });
        Assert.DoesNotContain(sameSiteFiles.Files, f => f.Url.Host == "localhost");
    }

    [Fact]
    public void SizeFilterWithHeadAndWithoutHead()
    {
        foreach (var args in new[] { Array.Empty<string>(), ["--no-head"] })
        {
            using var site = new SiteServer(args);
            var r = Grab(site.Url(), o => o with { Depth = 1, MinSize = 1000, MaxSize = 25000 });
            Assert.Equal(["/files/b.pdf?x=1&y=2", "/images/photo.jpg", "/images/large.png", "/images/poster.jpg", "/media/song.mp3",
                          "/files/manual.pdf", "/download.php?f=report.zip", "/gallery/g1.jpg"], Paths(r));
            Assert.Equal(7, r.FilteredBySize);   // favicon, a.zip, small, lazy, clip (too big), notes, open.zip
            Assert.All(r.Files, f => Assert.NotNull(f.Size));
            Assert.Equal(20000, r.Files.Single(f => f.FileName == "photo.jpg").Size);
        }
    }

    [Fact]
    public void LookUpSizesFillsSizeAndType()
    {
        using var site = new SiteServer();
        var r = Grab(site.Url("gallery/index.html"), o => o with { LookUpSizes = true });
        Assert.Equal(["/gallery/g1.jpg"], Paths(r));
        Assert.Equal(1100, r.Files[0].Size);
        Assert.Equal("image/jpeg", r.Files[0].MimeType);
    }

    [Fact]
    public void PageAndFileLimits()
    {
        using var site = new SiteServer();
        var pages = Grab(site.Url(), o => o with { Depth = 3, MaxPages = 2, Parallel = 1 });
        Assert.Equal(2, pages.PagesRead);
        Assert.Equal(Depth0Files, Paths(pages));   // about.html adds no new files
        Assert.Contains(pages.Notes, n => n.Contains("page limit"));

        var files = Grab(site.Url(), o => o with { Depth = 3, MaxFiles = 3 });
        Assert.Equal(Depth0Files[..3], Paths(files));
        Assert.Equal(1, files.PagesRead);   // the limit stopped it before reading more pages
        Assert.Contains(files.Notes, n => n.Contains("file limit"));
    }

    sealed class CancelAfterFirstPage(CancellationTokenSource cts) : IProgress<GrabberProgress>
    {
        public void Report(GrabberProgress p) { if (p.PagesRead >= 1) cts.CancelAfter(100); }   // during the next level
    }

    [Fact]
    public async Task CancelReturnsWhatWasFound()
    {
        using var site = new SiteServer("--delay", "0.4");
        using var cts = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        var task = new SiteGrabber(new GrabberOptions { StartUrl = site.Url(), Depth = 3, Parallel = 2, PerHostDelay = TimeSpan.Zero })
            .RunAsync(new CancelAfterFirstPage(cts), cts.Token);   // not by the clock: a busy PC may not have read a page yet
        var r = await task;
        Assert.True(r.Cancelled);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
        Assert.Equal(Depth0Files, Paths(r).Take(Depth0Files.Length));
    }

    [Fact]
    public void PoliteParallelismAndPerHostDelay()
    {
        using var site = new SiteServer("--delay", "0.2");
        Grab(site.Url(), o => o with { Depth = 2, Parallel = 2, RespectRobots = false });
        Assert.InRange(site.MaxConcurrent(), 1, 2);

        using var slow = new SiteServer();
        var clock = Stopwatch.StartNew();
        Grab(slow.Url(), o => o with { Depth = 1, Parallel = 4, PerHostDelay = TimeSpan.FromMilliseconds(150) });
        int requests = slow.Log().Length;   // robots.txt + 7 pages
        Assert.True(requests >= 8, string.Join("\n", slow.Log()));
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(150 * (requests - 1) * 0.9), $"{requests} requests in {clock.Elapsed}");
    }

    [Fact]
    public void CrawlDelayFromRobotsIsUsed()
    {
        string dir = Path.Combine(Path.GetTempPath(), "haul-grab-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "robots.txt"), "User-agent: *\nCrawl-delay: 0.5\n");
            File.WriteAllText(Path.Combine(dir, "index.html"), "<a href=a.html>a</a><a href=b.html>b</a>");
            File.WriteAllText(Path.Combine(dir, "a.html"), "<a href=x.zip>x</a>");
            File.WriteAllText(Path.Combine(dir, "b.html"), "<a href=y.zip>y</a>");
            using var server = SiteServer.ForFolder(dir);
            var clock = Stopwatch.StartNew();
            var r = Grab(server.Url("index.html"), o => o with { Depth = 1, Parallel = 4 });
            Assert.Equal(["/x.zip", "/y.zip"], Paths(r));
            // Once robots.txt is known, a.html and b.html are asked for 0.5 s apart (PerHostDelay alone would be 0).
            Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(0.45), $"took {clock.Elapsed}");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ResultsGoToAQueueWithTheirPageAsReferrer()
    {
        using var site = new SiteServer();
        var r = Grab(site.Url(), o => o with { Extensions = FileTypes.ParseList("zip pdf") });
        using var f = new AppFixture();
        var entries = r.Files.Select(x => new LinkEntry { Url = x.Url.AbsoluteUri, FileName = x.FileName, Referrer = x.FoundOn.AbsoluteUri, Size = x.Size }).ToList();
        var added = LinkLists.AddToStore(f.Store, entries, new LinkAddOptions { Start = false });
        Assert.Equal(2, added.Added);
        Assert.All(f.Store.Items, i => Assert.Equal(site.Url().AbsoluteUri, i.Referrer));
        Assert.All(f.Store.Items, i => Assert.Equal(DownloadState.Scheduled, i.State));
        Assert.Equal(["a.zip", "b.pdf"], f.Store.Items.Select(i => i.FileName));
    }

    [Fact]
    public void CookiesOnlyGoToTheStartOrigin()
    {
        Assert.NotEqual(SiteGrabber.Origin(new Uri("https://x.test/a")), SiteGrabber.Origin(new Uri("http://x.test/a")));
        Assert.NotEqual(SiteGrabber.Origin(new Uri("https://x.test/a")), SiteGrabber.Origin(new Uri("https://x.test:8443/a")));
        Assert.Equal(SiteGrabber.Origin(new Uri("https://X.test/a")), SiteGrabber.Origin(new Uri("https://x.test:443/b")));

        using var site = new SiteServer();
        Grab(site.Url(), o => o with { Depth = 1, ExternalPagesOneLevel = true, Cookies = "sid=1" });
        var log = site.Log();
        Assert.Contains(log, l => l.Contains("127.0.0.1") && l.Contains("/about.html") && l.EndsWith("[cookie]"));
        Assert.Contains(log, l => l.Contains("localhost") && l.Contains("/ext.html"));
        Assert.DoesNotContain(log, l => l.Contains("localhost") && l.EndsWith("[cookie]"));
    }

    [Fact]
    public void RejectsNonWebStartPage()
    {
        Assert.Throws<ArgumentException>(() => new SiteGrabber(new GrabberOptions { StartUrl = new Uri("ftp://x.test/") }));
    }
}
