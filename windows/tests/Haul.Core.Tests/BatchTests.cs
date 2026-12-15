using Haul.Core.App;

namespace Haul.Core.Tests;

public class BatchTests
{
    [Fact]
    public void NumbersKeepLeadingZeros()
    {
        var r = Batch.Expand("https://x.test/file[001-100].zip");
        Assert.True(r.Ok, r.Error);
        Assert.Equal(100, r.Urls.Count);
        Assert.Equal("https://x.test/file001.zip", r.Urls[0]);
        Assert.Equal("https://x.test/file010.zip", r.Urls[9]);
        Assert.Equal("https://x.test/file100.zip", r.Urls[^1]);
    }

    [Fact]
    public void NumbersWithoutZerosAreNotPadded()
    {
        var r = Batch.Expand("https://x.test/p[8-11].jpg");
        Assert.Equal(["https://x.test/p8.jpg", "https://x.test/p9.jpg", "https://x.test/p10.jpg", "https://x.test/p11.jpg"], r.Urls);
    }

    [Fact]
    public void ZerosOnTheEndValueAlsoPad()
    {
        Assert.Equal(["https://x.test/1/001", "https://x.test/1/002"], Batch.Expand("https://x.test/1/[1-002]").Urls);
    }

    [Fact]
    public void StepAndCountingDown()
    {
        Assert.Equal(["https://x.test/0", "https://x.test/5", "https://x.test/10"], Batch.Expand("https://x.test/[0-10:5]").Urls);
        Assert.Equal(["https://x.test/0", "https://x.test/5"], Batch.Expand("https://x.test/[0-9:5]").Urls);   // stops before passing the end
        Assert.Equal(["https://x.test/3", "https://x.test/2", "https://x.test/1"], Batch.Expand("https://x.test/[3-1]").Urls);
        Assert.Equal(["https://x.test/10", "https://x.test/07", "https://x.test/04", "https://x.test/01"], Batch.Expand("https://x.test/[10-01:3]").Urls);
    }

    [Fact]
    public void Letters()
    {
        var r = Batch.Expand("https://x.test/[a-e].png");
        Assert.Equal(5, r.Urls.Count);
        Assert.Equal("https://x.test/e.png", r.Urls[^1]);
        Assert.Equal(["https://x.test/Z", "https://x.test/X"], Batch.Expand("https://x.test/[Z-X:2]").Urls);
        Assert.NotNull(Batch.Expand("https://x.test/[a-Z]").Error);
    }

    [Fact]
    public void SeveralRangesMakeEveryCombinationLeftmostSlowest()
    {
        var r = Batch.Expand("https://x.test/s[1-2]/e[a-b].mp4");
        Assert.Equal(["https://x.test/s1/ea.mp4", "https://x.test/s1/eb.mp4", "https://x.test/s2/ea.mp4", "https://x.test/s2/eb.mp4"], r.Urls);
        Assert.Equal(4, r.Total);
    }

    [Fact]
    public void ChoiceLists()
    {
        Assert.Equal(["https://x.test/a.jpg", "https://x.test/a.png"], Batch.Expand("https://x.test/a.{jpg,png}").Urls);
        // Braces without a comma stay as typed.
        Assert.NotNull(Batch.Expand("https://x.test/{id}/x").Error);   // no pattern at all
    }

    [Fact]
    public void BracketsThatAreNotRangesStayAsTyped()
    {
        var r = Batch.Expand("http://[::1]:8080/f[1-2].bin");
        Assert.True(r.Ok, r.Error);
        Assert.Equal(["http://[::1]:8080/f1.bin", "http://[::1]:8080/f2.bin"], r.Urls);
        Assert.Equal(2, Batch.Expand("https://x.test/[]/[1-2]").Urls.Count);
    }

    [Fact]
    public void ClearErrors()
    {
        Assert.Contains("no pattern", Batch.Expand("https://x.test/file.zip").Error);
        Assert.NotNull(Batch.Expand("").Error);
        Assert.Contains("step", Batch.Expand("https://x.test/[1-10:0]").Error);
        Assert.Contains("step", Batch.Expand("https://x.test/[1-10:x]").Error);
        Assert.Contains("not a link Haul can download", Batch.Expand("mailto:x[1-3]@x.test").Error);
        Assert.Equal("ftp://x.test/2", Batch.Expand("ftp://x.test/[1-3]").Urls[1]);
        Assert.Contains("not a link Haul can download", Batch.Expand("file[1-3].zip").Error);
        Assert.Contains("not a range", Batch.Expand("https://x.test/[1-z]").Error);
    }

