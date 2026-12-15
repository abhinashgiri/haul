using Haul.Core.App;
using Haul.Core.Grabber;

namespace Haul.Core.Tests;

public class GrabberTestsProjects
{
    static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);   // 2026-12-14 is a Monday

    static GrabberProject Project(GrabberSchedule schedule, DateTimeOffset created, DateTimeOffset? lastRun = null) => new()
    {
        StartUrl = "https://x.test/",
        Schedule = schedule,
        Created = created,
        LastRun = lastRun,
    };

    [Fact]
    public void NoScheduleIsNeverDue()
    {
        var p = Project(new GrabberSchedule(), At(1, 0));
        Assert.Null(p.NextRun(Utc));
        Assert.False(p.IsDue(At(31, 0), Utc));
    }

    [Fact]
    public void DailyAtATime()
    {
        var p = Project(new GrabberSchedule { Kind = GrabberScheduleKind.Daily, Time = new TimeOnly(9, 0) }, At(14, 10));
        Assert.Equal(At(15, 9), p.NextRun(Utc));            // made after 9:00: first run tomorrow
        Assert.False(p.IsDue(At(15, 8, 59), Utc));
        Assert.True(p.IsDue(At(15, 9), Utc));
        p.LastRun = At(15, 9, 0);
        Assert.False(p.IsDue(At(15, 23), Utc));
        Assert.Equal(At(16, 9), p.NextRun(Utc));
        // The PC was off for days: one catch-up run, not one per missed day.
        Assert.True(p.IsDue(At(20, 12), Utc));
        p.LastRun = At(20, 12);
        Assert.Equal(At(21, 9), p.NextRun(Utc));
        // Made before 9:00: first run the same day.
        Assert.Equal(At(14, 9), Project(p.Schedule, At(14, 7)).NextRun(Utc));
    }

    [Fact]
    public void WeeklyOnChosenDays()
    {
        var s = new GrabberSchedule { Kind = GrabberScheduleKind.Weekly, Time = new TimeOnly(20, 30), Days = [DayOfWeek.Wednesday, DayOfWeek.Saturday] };
        var p = Project(s, At(14, 12));                       // Monday
        Assert.Equal(At(16, 20, 30), p.NextRun(Utc));        // Wednesday
        p.LastRun = At(16, 20, 31);
        Assert.Equal(At(19, 20, 30), p.NextRun(Utc));        // Saturday
        p.LastRun = At(19, 20, 30);
        Assert.Equal(At(23, 20, 30), p.NextRun(Utc));        // next Wednesday
        // No days ticked = every day.
        Assert.Equal(At(14, 20, 30), Project(new GrabberSchedule { Kind = GrabberScheduleKind.Weekly, Time = new TimeOnly(20, 30) }, At(14, 12)).NextRun(Utc));
    }

    [Fact]
    public void EveryNHours()
    {
        var p = Project(new GrabberSchedule { Kind = GrabberScheduleKind.EveryHours, Hours = 6 }, At(14, 0));
        Assert.Equal(At(14, 6), p.NextRun(Utc));
        p.LastRun = At(14, 7);
        Assert.False(p.IsDue(At(14, 12, 59), Utc));
        Assert.True(p.IsDue(At(14, 13), Utc));
        p.Schedule.Hours = 0;                                 // clamped to at least 1 hour
        Assert.Equal(At(14, 8), p.NextRun(Utc));
    }

    [Fact]
    public void ScheduleFollowsLocalTimeZone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Plus5", TimeSpan.FromHours(5), "Plus5", "Plus5");
        var p = Project(new GrabberSchedule { Kind = GrabberScheduleKind.Daily, Time = new TimeOnly(9, 0) }, At(14, 0));
        Assert.Equal(At(14, 4), p.NextRun(zone));             // 09:00 at UTC+5 = 04:00 UTC
    }

    [Fact]
    public void SaveListRenameDeleteAndJsonRoundTrip()
    {
        using var f = new AppFixture();
        var projects = new GrabberProjects(Path.Combine(f.Root, "Grabber projects"));
        Assert.Empty(projects.List());
        var p = new GrabberProject
        {
            Name = "Wallpapers",
            Folder = Path.Combine(f.Downloads, "Walls"),
            QueueId = "q-x",
            Category = "Images",
            StartDownloads = true,
            Schedule = new GrabberSchedule { Kind = GrabberScheduleKind.Weekly, Time = new TimeOnly(7, 15), Days = [DayOfWeek.Friday] },
            LastRun = At(3, 4),
            LastResult = "3 new added.",
            Seen = ["https://x.test/a.jpg"],
        };
        var options = new GrabberOptions
        {
            StartUrl = new Uri("https://x.test/gallery/"), Depth = 3, Scope = GrabberScope.SameFolder, ExternalPagesOneLevel = true,
            FilesFromOtherSites = false, Extensions = FileTypes.ParseList("png jpg"), MinSize = 1000, MaxSize = 5_000_000, LookUpSizes = true,
            Include = ["*/big/*"], Exclude = ["thumb"], MaxPages = 50, MaxFiles = 70, RespectRobots = false, Parallel = 2,
            PerHostDelay = TimeSpan.FromMilliseconds(500), Cookies = "secret=1",
        };
        p.SetOptions(options);
        projects.Save(p);
        Assert.DoesNotContain("secret", File.ReadAllText(Path.Combine(projects.Folder, p.Id + ".json")));
        Assert.Contains("\"Weekly\"", File.ReadAllText(Path.Combine(projects.Folder, p.Id + ".json")));

        var back = Assert.Single(projects.List());
        Assert.Equal("Wallpapers", back.Name);
        Assert.Equal(p.Folder, back.Folder);
        Assert.True(back.StartDownloads);
        Assert.Equal(GrabberScheduleKind.Weekly, back.Schedule.Kind);
        Assert.Equal(new TimeOnly(7, 15), back.Schedule.Time);
        Assert.Equal([DayOfWeek.Friday], back.Schedule.Days);
        Assert.Equal(At(3, 4), back.LastRun);
        Assert.Contains("https://x.test/a.jpg", back.Seen);
        var o = back.ToOptions();
        Assert.Equal(options with { Cookies = null, Extensions = o.Extensions, Include = o.Include, Exclude = o.Exclude }, o);
        Assert.True(o.Extensions.SetEquals(["png", "jpg"]));
        Assert.Equal(["*/big/*"], o.Include);
        Assert.Equal(["thumb"], o.Exclude);

        Assert.Equal("Walls 2", projects.Rename(p.Id, "  Walls 2 ")!.Name);
        Assert.Equal("Walls 2", projects.Get(p.Id)!.Name);
        File.WriteAllText(Path.Combine(projects.Folder, "broken.json"), "{ not json");
        Assert.Single(projects.List());                         // broken files are skipped
        Assert.True(projects.Delete(p.Id));
        Assert.False(projects.Delete(p.Id));
        Assert.Empty(projects.List());
    }

    [Fact]
    public void DefaultFolderFollowsHaulDataDir()
    {
        string? before = Environment.GetEnvironmentVariable("HAUL_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("HAUL_DATA_DIR", "/tmp/haul-data-test");
            Assert.Equal(Path.Combine("/tmp/haul-data-test", "Grabber projects"), new GrabberProjects().Folder);
        }
        finally { Environment.SetEnvironmentVariable("HAUL_DATA_DIR", before); }
    }

    [Fact]
    public async Task RunsAddOnlyNewFilesAndTickRunsDueProjects()
    {
        using var site = new SiteServer();
        using var f = new AppFixture(s => s.Queues.Add(new QueueSettings { Id = "q-grab", Name = "Grabbed" }));
        var clock = new FakeClock(At(14, 10));
        var projects = new GrabberProjects(Path.Combine(f.Root, "Grabber projects"), clock);
        var p = new GrabberProject
        {
            Name = "Test site zips",
            QueueId = "q-grab",
            Created = At(14, 9),
            Schedule = new GrabberSchedule { Kind = GrabberScheduleKind.EveryHours, Hours = 1 },
        };
        p.SetOptions(new GrabberOptions { StartUrl = site.Url(), Depth = 1, Extensions = FileTypes.ParseList("zip"), PerHostDelay = TimeSpan.Zero });
        projects.Save(p);

        // Already in the list before the first run: not added again, but remembered.
        f.Add(site.Url("files/a.zip").AbsoluteUri, b => b.Start = false);

        Assert.Empty(projects.DueProjects(At(14, 9, 59)));
        Assert.Single(projects.DueProjects(At(14, 10)));
        var runs = await projects.TickAsync(At(14, 10), f.Store);
        var first = Assert.Single(runs);
        Assert.Equal(3, first.Found);       // a.zip, open.zip, report.zip
        Assert.Equal(2, first.Added);
        var added = f.Store.Items.Where(i => i.QueueId == "q-grab").ToList();
        Assert.Equal(2, added.Count);
        Assert.All(added, i => Assert.Equal(DownloadState.Scheduled, i.State));   // waiting, as the project says
        Assert.Contains(added, i => i.FileName == "report.zip" && i.Referrer == site.Url().AbsoluteUri);

        var saved = projects.Get(p.Id)!;
        Assert.Equal(At(14, 10), saved.LastRun);
        Assert.Equal(3, saved.Seen.Count);
        Assert.Contains("2 new", saved.LastResult);
        Assert.Empty(projects.DueProjects(At(14, 10, 30)));

        // The user deletes the downloads; the next run still doesn't bring them back.
        foreach (var i in f.Store.Items) f.Store.Remove(i.Id);
        Wait.Until(() => f.Store.Items.Count == 0, "items removed");
        clock.Advance(TimeSpan.FromHours(1));
        var second = Assert.Single(await projects.TickAsync(At(14, 11), f.Store));
        Assert.Equal(0, second.Added);
        Assert.Empty(f.Store.Items);

        // A new file on the site would be added: simulate by forgetting one seen address.
        saved = projects.Get(p.Id)!;
        saved.Seen.Remove(site.Url("files/open.zip").AbsoluteUri);
        saved.StartDownloads = true;
        projects.Save(saved);
        var third = await projects.RunAsync(saved, f.Store);
        Assert.Equal(1, third.Added);
        Assert.Equal("open.zip", f.Store.Items.Single().FileName);
        Assert.NotEqual(DownloadState.Scheduled, f.Store.Items.Single().State);
    }

    static GrabberProject ZipProject(SiteServer site, string name, string? queue = null)
    {
        var p = new GrabberProject { Name = name, QueueId = queue };
        p.SetOptions(new GrabberOptions { StartUrl = site.Url(), Depth = 1, Extensions = FileTypes.ParseList("zip"), PerHostDelay = TimeSpan.Zero });
        return p;
    }

    [Fact]
    public async Task ChangesMadeDuringARunAreKeptAndDeletedProjectsStayDeleted()
    {
        using var site = new SiteServer("--delay", "0.4");
        using var f = new AppFixture();
        var projects = new GrabberProjects(Path.Combine(f.Root, "Grabber projects"));

        var p = ZipProject(site, "Before");
        p.Schedule = new GrabberSchedule { Kind = GrabberScheduleKind.EveryHours, Hours = 2 };
        projects.Save(p);
        var running = projects.RunAsync(p, f.Store);
        await Task.Delay(150);
        Assert.True(projects.IsRunning(p.Id));
        projects.Rename(p.Id, "After");
        projects.Update(p.Id, q => { q.Folder = Path.Combine(f.Downloads, "New"); q.Schedule.Hours = 5; });
        var run = await running;
        Assert.Equal(3, run.Added);
        var saved = projects.Get(p.Id)!;
        Assert.Equal("After", saved.Name);                                  // the rename survived the run
        Assert.Equal(Path.Combine(f.Downloads, "New"), saved.Folder);
        Assert.Equal(5, saved.Schedule.Hours);
        Assert.NotNull(saved.LastRun);                                     // and the run's results were merged in
        Assert.Equal(3, saved.Seen.Count);

        var gone = ZipProject(site, "Deleted while running");
        gone.Schedule = new GrabberSchedule { Kind = GrabberScheduleKind.EveryHours, Hours = 1 };
        projects.Save(gone);
        var running2 = projects.RunAsync(gone, f.Store);
        await Task.Delay(150);
        Assert.True(projects.Delete(gone.Id));
        await running2;
        Assert.Null(projects.Get(gone.Id));                                 // not written back, so its schedule stopped
        Assert.DoesNotContain(projects.List(), x => x.Id == gone.Id);
    }

    [Fact]
    public void SeenForgetsTheOldestAndKeepsItsOrderOnDisk()
    {
        var seen = new SeenAddresses();
        foreach (var u in new[] { "u1", "u2", "u3", "u4", "u5" }) seen.Add(u);
        Assert.False(seen.Add("u2"));                // already known: doesn't become newer
        seen.TrimTo(3);
        Assert.Equal(["u3", "u4", "u5"], seen);
        Assert.DoesNotContain("u1", seen);
        Assert.True(seen.Add("u1"));                 // forgotten, so new again, at the newest end
        seen.TrimTo(3);
        Assert.Equal(["u4", "u5", "u1"], seen);
        Assert.True(seen.Remove("u5"));
        Assert.Equal(["u4", "u1"], seen);

        using var f = new AppFixture();
        var projects = new GrabberProjects(Path.Combine(f.Root, "Grabber projects"));
        var p = new GrabberProject { StartUrl = "https://x.test/", Seen = ["z", "a", "m"] };
        projects.Save(p);
        Assert.Equal(["z", "a", "m"], projects.Get(p.Id)!.Seen);
    }

    [Fact]
    public async Task FilesWhoseAddFailedAreTriedAgain()
    {
        using var site = new SiteServer();
        using var f = new AppFixture();
        var projects = new GrabberProjects(Path.Combine(f.Root, "Grabber projects"));
        var p = ZipProject(site, "Flaky adds");
        projects.Save(p);
        f.Add(site.Url("files/a.zip").AbsoluteUri, b => b.Start = false);   // already in the list: counts as seen

        // open.zip fails to be added this time.
        projects.AddLinks = (store, links, options) => LinkLists.AddToStore(store, links.Where(l => !l.Url.Contains("open.zip")), options);
        var first = await projects.RunAsync(p, f.Store);
        Assert.Equal(1, first.Added);                                       // report.zip
        var seen = projects.Get(p.Id)!.Seen;
        Assert.Contains(site.Url("files/a.zip").AbsoluteUri, seen);
        Assert.DoesNotContain(seen, u => u.Contains("open.zip"));

        projects.AddLinks = LinkLists.AddToStore;
        var second = await projects.RunAsync(p, f.Store);
        Assert.Equal(1, second.Added);                                      // open.zip, now that adding works
        Assert.Contains(f.Store.Items, i => i.FileName == "open.zip");
        Assert.Equal(3, projects.Get(p.Id)!.Seen.Count);
    }

    [Fact]
    public async Task CancelledOrFailedRuns()
    {
        using var f = new AppFixture();
        var projects = new GrabberProjects(Path.Combine(f.Root, "Grabber projects"));
        var p = new GrabberProject { Name = "Dead site" };
        p.SetOptions(new GrabberOptions { StartUrl = new Uri("http://127.0.0.1:9/"), RequestTimeout = TimeSpan.FromSeconds(2) });
        projects.Save(p);
        var run = await projects.RunAsync(p, f.Store);
        Assert.Equal(0, run.Added);
        Assert.NotNull(projects.Get(p.Id)!.LastRun);           // recorded, so it isn't retried every tick

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var q = new GrabberProject { Name = "Cancelled" };
        q.SetOptions(new GrabberOptions { StartUrl = new Uri("http://127.0.0.1:9/") });
        projects.Save(q);
        var cancelled = await projects.RunAsync(q, f.Store, cts.Token);
        Assert.True(cancelled.Cancelled);
        Assert.Null(projects.Get(q.Id)!.LastRun);
        Assert.Empty(f.Store.Items);
    }
}
