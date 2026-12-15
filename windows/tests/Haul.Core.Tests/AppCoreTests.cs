using System.Text.Json;
using Haul.Core.App;

namespace Haul.Core.Tests;

/// <summary>The app's queue, settings, scheduler and link handling, with a fake runner (no network).</summary>
public class AppCoreTests
{
    static DownloadState S(AppFixture f, DownloadItem i) => f.State(i.Id);

    // MARK: Queue

    [Fact]
    public void QueueRespectsMaxSimultaneous()
    {
        using var f = new AppFixture(s => s.MaxSimultaneous = 2);
        var items = Enumerable.Range(1, 5).Select(n => f.Add($"http://a{n}.test/f{n}.zip")).ToList();
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Count() == 2, "two running");
        Assert.Equal(new HashSet<Guid> { items[0].Id, items[1].Id }, f.Runner.ActiveIds.ToHashSet());   // oldest first
        Assert.Equal(DownloadState.Queued, S(f, items[2]));

        f.Runner.Finish(items[0].Id);
        Wait.Until(() => S(f, items[0]) == DownloadState.Done && f.Runner.ActiveIds.Contains(items[2].Id), "third starts after first ends");
        Assert.Equal(2, f.Store.RunningCount);

        // More slots in Settings start more at once.
        f.Settings.Update(s => s.MaxSimultaneous = 4);
        Wait.Until(() => f.Runner.ActiveIds.Count() == 4, "four running");
    }

    [Fact]
    public void PerServerCapHoldsBackFilesFromAFullServer()
    {
        using var f = new AppFixture(s => { s.MaxSimultaneous = 3; s.MaxConnectionsPerServer = 1; });
        var a1 = f.Add("http://one.test/a1.zip");
        var a2 = f.Add("http://one.test/a2.zip");
        var b1 = f.Add("http://two.test/b1.zip");
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Count() == 2, "a1 and b1 running");
        Assert.Equal(DownloadState.Running, S(f, a1));
        Assert.Equal(DownloadState.Running, S(f, b1));
        Assert.Equal(DownloadState.Queued, S(f, a2));

        f.Runner.Finish(a1.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(a2.Id), "a2 starts when a1 ends");
        Assert.Equal(1, f.Store.Gate.MaxPerHost);

        // Lifting the cap lets everything from the server run.
        var a3 = f.Add("http://one.test/a3.zip");
        Assert.Equal(DownloadState.Queued, S(f, a3));
        f.Settings.Update(s => s.MaxConnectionsPerServer = 0);
        Wait.Until(() => f.Runner.ActiveIds.Contains(a3.Id), "a3 starts once the cap is lifted");
    }

    [Fact]
    public void PauseResumeAndStartNow()
    {
        using var f = new AppFixture(s => s.MaxSimultaneous = 1);
        var a = f.Add("http://h.test/a.zip");
        var b = f.Add("http://h.test/b.zip");
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "a running");
        var firstRun = f.Runner.Active(a.Id);

        f.Store.Pause(a.Id);
        Assert.Equal(DownloadState.Paused, S(f, a));
        Assert.True(firstRun.Stopped);
        Wait.Until(() => f.Runner.ActiveIds.Contains(b.Id), "b takes the slot");
        Assert.Equal(DownloadState.Paused, S(f, a));   // the runner's "Paused" doesn't turn it into a failure

        f.Store.Resume(a.Id);
        Assert.Equal(DownloadState.Queued, S(f, a));
        f.Store.StartNow(a.Id);   // ignores "files at a time"
        Wait.Until(() => f.Runner.ActiveIds.Count() == 2, "a forced to start alongside b");

        f.Runner.Fail(a.Id);
        Wait.Until(() => S(f, a) == DownloadState.Failed, "a failed");
        Assert.Contains("404", f.Store.Get(a.Id)!.Error);
        f.Store.Retry(a.Id);
        Assert.Null(f.Store.Get(a.Id)!.Error);
        f.Runner.Finish(b.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "a retried");
    }

    [Fact]
    public void PrioritiesAndOrder()
    {
        using var f = new AppFixture(s => s.MaxSimultaneous = 1);
        f.Store.Start();
        var first = f.Add("http://h.test/first.zip");
        Wait.Until(() => f.Runner.ActiveIds.Contains(first.Id), "first running");
        var b = f.Add("http://h.test/b.zip");
        var c = f.Add("http://h.test/c.zip");
        var urgent = f.Add("http://h.test/urgent.zip", r => r.Priority = DownloadPriority.High);

        f.Runner.Finish(first.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(urgent.Id), "high priority goes next");

        f.Store.MoveUp(c.Id);   // c before b now
        var order = f.Store.Items.Where(i => i.State == DownloadState.Queued).Select(i => i.Id).ToList();
        Assert.Equal([c.Id, b.Id], order);
        f.Runner.Finish(urgent.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(c.Id), "c goes before b after moving up");

        f.Store.MoveDown(b.Id);   // already last of the unfinished ones: nothing happens
        f.Store.SetPriority(b.Id, DownloadPriority.Low);
        Assert.Equal(DownloadPriority.Low, f.Store.Get(b.Id)!.Priority);
    }

    [Fact]
    public void NamedQueuesHaveTheirOwnLimitAndStartStop()
    {
        using var f = new AppFixture(s =>
        {
            s.MaxSimultaneous = 5;
            s.Queues.Add(new QueueSettings { Id = "night", Name = "Night", MaxSimultaneous = 1 });
        });
        var n1 = f.Add("http://h.test/n1.zip", r => r.QueueId = "night");
        var n2 = f.Add("http://h.test/n2.zip", r => r.QueueId = "night");
        var later = f.Add("http://h.test/later.zip", r => { r.QueueId = "night"; r.Start = false; });
        var main = f.Add("http://h.test/main.zip");
        var unknownQueue = f.Add("http://h.test/x.zip", r => r.QueueId = "nope");
        Assert.Equal(QueueSettings.MainId, unknownQueue.QueueId);
        Assert.Equal(DownloadState.Scheduled, later.State);
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Count() == 3, "n1, main, x");
        Assert.Equal(DownloadState.Queued, S(f, n2));   // night queue holds one at a time

        f.Store.StopQueue("night");
        Assert.Equal(DownloadState.Scheduled, S(f, n1));
        Assert.Equal(DownloadState.Scheduled, S(f, n2));
        Assert.Equal(DownloadState.Running, S(f, main));
        Wait.Until(() => !f.Runner.ActiveIds.Contains(n1.Id), "n1 stopped");
        Assert.Equal(DownloadState.Scheduled, S(f, n1));

        f.Store.StartQueue("night");
        Wait.Until(() => f.Runner.ActiveIds.Contains(n1.Id), "n1 restarts with its queue");
        Assert.Equal(DownloadState.Queued, S(f, n2));
        Assert.Equal(DownloadState.Queued, S(f, later));

        f.Store.MoveToQueue(main.Id, "night");
        Assert.Equal("night", f.Store.Get(main.Id)!.QueueId);
    }

    [Fact]
    public void RemoveDeletesPartialDataAndRefreshKeepsTheResumeKey()
    {
        using var f = new AppFixture();
        var a = f.Add("http://h.test/a.zip");
        var b = f.Add("http://h.test/b.zip", r => r.Start = false);
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "a running");
        string key = f.Runner.Active(a.Id).Job.Item.ResumeKey!;
        Assert.StartsWith("haul-", key);

        f.Store.RefreshAddress(a.Id, "http://mirror.test/a.zip?token=new");
        Wait.Until(() => f.Runner.Runs.Count(r => r.Job.Item.Id == a.Id) == 2 && f.Runner.ActiveIds.Contains(a.Id), "restarted from the new link");
        var second = f.Runner.Active(a.Id).Job.Item;
        Assert.Equal("http://mirror.test/a.zip?token=new", second.Url);
        Assert.Equal(key, second.ResumeKey);
        Assert.Equal("a.zip", second.FileName);
        Assert.Throws<ArgumentException>(() => f.Store.RefreshAddress(a.Id, "gopher://x/a.zip"));

        var removed = new List<DownloadItem>();
        f.Store.ItemRemoved += (_, i) => removed.Add(i);
        f.Store.Remove(a.Id);
        f.Store.Remove(b.Id);
        Wait.Until(() => f.Runner.Deleted.Contains(a.Id) && f.Runner.Deleted.Contains(b.Id), "partial files deleted");
        Assert.Equal(2, removed.Count);
        Assert.Empty(f.Store.Items);
    }

    // MARK: Limits

    [Fact]
    public void LiveLimitChangesReachRunningDownloads()
    {
        using var f = new AppFixture(s => { s.SpeedLimitKB = 500; s.TotalSpeedLimitKB = 0; s.Connections = 6; s.AdaptiveConnections = false; });
        var a = f.Add("http://h.test/a.zip");
        var b = f.Add("http://h.test/b.zip", r => r.SpeedLimitKB = 0);   // own setting: no limit
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Count() == 2, "both running");
        var ja = f.Runner.Active(a.Id).Job;
        var jb = f.Runner.Active(b.Id).Job;
        Assert.Equal(6, ja.Connections);
        Assert.False(ja.Adaptive);
        Assert.Equal(500_000, ja.Limiters[0].BytesPerSecond);
        Assert.Equal(0, jb.Limiters[0].BytesPerSecond);
        Assert.Same(ja.Limiters[1], jb.Limiters[1]);   // one total limiter shared by all

        f.Settings.Update(s => { s.SpeedLimitKB = 2000; s.TotalSpeedLimitKB = 3000; });
        Assert.Equal(2_000_000, ja.Limiters[0].BytesPerSecond);
        Assert.Equal(0, jb.Limiters[0].BytesPerSecond);   // its own override wins
        Assert.Equal(3_000_000, ja.Limiters[1].BytesPerSecond);

        f.Store.SetLimits(a.Id, null, 100);
        Assert.Equal(100_000, ja.Limiters[0].BytesPerSecond);
        f.Settings.Update(s => s.TotalSpeedLimitKB = 0);
        Assert.Equal(0, f.Store.TotalSpeedLimit);
    }

    [Fact]
    public void ProgressEventsAreThrottled()
    {
        using var f = new AppFixture();
        var a = f.Add("http://h.test/a.zip");
        int changes = 0;
        f.Store.ItemChanged += (_, i) => { if (i.Id == a.Id) Interlocked.Increment(ref changes); };
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "running");
        var job = f.Runner.Active(a.Id).Job;
        int before = changes;
        var segments = new[] { new SegmentSnapshot(0, 999, 10, true), new SegmentSnapshot(1000, 1999, 5, true) };
        for (int n = 1; n <= 500; n++)
            job.Report(new RunnerUpdate { Received = n, Total = 2000, BytesPerSecond = 1e6, Connections = 2, Segments = segments });
        int during = changes - before;
        Assert.InRange(during, 1, 5);
        var now = f.Store.Get(a.Id)!;
        Assert.Equal(500, now.Received);   // the item itself is always current
        Assert.Equal(2, now.Segments!.Count);
        Assert.Equal(2, now.Connections);
        Assert.True(f.Store.TotalSpeed > 0);
    }

    // MARK: When done

    [Fact]
    public void WhenDoneFiresOnceWhenTheQueueEmpties()
    {
        using var f = new AppFixture(s => { s.WhenDone = WhenDoneAction.Shutdown; s.MaxSimultaneous = 1; });
        int allDone = 0;
        f.Store.AllDone += (_, _) => Interlocked.Increment(ref allDone);
        var a = f.Add("http://h.test/a.zip");
        var b = f.Add("http://h.test/b.zip");
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "a running");
        f.Runner.Finish(a.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(b.Id), "b running");
        Assert.Empty(f.System.WhenDone);
        f.Runner.Finish(b.Id);
        Wait.Until(() => allDone == 1, "all done");
        Thread.Sleep(100);
        Assert.Equal([WhenDoneAction.Shutdown], f.System.WhenDone.ToArray());
        Assert.Equal(1, allDone);
        Assert.Equal([true, false], f.System.Awake.ToArray());
        Assert.Equal(2, f.System.Scanned.Count);   // antivirus asked about both files

        // Pausing the last download is not "done".
        var c = f.Add("http://h.test/c.zip");
        Wait.Until(() => f.Runner.ActiveIds.Contains(c.Id), "c running");
        f.Store.Pause(c.Id);
        Wait.Until(() => f.Store.RunningCount == 0, "c stopped");
        Thread.Sleep(100);
        Assert.Single(f.System.WhenDone);
        Assert.Equal(1, allDone);
    }

    // MARK: Persistence

    [Fact]
    public void PersistenceRoundTripAndRunningBecomesQueued()
    {
        using var f = new AppFixture();
        var a = f.Store.Add(new AddRequest
        {
            Url = "http://h.test/files/a%20b.zip", Referrer = "https://page.test/", Cookies = "k=v", UserAgent = "UA",
            ConnectionLimit = 4, SpeedLimitKB = 250, Priority = DownloadPriority.High,
        });
        var v = f.Store.Add(new AddRequest { Url = "https://www.youtube.com/watch?v=x", Kind = DownloadKind.Video, QualityId = "720p", Start = false });
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "a running");
        f.Runner.Active(a.Id).Job.Report(new RunnerUpdate { Received = 400, Total = 1000, Segments = [new SegmentSnapshot(0, 999, 400, true)] });
        f.Store.SaveNow();

        using var reopened = f.NewStore(new FakeRunner());
        var items = reopened.Items;
        Assert.Equal(2, items.Count);
        var ra = items.Single(i => i.Id == a.Id);
        Assert.Equal(DownloadState.Queued, ra.State);   // was running when Haul closed
        Assert.Equal("a b.zip", ra.FileName);
        Assert.Equal("https://page.test/", ra.Referrer);
        Assert.Equal("k=v", ra.Cookies);
        Assert.Equal(4, ra.ConnectionLimit);
        Assert.Equal(250, ra.SpeedLimitKB);
        Assert.Equal(DownloadPriority.High, ra.Priority);
        Assert.Equal(400, ra.Received);
        Assert.Equal(1000, ra.Size);
        Assert.Equal(a.ResumeKey, ra.ResumeKey);
        Assert.Single(ra.Segments!);
        Assert.Equal(0, ra.BytesPerSecond);
        var rv = items.Single(i => i.Id == v.Id);
        Assert.Equal(DownloadKind.Video, rv.Kind);
        Assert.Equal(DownloadState.Scheduled, rv.State);
        Assert.Equal("720p", rv.QualityId);
        Assert.Equal("Video", rv.Category);

        string json = File.ReadAllText(f.ListPath);
        Assert.Contains("\"state\": \"Running\"", json);   // saved as it was; load turned it into Queued
        Assert.Contains("\"kind\": \"Video\"", json);
        Assert.DoesNotContain(".tmp", string.Join(",", Directory.GetFiles(f.Root)));
    }

    [Fact]
    public void ChangesAreSavedByThemselves()
    {
        using var f = new AppFixture();
        f.Add("http://h.test/a.zip", r => r.Start = false);
        Wait.Until(() => File.Exists(f.ListPath) && File.ReadAllText(f.ListPath).Contains("a.zip"), "debounced save");
    }

    [Fact]
    public void CorruptDownloadListIsKeptAsideNotLost()
    {
        using var f = new AppFixture();
        f.Store.Dispose();
        File.WriteAllText(f.ListPath, "{ not json");
        using var store = f.NewStore();
        Assert.Empty(store.Items);
        Assert.NotNull(store.CorruptBackupPath);
        Assert.Equal("{ not json", File.ReadAllText(store.CorruptBackupPath!));
    }

    [Fact]
    public void CorruptSettingsAreBackedUpAndDefaultsUsed()
    {
        string dir = Path.Combine(Path.GetTempPath(), "haul-settings-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{\"maxSimultaneous\": \"lots\", ");
            var store = new SettingsStore(path);
            Assert.Equal(3, store.Current.MaxSimultaneous);
            Assert.NotNull(store.CorruptBackupPath);
            Assert.True(File.Exists(store.CorruptBackupPath));
            Assert.True(File.Exists(path));   // fresh defaults written

            // Unknown fields ignored, missing ones keep defaults, bad values repaired.
            File.WriteAllText(path, """{ "maxSimultaneous": 0, "connections": 16, "someFutureSetting": [1,2], "queues": null, "whenDone": "Hibernate" }""");
            store = new SettingsStore(path);
            Assert.Null(store.CorruptBackupPath);
            var s = store.Current;
            Assert.Equal(1, s.MaxSimultaneous);
            Assert.Equal(16, s.Connections);
            Assert.True(s.AdaptiveConnections);
            Assert.Equal("1080", s.DefaultQuality);
            Assert.True(s.AskBeforeBrowserDownloads);
            Assert.Equal(WhenDoneAction.Hibernate, s.WhenDone);
            Assert.Equal(QueueSettings.MainId, s.MainQueue.Id);
            Assert.Contains(s.Categories, c => c.Name == "Programs");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void SettingsRoundTripAndChangedEvent()
    {
        using var f = new AppFixture();
        int changed = 0;
        f.Settings.Changed += (_, _) => changed++;
        f.Settings.Update(s =>
        {
            s.Queues.Add(new QueueSettings
            {
                Id = "night", Name = "Night",
                Schedule = new QueueSchedule { Enabled = true, StartTime = new TimeOnly(1, 30), StopTime = new TimeOnly(7, 0), Days = [DayOfWeek.Saturday, DayOfWeek.Sunday] },
            });
            s.Skip.SiteExceptions.Add("example.com");
            s.HostConnections["cdn.test"] = 4;
            s.StartWithWindows = true;
        });
        Assert.Equal(1, changed);
        var again = new SettingsStore(f.SettingsPath).Current;
        var night = again.Queue("night")!;
        Assert.Equal(new TimeOnly(1, 30), night.Schedule.StartTime);
        Assert.Equal(new TimeOnly(7, 0), night.Schedule.StopTime);
        Assert.Equal([DayOfWeek.Saturday, DayOfWeek.Sunday], night.Schedule.Days);
        Assert.Equal(["example.com"], again.Skip.SiteExceptions);
        Assert.Equal(4, again.HostConnections["CDN.test"]);
        Assert.True(again.StartWithWindows);
        Assert.Equal(f.Downloads, again.DownloadFolder);
        var clone = again.Clone();
        clone.MaxSimultaneous = 9;
        Assert.NotEqual(9, again.MaxSimultaneous);
    }

    // MARK: Folders and names

    [Fact]
    public void CategoryRouting()
    {
        using var f = new AppFixture(s => s.SortIntoFolders = true);
        string custom = Path.Combine(f.Root, "MyMusic");
        f.Settings.Update(s => s.Category("Music")!.Folder = custom);
        var exe = f.Add("http://h.test/setup.EXE", r => r.Start = false);
        var doc = f.Add("http://h.test/report.pdf?x=1", r => r.Start = false);
        var odd = f.Add("http://h.test/thing.qqq", r => r.Start = false);
        var song = f.Add("http://h.test/song.mp3", r => r.Start = false);
        var audio = f.Add("https://youtu.be/abc", r => { r.Kind = DownloadKind.Video; r.QualityId = "audio-mp3"; r.Start = false; });
        var video = f.Add("https://youtu.be/abc", r => { r.Kind = DownloadKind.Video; r.QualityId = "1080p"; r.Start = false; });
        Assert.Equal(("Programs", Path.Combine(f.Downloads, "Programs")), (exe.Category, exe.Folder));
        Assert.Equal(("Documents", Path.Combine(f.Downloads, "Documents")), (doc.Category, doc.Folder));
        Assert.Equal("report.pdf", doc.FileName);
        Assert.Equal(("Other", Path.Combine(f.Downloads, "Other")), (odd.Category, odd.Folder));
        Assert.Equal(("Music", custom), (song.Category, song.Folder));
        Assert.Equal(("Music", custom), (audio.Category, audio.Folder));
        Assert.Equal(("Video", Path.Combine(f.Downloads, "Video")), (video.Category, video.Folder));

        f.Settings.Update(s => s.SortIntoFolders = false);
        var flat = f.Add("http://h.test/setup2.exe", r => r.Start = false);
        Assert.Equal(f.Downloads, flat.Folder);
        string chosen = Path.Combine(f.Root, "chosen");
        Assert.Equal(chosen, f.Store.Add(new AddRequest { Url = "http://h.test/z.zip", Folder = chosen, Start = false }).Folder);
    }

    [Fact]
    public void DuplicateNamesGetANumber()
    {
        using var f = new AppFixture();
        Directory.CreateDirectory(f.Downloads);
        File.WriteAllText(Path.Combine(f.Downloads, "exists.zip"), "x");
        var a = f.Add("http://h.test/file.zip", r => r.Start = false);
        var b = f.Add("http://other.test/file.zip", r => r.Start = false);
        var c = f.Add("http://h.test/x", r => { r.FileName = "FILE.zip"; r.Start = false; });
        var d = f.Add("http://h.test/exists.zip", r => r.Start = false);
        var e = f.Add("http://h.test/x", r => { r.FileName = "bad:name?.txt"; r.Start = false; });
        var g = f.Add("http://h.test/", r => r.Start = false);
        Assert.Equal("file.zip", a.FileName);
        Assert.Equal("file (1).zip", b.FileName);
        Assert.Equal("FILE (2).zip", c.FileName);
        Assert.Equal("exists (1).zip", d.FileName);
        Assert.Equal("bad_name_.txt", e.FileName);
        Assert.Equal("h.test", g.FileName);
        Assert.Throws<ArgumentException>(() => f.Store.Add(new AddRequest { Url = "file:///etc/passwd" }));

        // A finished download no longer holds its name (but its file does).
        f.Store.Remove(a.Id);
        Assert.Equal("file.zip", f.Add("http://h.test/file.zip", r => r.Start = false).FileName);
    }

    [Fact]
    public void FinishedDownloadRecordsFileAndHostMemory()
    {
        using var f = new AppFixture();
        int completed = 0;
        f.Store.DownloadCompleted += (_, _) => completed++;
        var a = f.Add("http://cdn.test/a.zip");
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "running");
        var run = f.Runner.Active(a.Id);
        string path = Path.Combine(f.Downloads, "a.zip");
        Directory.CreateDirectory(f.Downloads);
        File.WriteAllBytes(path, new byte[77]);
        run.Result.SetResult(new DownloadResult(path, BestConnections: 5));
        Wait.Until(() => S(f, a) == DownloadState.Done, "done");
        var done = f.Store.Get(a.Id)!;
        Assert.Equal(path, done.SavedPath);
        Assert.Equal(77, done.Size);
        Assert.Equal(77, done.Received);
        Assert.NotNull(done.Finished);
        Assert.Equal(1.0, done.Fraction);
        Wait.Until(() => f.Settings.Current.HostConnections.GetValueOrDefault("cdn.test") == 5, "host memory");
        Wait.Until(() => completed == 1, "completed event");

        var b = f.Add("http://cdn.test/b.zip");
        Wait.Until(() => f.Runner.ActiveIds.Contains(b.Id), "b running");
        Assert.Equal(5, f.Runner.Active(b.Id).Job.RememberedConnections(new Uri("http://cdn.test/b.zip")));

        f.Store.Remove(a.Id, deleteFile: true);
        Wait.Until(() => !File.Exists(path), "finished file deleted on request");
        f.Store.ClearCompleted();
    }

    // MARK: Scheduler

    [Fact]
    public void SchedulerStartsAndStopsQueuesOnChosenDays()
    {
        // 2026-12-14 is a Monday.
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 14, 1, 58, 0, TimeSpan.Zero));
        using var f = new AppFixture(s =>
        {
            s.MaxSimultaneous = 5;
            s.MainQueue.Schedule = new QueueSchedule
            {
                Enabled = true, StartTime = new TimeOnly(2, 0), StopTime = new TimeOnly(6, 0),
                Days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday],
            };
        }, clock);
        var a = f.Add("http://h.test/a.zip", r => r.Start = false);
        var b = f.Add("http://h.test/b.zip", r => r.Start = false);
        f.Store.Start();
        using var scheduler = new QueueScheduler(f.Store, f.Settings, clock);
        var fired = new List<(string, bool)>();
        scheduler.Fired += (_, e) => fired.Add(e);

        clock.Advance(TimeSpan.FromMinutes(1));   // 01:59
        scheduler.Tick();
        Assert.Equal(DownloadState.Scheduled, S(f, a));

        clock.Advance(TimeSpan.FromMinutes(2));   // 02:01
        scheduler.Tick();
        Wait.Until(() => f.Runner.ActiveIds.Count() == 2, "queue started at 02:00");
        scheduler.Tick();   // same time again: nothing new
        Assert.Single(fired);

        clock.Advance(TimeSpan.FromHours(4));     // 06:01
        scheduler.Tick();
        Assert.Equal(DownloadState.Scheduled, S(f, a));
        Assert.Equal(DownloadState.Scheduled, S(f, b));
        Wait.Until(() => f.Store.RunningCount == 0, "queue stopped at 06:00");
        Assert.Equal([(QueueSettings.MainId, true), (QueueSettings.MainId, false)], fired);

        // Saturday 02:01: not a chosen day.
        clock.Now = new DateTimeOffset(2026, 12, 19, 1, 59, 0, TimeSpan.Zero);
        scheduler.Tick();
        clock.Advance(TimeSpan.FromMinutes(2));
        scheduler.Tick();
        Assert.Equal(DownloadState.Scheduled, S(f, a));

        // Slept through Monday's start (woke at 05:00): too late, don't start.
        clock.Now = new DateTimeOffset(2026, 12, 21, 1, 0, 0, TimeSpan.Zero);
        scheduler.Tick();
        clock.Now = new DateTimeOffset(2026, 12, 21, 5, 0, 0, TimeSpan.Zero);
        scheduler.Tick();
        Assert.Equal(DownloadState.Scheduled, S(f, a));

        var next = QueueScheduler.NextStart(f.Settings.Current.MainQueue.Schedule, new DateTimeOffset(2026, 12, 18, 3, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 2, 0, 0, TimeSpan.Zero), next);   // Friday after 02:00 → Monday
    }

    // MARK: Links

    [Theory]
    [InlineData("https://example.com/file.zip", true)]
    [InlineData("  https://example.com/a/b/Setup.EXE \n", true)]
    [InlineData("http://example.com/movie.mkv?sig=abc", true)]
    [InlineData("https://www.youtube.com/watch?v=aqz-KE-bpKQ", true)]
    [InlineData("https://youtu.be/aqz-KE-bpKQ", true)]
    [InlineData("https://m.vimeo.com/123", true)]
    [InlineData("https://example.com/page.html", false)]
    [InlineData("https://example.com/", false)]
    [InlineData("https://notyoutube.com/watch?v=x", false)]
    [InlineData("ftp://example.com/file.zip", true)]
    [InlineData("gopher://example.com/file.zip", false)]
    [InlineData("file.zip", false)]
    [InlineData("see https://example.com/file.zip", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ClipboardDetection(string? text, bool offered) =>
        Assert.Equal(offered, LinkDetection.DownloadableLink(text) is not null);

    [Fact]
    public void ClipboardWatcherOffersEachLinkOnceAndHonoursSettings()
    {
        using var f = new AppFixture();
        var watcher = new ClipboardWatcher(f.Settings);
        Assert.NotNull(watcher.Check("https://example.com/a.zip"));
        Assert.Null(watcher.Check("https://example.com/a.zip"));
        Assert.NotNull(watcher.Check("https://example.com/b.zip"));
        f.Settings.Update(s => s.Skip.SiteExceptions.Add("skip.test"));
        Assert.Null(watcher.Check("https://cdn.skip.test/c.zip"));
        f.Settings.Update(s => s.WatchClipboard = false);
        Assert.Null(watcher.Check("https://example.com/d.zip"));
    }

    [Theory]
    [InlineData("haul://add?url=https%3A%2F%2Fexample.com%2Fa%20b.zip", "https://example.com/a%20b.zip")]
    [InlineData("haul://add/?url=http://example.com/x.iso&filename=My%20File.iso", "http://example.com/x.iso")]
    [InlineData("HAUL:add?url=https%3A%2F%2Fyoutu.be%2Fabc", "https://youtu.be/abc")]
    [InlineData("haul://add?url=ftp%3A%2F%2Fexample.com%2Fa.zip", "ftp://example.com/a.zip")]
    [InlineData("haul://add?url=gopher%3A%2F%2Fexample.com%2Fa.zip", null)]
    [InlineData("haul://remove?url=https%3A%2F%2Fexample.com%2Fa.zip", null)]
    [InlineData("haul://add", null)]
    [InlineData("https://example.com/a.zip", null)]
    public void HaulUrlParsing(string text, string? expected) =>
        Assert.Equal(expected, HaulUrl.Parse(text)?.Url);

    [Fact]
    public void HaulUrlCarriesTheFileNameAndRoundTrips()
    {
        var link = HaulUrl.Parse("haul://add/?url=http://example.com/x.iso&filename=My%20File.iso&referrer=https%3A%2F%2Fp.test%2F")!;
        Assert.Equal("My File.iso", link.Filename);
        Assert.Equal("https://p.test/", link.Referrer);
        Assert.Equal("https://e.test/a?b=1&c=2", HaulUrl.Parse(HaulUrl.Build("https://e.test/a?b=1&c=2"))!.Url);
    }

    [Fact]
    public void SkipRules()
    {
        var rules = new SkipRules { MinSizeKB = 100, Extensions = ["jpg", ".GIF"], SiteExceptions = ["intranet.test", "*.bank.test"] };
        Assert.True(LinkDetection.IsSkipped(new Uri("https://x.test/a.jpg"), rules));
        Assert.True(LinkDetection.IsSkipped(new Uri("https://x.test/a.gif"), rules));
        Assert.True(LinkDetection.IsSkipped(new Uri("https://x.test/dl"), rules, fileName: "photo.JPG"));
        Assert.False(LinkDetection.IsSkipped(new Uri("https://x.test/a.zip"), rules));
        Assert.True(LinkDetection.IsSkipped(new Uri("https://intranet.test/a.zip"), rules));
        Assert.True(LinkDetection.IsSkipped(new Uri("https://files.intranet.test/a.zip"), rules));
        Assert.True(LinkDetection.IsSkipped(new Uri("https://www.bank.test/a.zip"), rules));
        Assert.False(LinkDetection.IsSkipped(new Uri("https://notintranet.test/a.zip"), rules));
        Assert.True(LinkDetection.IsTooSmall(99_999, rules));
        Assert.False(LinkDetection.IsTooSmall(100_000, rules));
        Assert.False(LinkDetection.IsTooSmall(null, rules));
        Assert.False(LinkDetection.IsTooSmall(10, new SkipRules()));
    }

    static RemoteInfo Info(string url, long? size = 5_000_000, string name = "server-name.zip", string mime = "application/zip") => new()
    {
        OriginalUrl = new Uri(url), FinalUrl = new Uri(url), Size = size, AcceptsRanges = true, SuggestedFilename = name, MimeType = mime,
    };

    [Fact]
    public async Task BrowserLinksStartDirectlyOrOpenTheDialog()
    {
        using var f = new AppFixture();
        var probed = new List<(Uri, IReadOnlyDictionary<string, string>)>();
        RemoteInfo next = Info("https://dl.test/get?id=1");
        var actions = new AppActions(f.Store, f.Settings, (u, h, _) => { probed.Add((u, h)); return Task.FromResult(next); });

        // Ask-before is on by default: dialog, no probe.
        var r = await actions.ReceivedFromBrowserAsync(new IncomingLink("https://dl.test/get?id=1", Filename: "x.zip", Referrer: "https://page.test/"));
        Assert.Equal(IncomingAction.ShowAddDialog, r.Action);
        Assert.True(r.Pending!.FromBrowser);
        Assert.Equal("x.zip", r.Pending.SuggestedName);
        Assert.Empty(probed);

        // Direct: probes, takes the server's name, keeps cookies/referrer/user agent.
        r = await actions.ReceivedFromBrowserAsync(new IncomingLink("https://dl.test/get?id=1", Referrer: "https://page.test/", Cookies: "s=1", UserAgent: "UA", Direct: true));
        Assert.Equal(IncomingAction.Started, r.Action);
        Assert.Equal("server-name.zip", r.Item!.FileName);
        Assert.Equal("s=1", r.Item.Cookies);
        Assert.Equal("s=1", probed.Single().Item2["Cookie"]);
        Assert.Equal("https://page.test/", probed.Single().Item2["Referer"]);

        // Ask-before off: browser's own file name wins.
        f.Settings.Update(s => s.AskBeforeBrowserDownloads = false);
        r = await actions.ReceivedFromBrowserAsync(new IncomingLink("https://dl.test/get?id=1", Filename: "From Browser.zip"));
        Assert.Equal("From Browser.zip", r.Item!.FileName);

        // Video pages always go to the dialog (quality picker).
        r = await actions.ReceivedFromBrowserAsync(new IncomingLink("https://www.youtube.com/watch?v=abc", Direct: true));
        Assert.Equal(IncomingAction.ShowAddDialog, r.Action);
        Assert.True(r.Pending!.IsVideoPage);
        Assert.True((await actions.ReceivedFromBrowserAsync(new IncomingLink("https://www.youtube.com/playlist?list=PL1"))).Pending!.IsPlaylist);

        // A web page instead of a file: dialog.
        next = Info("https://dl.test/page", mime: "text/html");
        Assert.Equal(IncomingAction.ShowAddDialog, (await actions.ReceivedFromBrowserAsync(new IncomingLink("https://dl.test/page"))).Action);

        // Skip rules never drop a browser link (the browser already cancelled it): they send it to the dialog.
        f.Settings.Update(s => { s.Skip.MinSizeKB = 10_000; s.Skip.Extensions.Add("iso"); s.Skip.SiteExceptions.Add("skip.test"); });
        next = Info("https://dl.test/small.zip");
        r = await actions.ReceivedFromBrowserAsync(new IncomingLink("https://dl.test/small.zip"));
        Assert.Equal(IncomingAction.ShowAddDialog, r.Action);
        Assert.Contains("smaller", r.Reason);
        Assert.NotNull(r.Pending!.Probed);
        r = await actions.ReceivedFromBrowserAsync(new IncomingLink("https://skip.test/a.zip"));
        Assert.Equal(IncomingAction.ShowAddDialog, r.Action);
        Assert.Contains("skip", r.Reason);
        next = Info("https://dl.test/get", size: 50_000_000, name: "disk.iso");
        Assert.Equal(IncomingAction.ShowAddDialog, (await actions.ReceivedFromBrowserAsync(new IncomingLink("https://dl.test/get"))).Action);

        // Probe failure: dialog (it shows the error and lets the user retry).
        var failing = new AppActions(f.Store, f.Settings, (_, _, _) => throw HaulException.BadStatus(403));
        Assert.Equal(IncomingAction.ShowAddDialog, (await failing.ReceivedFromBrowserAsync(new IncomingLink("https://dl.test/x.zip"))).Action);

        Assert.Equal(IncomingAction.Ignored, (await actions.ReceivedFromBrowserAsync(new IncomingLink("javascript:alert(1)"))).Action);
        Assert.Equal(IncomingAction.ShowAddDialog, actions.OpenHaulUrl("haul://add?url=https%3A%2F%2Fe.test%2Fa.zip").Action);
        Assert.Equal(IncomingAction.Ignored, actions.OpenHaulUrl("haul://nothing").Action);
        Assert.Equal(IncomingAction.ShowAddDialog, actions.LinkDropped(" https://e.test/a.zip ").Action);
        Assert.Equal(2, f.Store.Items.Count);   // only the two that started directly
    }

    [Fact]
    public void ItemJsonUsesReadableNames()
    {
        var item = new DownloadItem { Url = "http://h.test/a", State = DownloadState.Paused, BytesPerSecond = 5 };
        var json = JsonSerializer.Serialize(new DownloadsFile { Items = [item] }, AppJson.Default.DownloadsFile);
        Assert.Contains("\"state\": \"Paused\"", json);
        Assert.DoesNotContain("bytesPerSecond", json);
    }
}