    [Fact]
    public void TooManyIsCappedWithTheTotal()
    {
        var r = Batch.Expand("https://x.test/[1-1000]/[1-1000]");
        Assert.True(r.TooMany);
        Assert.False(r.Ok);
        Assert.Equal(1_000_000, r.Total);
        Assert.Equal(Batch.DefaultLimit, r.Urls.Count);
        var small = Batch.Expand("https://x.test/[1-20]", limit: 5);
        Assert.True(small.TooMany);
        Assert.Equal(5, small.Urls.Count);
        Assert.Equal((20L, (string?)null), Batch.Count("https://x.test/[1-20]"));
        // Huge totals don't overflow.
        Assert.Equal(long.MaxValue, Batch.Count("https://x.test/[1-999999999][1-999999999][1-999999999]").Total);
    }

    [Fact]
    public void HugeNumbersGiveAClearErrorNotACrash()
    {
        foreach (var p in new[] { "https://x.test/[-9223372036854775808-0]", "https://x.test/[0-9223372036854775807]",
                                  "https://x.test/[-999999999999999999999-1]", "https://x.test/[1-1234567890123456789]" })
        {
            var r = Batch.Expand(p);
            Assert.Contains("too big", r.Error);
            Assert.Empty(r.Urls);
        }
        Assert.NotNull(Batch.ExpandWildcard("https://x.test/*", "-9223372036854775808", "0").Error);
        // 18 digits is fine and counts correctly.
        var big = Batch.Expand("https://x.test/[-999999999999999999-999999999999999999]");
        Assert.Null(big.Error);
        Assert.Equal(1_999_999_999_999_999_999, big.Total);
        Assert.True(big.TooMany);
        Assert.Equal("https://x.test/-999999999999999999", big.Urls[0]);
        Assert.Equal(long.MaxValue, Batch.Count("https://x.test/[1-999999999999999999][1-999999999999999999]").Total);
    }

    [Fact]
    public void WildcardFormLikeIdm()
    {
        var r = Batch.ExpandWildcard("https://x.test/img*.jpg", "1", "3", zeroPad: 3);
        Assert.Equal(["https://x.test/img001.jpg", "https://x.test/img002.jpg", "https://x.test/img003.jpg"], r.Urls);
        Assert.Equal(["https://x.test/b/b.png", "https://x.test/c/c.png"], Batch.ExpandWildcard("https://x.test/*/*.png", "b", "c").Urls);
        Assert.Equal(["https://x.test/0", "https://x.test/10"], Batch.ExpandWildcard("https://x.test/*", "0", "10", step: 10).Urls);
        Assert.NotNull(Batch.ExpandWildcard("https://x.test/x.jpg", "1", "2").Error);
        Assert.NotNull(Batch.ExpandWildcard("https://x.test/*", "1", "b").Error);
        Assert.NotNull(Batch.ExpandWildcard("https://x.test/*", "a", "B").Error);
        // A literal [ in the wildcard form is not a range.
        Assert.Contains("1-2", Batch.ExpandWildcard("https://x.test/[1-2]/*", "1", "1").Urls.Single());
        Assert.True(Batch.ExpandWildcard("https://x.test/*", "1", "20000").TooMany);
    }
}

public class BatchTestsLinkLists
{
    [Fact]
    public void TextListSkipsCommentsBlanksAndDuplicates()
    {
        var r = LinkLists.ParseText("""
            # my links
            https://x.test/a.zip

               https://x.test/b.zip
            https://x.test/a.zip
            see https://x.test/c.zip, and (https://x.test/d_(1).zip).
            just words
            """);
        Assert.Equal(["https://x.test/a.zip", "https://x.test/b.zip", "https://x.test/c.zip", "https://x.test/d_(1).zip"], r.Links.Select(l => l.Url));
        Assert.Single(r.Warnings);
        Assert.Contains("just words", r.Warnings[0]);
    }

    [Fact]
    public void TextWithDetailsRoundTrips()
    {
        var links = new[]
        {
            new LinkEntry { Url = "https://x.test/a.zip", FileName = "My A.zip", Folder = @"D:\Stuff" },
            new LinkEntry { Url = "https://x.test/b.zip" },
        };
        string text = LinkLists.ToText(links, withDetails: true);
        Assert.Equal("https://x.test/a.zip\tMy A.zip\tD:\\Stuff\r\nhttps://x.test/b.zip\r\n", text);
        var back = LinkLists.ParseText(text);
        Assert.Equal(links, back.Links);
        Assert.Equal("https://x.test/a.zip\r\nhttps://x.test/b.zip\r\n", LinkLists.ToText(links));
    }

