using System.Net;
using System.Net.Http;
using Haul.Core;
using Haul.Core.App;

namespace Haul.Core.Tests;

/// <summary>IDM parity: command line, automatic retries, per-queue "when done", quota, categories by site, folders, antivirus, updates.</summary>
public class AppCoreTestsIdm
{
    static readonly DateTimeOffset T0 = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

    // MARK: Command line

    [Fact]
    public void ParsesIdmCommandLine()
    {
        var c = AppCommand.Parse(["/d", "https://x.test/a b.zip", "/p", @"C:\Down loads", "/f", "b.zip", "/a", "/n", "/q", "/h", "/s"]);
        Assert.Equal("https://x.test/a b.zip", c.Url);
        Assert.Equal(@"C:\Down loads", c.Folder);
        Assert.Equal("b.zip", c.FileName);
        Assert.True(c.AddToQueue && c.Silent && c.QuitWhenDone && c.HangUp && c.StartMainQueue);
        Assert.Empty(c.Warnings);
        Assert.Empty(c.Links);

        var dash = AppCommand.Parse(["-D", "\"https://x.test/q.iso\"", "-N"]);
        Assert.Equal("https://x.test/q.iso", dash.Url);
        Assert.True(dash.Silent);
        Assert.False(dash.AddToQueue);

        var plain = AppCommand.Parse(["haul://add?url=x", "https://x.test/f.zip", "--hidden", "--show"]);
        Assert.Equal(["haul://add?url=x", "https://x.test/f.zip"], plain.Links);
        Assert.True(plain.Hidden && plain.Show);
        Assert.Null(plain.Url);

        var broken = AppCommand.Parse(["/d", "/n", "/x"]);
        Assert.Null(broken.Url);
        Assert.True(broken.Silent);
        Assert.Equal(2, broken.Warnings.Count);   // /d without a link, unknown /x
        Assert.True(AppCommand.Parse([]).IsEmpty);
        Assert.False(AppCommand.Parse(["/s"]).IsEmpty);
    }

    // MARK: Retries

    [Fact]
    public void RetryPolicySortsErrors()
    {
        Assert.True(RetryPolicy.IsRetryable(HaulException.Network("reset")));
        Assert.True(RetryPolicy.IsRetryable(HaulException.PrematureEnd()));
        Assert.True(RetryPolicy.IsRetryable(HaulException.BadStatus(503)));
        Assert.True(RetryPolicy.IsRetryable(HaulException.BadStatus(429)));
        Assert.True(RetryPolicy.IsRetryable(new TimeoutException()));
        Assert.True(RetryPolicy.IsRetryable(new HttpRequestException("no route")));
        Assert.True(RetryPolicy.IsRetryable(new AggregateException(HaulException.Network("x"))));
        Assert.True(RetryPolicy.IsRetryable(HaulException.Ftp(421, "bye")));          // FTP 4xx: temporary
        Assert.False(RetryPolicy.IsRetryable(HaulException.Ftp(550, "no", "file"), isFtp: true));
        Assert.False(RetryPolicy.IsRetryable(HaulException.BadStatus(404)));
        Assert.False(RetryPolicy.IsRetryable(HaulException.BadStatus(410)));
        Assert.False(RetryPolicy.IsRetryable(HaulException.BadStatus(501)));
        Assert.False(RetryPolicy.IsRetryable(HaulException.LoginFailed("530")));
        Assert.False(RetryPolicy.IsRetryable(HaulException.IO("disk full", new IOException("full", unchecked((int)0x80070070)))));
        Assert.False(RetryPolicy.IsRetryable(HaulException.Network("x", new IOException("full", unchecked((int)0x80070070)))));
        Assert.False(RetryPolicy.IsRetryable(HaulException.Tool("yt-dlp failed")));
        Assert.False(RetryPolicy.IsRetryable(new InvalidOperationException()));
        Assert.False(RetryPolicy.IsRetryable(null));
        Assert.Equal("25 s", RetryPolicy.Wait(TimeSpan.FromSeconds(24.2)));
        Assert.Equal("2 min 5 s", RetryPolicy.Wait(TimeSpan.FromSeconds(125)));
    }