    [Fact]
    public void LinksFromPastedHtml()
    {
        string html = """
            <p>Files: <a href="https://x.test/a.zip">A</a> <a href='/rel/b.pdf'>B</a>
            <img src="https://cdn.x.test/p.jpg" srcset="https://cdn.x.test/p2.jpg 2x">
            <a href="mailto:x@y.z">mail</a> <a href="https://x.test/a.zip#again">dup</a>
            plain https://other.test/c.7z here &amp; there</p>
            """;
        Assert.Equal(["https://x.test/a.zip", "https://cdn.x.test/p.jpg", "https://cdn.x.test/p2.jpg", "https://other.test/c.7z"],
            LinkLists.ExtractLinks(html));
        // With the page's address, relative links work too.
        Assert.Contains("https://x.test/rel/b.pdf", LinkLists.ExtractLinks(html, new Uri("https://x.test/page.html")));
        Assert.Equal(["ftps://y.test/b.zip", "ftp://x.test/a.iso"], LinkLists.ExtractLinks("get ftp://x.test/a.iso, or <a href=\"ftps://y.test/b.zip\">this</a>"));
        // A text "list" that is really HTML.
        Assert.Equal(4, LinkLists.ParseText(html).Links.Count);
    }

    [Fact]
    public void JsonRoundTripKeepsDetailsButNeverCookies()
    {
        var links = new List<LinkEntry>
        {
            new() { Url = "https://x.test/a.zip", FileName = "a.zip", Folder = @"C:\Downloads\Stuff", Queue = "Night", Category = "Compressed", Referrer = "https://x.test/", Cookies = "secret=1", Size = 123 },
            new() { Url = "https://www.youtube.com/watch?v=abc", Kind = "video", Quality = "1080", Title = "A video" },
        };
        string json = LinkLists.ToJson(links, new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.DoesNotContain("secret", json);
        Assert.Contains("\"format\": \"haul-links\"", json);
        var back = LinkLists.ParseJson(json);
        Assert.Empty(back.Warnings);
        Assert.Equal(links[0] with { Cookies = null }, back.Links[0]);
        Assert.Equal(links[1], back.Links[1]);
        Assert.Equal(LinkListFormat.Json, LinkLists.Detect(json));
    }

    [Fact]
    public void JsonAcceptsABareArrayAndReportsBadEntries()
    {
        var r = LinkLists.ParseJson("""[{"url":"https://x.test/a"}, {"url":"javascript:alert(1)"}, {"name":"x"}, null]""");
        Assert.Single(r.Links);
        Assert.Contains("3 entries", r.Warnings[0]);
        Assert.NotEmpty(LinkLists.ParseJson("{ not json").Warnings);
        Assert.Empty(LinkLists.ParseJson("{ not json").Links);
    }

    const string Ef2Sample =
        "<\r\nhttps://x.test/files/a.zip\r\nreferer: https://x.test/page.html\r\ncookie: sid=42; theme=dark\r\nUser-Agent: Mozilla/5.0 (Windows NT 10.0)\r\nfilename: Report 2026.zip\r\n>\r\n" +
        "<\r\nhttp://x.test/b.iso\r\n>\r\n" +
        "<\r\nhttps://x.test/form\r\npostdata: a=1&b=2\r\n>\r\n" +
        "<\r\nhttps://x.test/members/c.pdf\r\nusername: me\r\npassword: hunter2\r\n>\r\n" +
        "<\r\nftp://x.test/d.zip\r\n>\r\n" +
        "<\r\nhttps://x.test/no-end.zip\r\n" +
        "<\r\nhttps://x.test/last.zip\r\n>\r\n";

    [Fact]
    public void ReadsIdmEf2()
    {
        Assert.Equal(LinkListFormat.Ef2, LinkLists.Detect(Ef2Sample));
        var r = LinkLists.ParseEf2(Ef2Sample);
        Assert.Equal(["https://x.test/files/a.zip", "http://x.test/b.iso", "https://x.test/members/c.pdf", "ftp://x.test/d.zip", "https://x.test/no-end.zip", "https://x.test/last.zip"],
            r.Links.Select(l => l.Url));
        var a = r.Links[0];
        Assert.Equal("https://x.test/page.html", a.Referrer);
        Assert.Equal("sid=42; theme=dark", a.Cookies);
        Assert.Equal("Mozilla/5.0 (Windows NT 10.0)", a.UserAgent);
        Assert.Equal("Report 2026.zip", a.FileName);
        Assert.Equal(2, r.Warnings.Count);   // POST left out, password not imported (ftp links are imported)
        Assert.DoesNotContain(r.Warnings, w => w.Contains("hunter2"));
    }

    [Fact]
    public void WritesEf2ThatReadsBack()
    {
        var links = new[] { new LinkEntry { Url = "https://x.test/a.zip", Referrer = "https://x.test/", FileName = "a.zip", UserAgent = "UA", Cookies = "c=1" } };
        string ef2 = LinkLists.ToEf2(links);
        Assert.DoesNotContain("c=1", ef2);
        Assert.StartsWith("<\r\nhttps://x.test/a.zip\r\n", ef2);
        Assert.Equal(links[0] with { Cookies = null }, LinkLists.ParseEf2(ef2).Links.Single());
    }

    [Fact]
    public void ReadFileChoosesTheFormat()
    {
        string dir = Path.Combine(Path.GetTempPath(), "haul-lists-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "list.ef2"), Ef2Sample);
            File.WriteAllText(Path.Combine(dir, "list.txt"), "\uFEFFhttps://x.test/1\nhttps://x.test/2\n");
            File.WriteAllText(Path.Combine(dir, "list.json"), LinkLists.ToJson([new LinkEntry { Url = "https://x.test/j" }]));
            File.WriteAllText(Path.Combine(dir, "noext"), LinkLists.ToJson([new LinkEntry { Url = "https://x.test/k" }]));
            Assert.Equal(6, LinkLists.ReadFile(Path.Combine(dir, "list.ef2")).Links.Count);
            Assert.Equal(2, LinkLists.ReadFile(Path.Combine(dir, "list.txt")).Links.Count);
            Assert.Equal("https://x.test/j", LinkLists.ReadFile(Path.Combine(dir, "list.json")).Links.Single().Url);
            Assert.Equal("https://x.test/k", LinkLists.ReadFile(Path.Combine(dir, "noext")).Links.Single().Url);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AddsToTheStoreWithQueuesFoldersAndSkipsDuplicates()
    {
        using var f = new AppFixture(s => s.Queues.Add(new QueueSettings { Id = "q-night", Name = "Night" }));
        f.Add("https://x.test/already.zip");
        string saved = Path.Combine(f.Downloads, "Saved");   // inside the download folder: used without asking
        var links = new List<LinkEntry>
        {
            new() { Url = "https://x.test/already.zip" },
            new() { Url = "https://x.test/a.zip", FileName = "Renamed.zip", Folder = saved, Queue = "night", Referrer = "https://x.test/p", Cookies = "k=v" },
            new() { Url = "https://x.test/b.zip", Folder = "relative\\folder", Queue = "Unknown queue", Category = "Nope" },
            new() { Url = "https://x.test/c.zip", Queue = "Weekend" },
            new() { Url = "not a link" },
        };
        var result = LinkLists.AddToStore(f.Store, links, new LinkAddOptions { QueueId = QueueSettings.MainId, Start = false, UseSavedFolders = true });
        Assert.Equal(3, result.Added);
        Assert.Equal(1, result.SkippedExisting);
        Assert.Equal(1, result.Invalid);

        var a = f.Store.Items.Single(i => i.Url == "https://x.test/a.zip");
        Assert.Equal("Renamed.zip", a.FileName);
        Assert.Equal(saved, a.Folder);
        Assert.Equal("q-night", a.QueueId);
        Assert.Equal(DownloadState.Scheduled, a.State);   // added waiting, not started
        Assert.Equal("https://x.test/p", a.Referrer);
        Assert.Equal("k=v", a.Cookies);

        var b = f.Store.Items.Single(i => i.Url == "https://x.test/b.zip");
        Assert.Equal(f.Downloads, b.Folder);               // a relative folder from another PC isn't used
        Assert.Equal(QueueSettings.MainId, b.QueueId);
        Assert.Equal("Compressed", b.Category);            // unknown category: by file type

        // Creating missing queues on request.
        var r2 = LinkLists.AddToStore(f.Store, [new LinkEntry { Url = "https://x.test/d.zip", Queue = "Weekend" }],
            new LinkAddOptions { CreateMissingQueues = true });
        var weekend = f.Settings.Current.Queues.Single(q => q.Name == "Weekend");
        Assert.Equal(weekend.Id, r2.Items.Single().QueueId);
    }

    [Fact]
    public void SavedFoldersFromAListAreCheckedWithoutTouchingTheNetwork()
    {
        using var f = new AppFixture();
        string outside = Path.Combine(f.Root, "Elsewhere");   // exists, but not a download folder
        Directory.CreateDirectory(outside);
        string inside = Path.Combine(f.Downloads, "Sub");
        var settings = f.Settings.Current;
        string[] refused =
        [
            @"\\attacker\share\x", "//attacker/share", @"\\?\C:\x", @"\\.\pipe\x", "relative\\x", "Downloads",
            Path.Combine(f.Downloads, "..", "..", "x"), "/Users/me/AppData/Roaming/Microsoft/Windows/Start Menu/Programs/Startup",
            @"C:\Users\me\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup",
        ];
        foreach (var bad in refused) Assert.Null(LinkLists.SavedFolder(bad, settings, [bad]));
        Assert.Equal(inside, LinkLists.SavedFolder(inside, settings, []));
        Assert.Null(LinkLists.SavedFolder(outside, settings, []));                 // outside: only when confirmed
        Assert.Equal(outside, LinkLists.SavedFolder(outside, settings, [outside]));

        var links = new[]
        {
            new LinkEntry { Url = "https://x.test/1", Folder = outside },
            new LinkEntry { Url = "https://x.test/2", Folder = inside },
            new LinkEntry { Url = "https://x.test/3", Folder = @"\\attacker\share" },
            new LinkEntry { Url = "https://x.test/4", Folder = Path.Combine(f.Root, "does-not-exist") },
        };
        Assert.Equal([outside], LinkLists.FoldersNeedingConfirmation(links, settings));

        // Off by default: a shared list doesn't choose folders unless asked to.
        var plain = LinkLists.AddToStore(f.Store, links, new LinkAddOptions());
        Assert.All(plain.Items, i => Assert.Equal(f.Downloads, i.Folder));
        using var g = new AppFixture();
        var used = LinkLists.AddToStore(g.Store, links, new LinkAddOptions { UseSavedFolders = true });
        Assert.Equal([g.Downloads, g.Downloads, g.Downloads, g.Downloads], used.Items.Select(i => i.Folder));   // g's own download folder differs
        using var h = new AppFixture();
        string hInside = Path.Combine(h.Downloads, "Sub");
        var confirmed = LinkLists.AddToStore(h.Store,
            [new LinkEntry { Url = "https://x.test/1", Folder = outside }, new LinkEntry { Url = "https://x.test/2", Folder = hInside }],
            new LinkAddOptions { UseSavedFolders = true, ConfirmedFolders = [outside] });
        Assert.Equal([outside, hInside], confirmed.Items.Select(i => i.Folder));
    }

    [Fact]
    public void ExportsNeverContainPasswords()
    {
        using var f = new AppFixture();
        f.Add("https://user:s3cret@x.test/a.zip", b => b.Start = false);
        var entries = LinkLists.FromItems(f.Store.Items, f.Settings.Current);
        Assert.Equal("https://x.test/a.zip", entries[0].Url);
        var raw = new[] { new LinkEntry { Url = "ftp://me:pa55@x.test/b.iso", Referrer = "https://u:pw2@x.test/page" } };
        foreach (var text in new[] { LinkLists.ToJson(raw), LinkLists.ToText(raw, true), LinkLists.ToEf2(raw) })
        {
            Assert.DoesNotContain("pa55", text);
            Assert.DoesNotContain("pw2", text);
            Assert.Contains("ftp://x.test/b.iso", text);
        }
    }

    [Fact]
    public void ExportFromItemsUsesQueueNames()
    {
        using var f = new AppFixture(s => s.Queues.Add(new QueueSettings { Id = "q-night", Name = "Night" }));
        f.Add("https://x.test/a.zip", b => { b.QueueId = "q-night"; b.Start = false; });
        f.Add("https://www.youtube.com/watch?v=abc", b => { b.Kind = DownloadKind.Video; b.QualityId = "720"; b.Start = false; });
        var entries = LinkLists.FromItems(f.Store.Items, f.Settings.Current);
        Assert.Equal("Night", entries[0].Queue);
        Assert.Equal("a.zip", entries[0].FileName);
        Assert.Equal("video", entries[1].Kind);
        Assert.Equal("720", entries[1].Quality);

        // Moving the list to another PC: same items, in a queue of the same name.
        using var other = new AppFixture(s => s.Queues.Add(new QueueSettings { Id = "q-other-id", Name = "night" }));
        var import = LinkLists.ParseJson(LinkLists.ToJson(entries));
        var r = LinkLists.AddToStore(other.Store, import.Links, new LinkAddOptions());
        Assert.Equal(2, r.Added);
        Assert.Equal("q-other-id", r.Items[0].QueueId);
        Assert.Equal(DownloadKind.Video, r.Items[1].Kind);
        Assert.Equal("720", r.Items[1].QualityId);
    }
}