    [Fact]
    public void FailedDownloadsAreTriedAgainBySelf()
    {
        var clock = new FakeClock(T0);
        using var f = new AppFixture(s => { s.MainQueue.RetryCount = 2; s.MainQueue.RetryDelaySeconds = 30; }, clock);
        int failedEvents = 0;
        f.Store.DownloadFailed += (_, _) => Interlocked.Increment(ref failedEvents);
        var a = f.Add("http://h.test/a.zip");
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "running");

        f.Runner.Fail(a.Id, "connection reset", retryable: true);
        Wait.Until(() => f.Store.Get(a.Id)!.WaitingToRetry, "waiting to retry");
        var waiting = f.Store.Get(a.Id)!;
        Assert.Equal(DownloadState.Failed, waiting.State);
        Assert.Equal(1, waiting.RetryCount);
        Assert.Equal(T0.AddSeconds(30), waiting.RetryAt);
        Assert.Equal("Retrying in 25 s (1/2)", waiting.RetryText(T0.AddSeconds(5), 2));
        Assert.Equal(0, failedEvents);   // not reported yet

        f.Store.Wake();   // too early: nothing happens
        Assert.True(f.Store.Get(a.Id)!.WaitingToRetry);
        clock.Advance(TimeSpan.FromSeconds(30));
        f.Store.Wake();
        Wait.Until(() => f.Runner.Runs.Count(r => r.Job.Item.Id == a.Id) == 2 && f.Runner.ActiveIds.Contains(a.Id), "second try");

        f.Runner.Fail(a.Id, "connection reset", retryable: true);
        Wait.Until(() => f.Store.Get(a.Id)!.RetryCount == 2 && f.Store.Get(a.Id)!.WaitingToRetry, "waiting again");
        clock.Advance(TimeSpan.FromSeconds(31));
        f.Store.Wake();
        Wait.Until(() => f.Runner.Runs.Count(r => r.Job.Item.Id == a.Id) == 3 && f.Runner.ActiveIds.Contains(a.Id), "third try");

        f.Runner.Fail(a.Id, "connection reset", retryable: true);   // tries used up
        Wait.Until(() => failedEvents == 1, "reported once");
        var failed = f.Store.Get(a.Id)!;
        Assert.Null(failed.RetryAt);
        Assert.Equal(DownloadState.Failed, failed.State);

        // The user's Resume starts the count over; a permanent error doesn't retry at all.
        f.Store.Resume(a.Id);
        Wait.Until(() => f.Runner.Runs.Count(r => r.Job.Item.Id == a.Id) == 4 && f.Runner.ActiveIds.Contains(a.Id), "resumed");
        Assert.Equal(0, f.Store.Get(a.Id)!.RetryCount);
        f.Runner.Fail(a.Id);   // 404
        Wait.Until(() => failedEvents == 2, "404 reported");
        Assert.Null(f.Store.Get(a.Id)!.RetryAt);
    }

    [Fact]
    public void PausingOrStoppingCancelsARetry()
    {
        var clock = new FakeClock(T0);
        using var f = new AppFixture(s => s.MainQueue.RetryDelaySeconds = 10, clock);
        var a = f.Add("http://h.test/a.zip");
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "running");
        f.Runner.Fail(a.Id, "timeout", retryable: true);
        Wait.Until(() => f.Store.Get(a.Id)!.WaitingToRetry, "waiting");
        f.Store.Pause(a.Id);
        Assert.Equal(DownloadState.Paused, f.State(a.Id));
        Assert.Null(f.Store.Get(a.Id)!.RetryAt);
        clock.Advance(TimeSpan.FromMinutes(1));
        f.Store.Wake();
        Assert.Equal(DownloadState.Paused, f.State(a.Id));

        f.Store.Resume(a.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "running again");
        f.Runner.Fail(a.Id, "timeout", retryable: true);
        Wait.Until(() => f.Store.Get(a.Id)!.WaitingToRetry, "waiting again");
        f.Store.StopQueue(QueueSettings.MainId);
        Assert.Null(f.Store.Get(a.Id)!.RetryAt);
        Assert.Equal(DownloadState.Failed, f.State(a.Id));

        // Retry waits survive a restart.
        f.Store.Resume(a.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "running a third time");
        f.Runner.Fail(a.Id, "timeout", retryable: true);
        Wait.Until(() => f.Store.Get(a.Id)!.WaitingToRetry, "waiting a third time");
        f.Store.Dispose();
        using var again = f.NewStore();
        Assert.True(again.Get(a.Id)!.WaitingToRetry);
    }

    // MARK: Per-queue "when done"

    [Fact]
    public void EachQueueHasItsOwnWhenDone()
    {
        using var f = new AppFixture(s =>
        {
            s.WhenDone = WhenDoneAction.Sleep;   // the old global setting: the main queue's default
            s.Queues.Add(new QueueSettings { Id = "night", Name = "Night", MaxSimultaneous = 1, WhenDone = WhenDoneAction.RunProgram, WhenDoneProgram = @"C:\Tools\done.cmd", WhenDoneArguments = "--all" });
        });
        Assert.Equal(WhenDoneAction.Sleep, f.Settings.Current.WhenDoneFor(f.Settings.Current.MainQueue));
        var queued = new List<WhenDoneRequest>();
        f.Store.QueueDone += (_, r) => { lock (queued) queued.Add(r); };
        var n1 = f.Add("http://h.test/n1.zip", r => r.QueueId = "night");
        var n2 = f.Add("http://h.test/n2.zip", r => r.QueueId = "night");
        var m = f.Add("http://h.test/m.zip");
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(n1.Id) && f.Runner.ActiveIds.Contains(m.Id), "running");
        f.Runner.Finish(n1.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(n2.Id), "n2 running");
        Assert.Empty(f.System.WhenDoneRequests);
        f.Runner.Finish(n2.Id);
        Wait.Until(() => f.System.WhenDoneRequests.Count == 1, "night done");
        var night = f.System.WhenDoneRequests.Single();
        Assert.Equal(new WhenDoneRequest(WhenDoneAction.RunProgram, "night", "Night", @"C:\Tools\done.cmd", "--all"), night);

        f.Runner.Finish(m.Id);
        Wait.Until(() => f.System.WhenDoneRequests.Count == 2, "main done");
        Assert.Equal(WhenDoneAction.Sleep, f.System.WhenDoneRequests.Last().Action);
        Assert.Equal(2, queued.Count);

        // Stopped by the user: no "when done".
        var n3 = f.Add("http://h.test/n3.zip", r => r.QueueId = "night");
        var n4 = f.Add("http://h.test/n4.zip", r => r.QueueId = "night");
        Wait.Until(() => f.Runner.ActiveIds.Contains(n3.Id), "n3 running");
        f.Runner.Finish(n3.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(n4.Id), "n4 running");
        f.Store.StopQueue("night");
        Wait.Until(() => f.Store.RunningCount == 0, "stopped");
        Thread.Sleep(100);
        Assert.Equal(2, f.System.WhenDoneRequests.Count);
    }

    // MARK: Quota

    [Fact]
    public void QuotaPausesEverythingUntilTheWindowEnds()
    {
        var clock = new FakeClock(T0);
        using var f = new AppFixture(s => { s.Quota.Enabled = true; s.Quota.MegaBytes = 10; s.Quota.Minutes = 30; s.MaxSimultaneous = 2; }, clock);
        var quotaEvents = new List<DateTimeOffset?>();
        f.Store.QuotaChanged += (_, at) => { lock (quotaEvents) quotaEvents.Add(at); };
        var a = f.Add("http://h.test/a.zip");
        var b = f.Add("http://h.test/b.zip");
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id) && f.Runner.ActiveIds.Contains(b.Id), "both running");
        f.Runner.Active(a.Id).Job.Report(new RunnerUpdate { Received = 4_000_000, Total = 50_000_000 });
        clock.Advance(TimeSpan.FromMinutes(5));
        f.Runner.Active(b.Id).Job.Report(new RunnerUpdate { Received = 5_000_000, Total = 50_000_000 });
        Assert.Null(f.Store.QuotaResumesAt);
        f.Runner.Active(a.Id).Job.Report(new RunnerUpdate { Received = 5_500_000, Total = 50_000_000 });   // 10.5 MB in the window

        Assert.Equal(T0.AddMinutes(30), f.Store.QuotaResumesAt);
        Wait.Until(() => f.Store.RunningCount == 0, "both stopped");
        foreach (var id in new[] { a.Id, b.Id })
        {
            var item = f.Store.Get(id)!;
            Assert.Equal(DownloadState.Queued, item.State);
            Assert.Equal(DownloadStore.QuotaNote(T0.AddMinutes(30)), item.Note);
        }
        Assert.Equal("Quota reached, resumes at " + T0.AddMinutes(30).ToLocalTime().ToString("HH:mm"), f.Store.Get(a.Id)!.Note);
        f.Store.Wake();   // too early
        Thread.Sleep(50);
        Assert.Equal(0, f.Store.RunningCount);
        f.Store.StartNow(a.Id);   // "Start now" respects the quota too
        Thread.Sleep(50);
        Assert.Equal(0, f.Store.RunningCount);
        Assert.Equal(DownloadStore.QuotaNote(T0.AddMinutes(30)), f.Store.Get(a.Id)!.Note);

        clock.Advance(TimeSpan.FromMinutes(25));
        f.Store.Wake();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id) && f.Runner.ActiveIds.Contains(b.Id), "running again");
        Assert.Null(f.Store.QuotaResumesAt);
        Assert.Null(f.Store.Get(a.Id)!.Note);
        lock (quotaEvents) Assert.Equal([T0.AddMinutes(30), null], quotaEvents);
    }

    // MARK: Categories and folders

    [Fact]
    public void CategoriesBySiteComeBeforeExtensions()
    {
        var s = new AppSettings();
        s.Categories.Insert(0, new CategoryDefinition { Name = "Work", Sites = ["intranet.example.com", "https://www.files.test/"] });
        s.Normalize();
        Assert.Equal("Work", s.CategoryFor("report.pdf", "intranet.example.com").Name);
        Assert.Equal("Work", s.CategoryFor("movie.mp4", "cdn.files.test").Name);
        Assert.Equal("Documents", s.CategoryFor("report.pdf", "example.com").Name);
        Assert.Equal("Documents", s.CategoryFor("report.pdf", "notintranet.example.com.evil.test").Name);
        Assert.Equal("Documents", s.CategoryFor("report.pdf").Name);

        using var f = new AppFixture(st => st.Categories.Insert(0, new CategoryDefinition { Name = "Work", Sites = ["intranet.example.com"] }));
        Assert.Equal("Work", f.Add("https://intranet.example.com/a.zip").Category);
        Assert.Equal("Compressed", f.Add("https://other.example.com/a.zip").Category);
    }

    [Fact]
    public void RemembersFoldersPerCategoryAndRecentOnes()
    {
        var s = new AppSettings { DownloadFolder = @"C:\Down" };
        Assert.Equal(@"C:\Down", s.SuggestedFolder("Music"));
        s.RememberFolder("Music", @"D:\Music");
        s.RememberFolder("Video", @"E:\Films");
        s.RememberFolder("Music", @"D:\Music\");   // same folder: moves to the top, no duplicate
        Assert.Equal([@"D:\Music\", @"E:\Films"], s.RecentFolders);
        Assert.Equal(@"D:\Music\", s.SuggestedFolder("music"));
        Assert.Equal(@"C:\Down", s.SuggestedFolder("Documents"));
        for (int i = 0; i < 15; i++) s.RememberFolder(null, $@"F:\{i}");
        Assert.Equal(AppSettings.MaxRecentFolders, s.RecentFolders.Count);
        Assert.Equal(@"F:\14", s.RecentFolders[0]);

        // Saved and loaded.
        string path = Path.Combine(Path.GetTempPath(), $"haul-settings-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(path);
            store.Update(x => { x.RememberFolder("Music", @"D:\Music"); x.HiddenColumns = ["speed"]; x.Quota.Enabled = true; x.AntivirusProgram = @"C:\av.exe"; });
            var loaded = new SettingsStore(path).Current;
            Assert.Equal(@"D:\Music", loaded.LastFolders["MUSIC"]);
            Assert.Equal(["speed"], loaded.HiddenColumns);
            Assert.True(loaded.Quota.Enabled);
            Assert.Equal(@"C:\av.exe", loaded.AntivirusProgram);
            Assert.Equal("[File]", loaded.AntivirusArguments);
            Assert.Equal(5, loaded.MainQueue.RetryCount);
            Assert.Equal(30, loaded.MainQueue.RetryDelaySeconds);
        }
        finally { File.Delete(path); }
    }

    // MARK: Antivirus

    [Theory]
    [InlineData("[File]", @"C:\Down\a.zip", "\"C:\\Down\\a.zip\"")]
    [InlineData("/scan [File] /quiet", @"C:\My Downloads\a b.zip", "/scan \"C:\\My Downloads\\a b.zip\" /quiet")]
    [InlineData("/scan \"[File]\"", @"C:\My Downloads\a.zip", "/scan \"C:\\My Downloads\\a.zip\"")]
    [InlineData("/scan \"[file]\"", @"C:\x.zip", "/scan \"C:\\x.zip\"")]
    [InlineData("--scan", @"C:\x y.zip", "--scan \"C:\\x y.zip\"")]
    [InlineData("", @"C:\x.zip", "\"C:\\x.zip\"")]
    [InlineData("-File [File]", @"C:\d\a&calc&.zip", "-File \"C:\\d\\a&calc&.zip\"")]
    [InlineData("[File]", "C:\\dir with space\\", "\"C:\\dir with space\\\\\"")]
    [InlineData("[File]", "C:\\a\"b.zip", "\"C:\\a\\\"b.zip\"")]
    public void AntivirusArguments(string template, string path, string expected) =>
        Assert.Equal(expected, Antivirus.Arguments(template, path));

    [Fact]
    public void AntivirusGetsThePathAsOneArgumentAndOnlyRealPrograms()
    {
        // Passed as a list: the path is one argument whatever it contains; nothing re-parses it.
        Assert.Equal(["-Scan", "-File", @"C:\d\a&calc&.zip"], Antivirus.ArgumentList("-Scan -File [File]", @"C:\d\a&calc&.zip"));
        Assert.Equal(["/p=C:\\x %y%.zip", "/q"], Antivirus.ArgumentList("\"/p=[File]\" /q", @"C:\x %y%.zip"));
        Assert.Equal(["--x", @"C:\a^b.zip"], Antivirus.ArgumentList("--x", @"C:\a^b.zip"));
        Assert.True(Antivirus.IsAllowedProgram(@"C:\Program Files\Windows Defender\MpCmdRun.exe"));
        Assert.True(Antivirus.IsAllowedProgram("\"C:\\av\\scan.COM\""));
        foreach (var bad in new[] { @"C:\av\scan.bat", @"C:\av\scan.cmd", @"C:\av\scan.ps1", @"C:\av\scan.vbs", @"C:\av\scan", "", null })
            Assert.False(Antivirus.IsAllowedProgram(bad));
    }

    // MARK: Updates

    sealed class FakeGitHub(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    static string Release(string tag, string more = "") =>
        $$"""{ "tag_name": "{{tag}}", "html_url": "https://github.com/abhinashgiri/haul/releases/tag/{{tag}}", "name": "Haul {{tag}}", "draft": false, "prerelease": false{{more}} }""";

    static async Task<UpdateInfo?> Check(string current, params string[] releases) =>
        await new UpdateChecker(new FakeGitHub(HttpStatusCode.OK, $"[{string.Join(",", releases)}]")).CheckAsync(current);

    [Fact]
    public async Task FindsANewerRelease()
    {
        var gh = new FakeGitHub(HttpStatusCode.OK, $"[{Release("windows-v0.3.1")}]");
        var update = await new UpdateChecker(gh).CheckAsync("0.2.0");
        Assert.Equal(new Version(0, 3, 1), update!.Version);
        Assert.Equal("https://github.com/abhinashgiri/haul/releases/tag/windows-v0.3.1", update.PageUrl);
        Assert.Equal(UpdateChecker.Releases, gh.Request!.RequestUri);
        Assert.Equal("Haul", gh.Request.Headers.UserAgent.ToString());
        Assert.Null(gh.Request.Headers.Authorization);

        Assert.Null(await Check("0.3.1", Release("windows-v0.3.1")));       // current
        Assert.Null(await Check("0.4.0+abc", Release("windows-v0.3.1")));   // newer than the release
        Assert.Null(await Check("0.1.0"));                                  // no releases
        foreach (var odd in new[] { "not json", "{}", "null", "[null, 1, \"x\", [], {}]", """[{ "tag_name": 5 }]""", Release("windows-v9.0.0") })
            Assert.Null(await new UpdateChecker(new FakeGitHub(HttpStatusCode.OK, odd)).CheckAsync("0.1.0"));
        Assert.Null(await new UpdateChecker(new FakeGitHub(HttpStatusCode.NotFound, """{"message":"Not Found"}""")).CheckAsync("0.1.0"));
    }

    [Fact]
    public async Task OnlyLooksAtWindowsReleases()
    {
        // GitHub's list on 2026-12-31: Haul for Mac 0.2.0 was "Latest" and offered to Windows users.
        string[] real = [Release("windows-v0.1.2"), Release("v0.2.0"), Release("v0.1.1"), Release("windows-v0.1.1"), Release("windows-v0.1.0"), Release("v0.1.0")];
        Assert.Null(await Check("0.1.2", real));
        var update = await Check("0.1.1", real);
        Assert.Equal("windows-v0.1.2", update!.Tag);
        Assert.Equal("https://github.com/abhinashgiri/haul/releases/tag/windows-v0.1.2", update.PageUrl);
        // Whatever Mac releases come next, under either name.
        Assert.Null(await Check("0.1.2", [Release("v9.0.0"), Release("mac-v9.0.0"), .. real]));
        Assert.Null(await Check("0.1.2", Release("v0.2.0")));
    }

    [Fact]
    public async Task TakesTheHighestFinishedVersion()
    {
        // Not the first in the list, and by number, not by text.
        Assert.Equal("windows-v0.10.0", (await Check("0.1.2", Release("windows-v0.9.1"), Release("windows-v0.10.0"), Release("windows-v0.2.0")))!.Tag);
        // Drafts and pre-releases don't count; the finished one behind them does.
        Assert.Equal("windows-v0.2.0", (await Check("0.1.2",
            """{ "tag_name": "windows-v0.5.0", "draft": true }""", """{ "tag_name": "windows-v0.4.0", "prerelease": true }""",
            Release("windows-v0.3.0-beta"), Release("windows-v0.2.0")))!.Tag);
    }

    [Fact]
    public async Task OnlyOpensHaulsOwnReleasePages()
    {
        foreach (var bad in new[] { "https://evil.test/x", "https://github.com/someone/else/releases/tag/v1.0", "https://github.com.evil.test/abhinashgiri/haul/releases/x",
                                    "http://github.com/abhinashgiri/haul/releases/tag/v1", "https://x@github.com/abhinashgiri/haul/releases/tag/v1",
                                    "https://github.com:8443/abhinashgiri/haul/releases/tag/v1", "https://github.com/abhinashgiri/haul/issues/1" })
        {
            Assert.False(UpdateChecker.IsReleasePage(bad), bad);
            Assert.Equal(UpdateChecker.ReleasesPage, (await Check("0.1.0", $$"""{ "tag_name": "windows-v1.0", "html_url": "{{bad}}" }"""))!.PageUrl);
        }
        Assert.Equal("https://github.com/abhinashgiri/haul/releases", UpdateChecker.ReleasesPage);
        Assert.True(UpdateChecker.IsReleasePage("https://github.com/abhinashgiri/haul/releases/tag/windows-v0.3.1"));
    }

    [Theory]
    [InlineData("windows-v1.2.3", "1.2.3")]
    [InlineData("Windows-V2.0", "2.0.0")]
    [InlineData("windows-v1.2.3-beta", null)]
    [InlineData("v2.0.0", null)]        // Haul for Mac
    [InlineData("1.4.2", null)]
    [InlineData("windows-1.4.2", null)]
    [InlineData("mac-v1.0", null)]
    [InlineData("latest", null)]
    public void ParsesReleaseTags(string tag, string? expected) =>
        Assert.Equal(expected is null ? null : Version.Parse(expected), UpdateChecker.ParseTag(tag));

    [Fact]
    public void WeeklyCheck()
    {
        Assert.True(UpdateChecker.IsDue(null, T0));
        Assert.False(UpdateChecker.IsDue(T0.AddDays(-6), T0));
        Assert.True(UpdateChecker.IsDue(T0.AddDays(-7), T0));
        Assert.True(UpdateChecker.IsDue(T0.AddDays(3), T0));   // clock went back
    }

    [Fact]
    public async Task CommandLineOpensTheDialogOrAddsSilently()
    {
        using var f = new AppFixture();
        int probes = 0;
        var actions = new AppActions(f.Store, f.Settings, (u, _, _) =>
        {
            probes++;
            return Task.FromResult(new RemoteInfo { OriginalUrl = u, FinalUrl = u, Size = 1234, AcceptsRanges = true, SuggestedFilename = "server.zip", MimeType = "application/zip" });
        });
        string folder = Path.Combine(f.Root, "cmd");

        // Without /n or /a: the Add dialog, prefilled with /f and /p; nothing probed or added.
        var r = await actions.FromCommandLineAsync(AppCommand.Parse(["/d", "https://x.test/a.zip", "/p", folder, "/f", "mine.zip"]));
        Assert.Equal(IncomingAction.ShowAddDialog, r.Action);
        Assert.Equal("mine.zip", r.Pending!.SuggestedName);
        Assert.Equal(folder, r.Pending.Folder);
        Assert.Equal(0, probes);
        Assert.Empty(f.Store.Items);

        // /n: added and started at once with the server's name.
        r = await actions.FromCommandLineAsync(AppCommand.Parse(["/d", "https://x.test/b.zip", "/p", folder, "/n"]));
        Assert.Equal(IncomingAction.Started, r.Action);
        Assert.Equal("server.zip", r.Item!.FileName);
        Assert.Equal(folder, r.Item.Folder);
        Assert.Equal(QueueSettings.MainId, r.Item.QueueId);
        Assert.NotEqual(DownloadState.Scheduled, r.Item.State);
        Assert.Equal(1, probes);

        // /a with /f: waits in the main queue, no probe needed.
        r = await actions.FromCommandLineAsync(AppCommand.Parse(["-d", "https://x.test/c.zip", "-f", "c.zip", "-a"]));
        Assert.Equal(DownloadState.Scheduled, r.Item!.State);
        Assert.Equal("c.zip", r.Item.FileName);
        Assert.Equal(1, probes);

        // Not a link: ignored with a reason.
        r = await actions.FromCommandLineAsync(AppCommand.Parse(["/d", "not a link", "/n"]));
        Assert.Equal(IncomingAction.Ignored, r.Action);
    }

    [Fact]
    public void PageLinksGetOnlyTheirOwnSitesCookies()
    {
        var request = new BridgeLinksRequest(
            [new("https://site.test/a.zip", " A "), new("https://cdn.other.test/b.zip", null), new("http://site.test/c.zip", null),
             new("https://site.test/a.zip#x", "again"), new("mailto:x@y.test", null), new("https://SITE.test/d.zip", null)],
            PageUrl: "https://site.test/page", PageTitle: "Page", Referrer: "https://site.test/page", Cookies: "sid=1", UserAgent: "UA/1");
        var (entries, texts, skipped) = PageLinks.Entries(request.Links.Select(l => (l.Url, l.Text)).ToList(), request.Referrer, request.CookiesFor, request.UserAgent);
        Assert.Equal(["https://site.test/a.zip", "https://cdn.other.test/b.zip", "http://site.test/c.zip", "https://site.test/d.zip"], entries.Select(e => e.Url));
        Assert.Equal(1, skipped);
        Assert.Equal("sid=1", entries[0].Cookies);
        Assert.Null(entries[1].Cookies);       // another site
        Assert.Null(entries[2].Cookies);       // same host, other scheme
        Assert.Equal("sid=1", entries[3].Cookies);
        Assert.All(entries, e => { Assert.Equal("UA/1", e.UserAgent); Assert.Equal("https://site.test/page", e.Referrer); });
        Assert.Equal("A", texts["https://site.test/a.zip"]);
        // Without a cookie function nothing gets cookies.
        Assert.All(PageLinks.Entries([("https://site.test/a.zip", null)], "https://site.test/").Entries, e => Assert.Null(e.Cookies));
    }

    [Fact]
    public void ZipTotalsDontOverflow()
    {
        ZipEntry E(long size, bool folder = false) => new("f", size, 0, null, folder, false);
        Assert.Equal(long.MaxValue, ZipSummary.UnpackedSize([E(long.MaxValue), E(long.MaxValue), E(5)]));
        Assert.Equal(15, ZipSummary.UnpackedSize([E(10), E(-7), E(5), E(1000, folder: true)]));
        Assert.Equal(Format.Bytes(0), ZipSummary.Size(-1));
    }
}
