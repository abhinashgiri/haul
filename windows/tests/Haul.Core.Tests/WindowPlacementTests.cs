using Haul.Core.App;

namespace Haul.Core.Tests;

public class WindowPlacementTests
{
    // Typical laptops, work area in pixels (48 px taskbar at 100%).
    static readonly MonitorArea FullHd150 = new(new Box(0, 0, 1920, 1008), 1.5, true);
    static readonly MonitorArea Small100 = new(new Box(0, 0, 1366, 720), 1, true);
    static readonly MonitorArea Right4K = new(new Box(1920, 0, 3840, 2064), 2, false);

    [Fact]
    public void FittingWindowStaysWhereItIs()
    {
        var w = new Box(100, 50, 780, 600);
        Assert.Equal(w, WindowPlacement.Fit(w, Small100.Work));
    }

    [Theory]
    [InlineData(1366, 720, 1.0)]     // 1366x768 at 100%
    [InlineData(1366, 708, 1.25)]    // 1366x768 at 125%
    [InlineData(1920, 1008, 1.5)]    // 1920x1080 at 150%
    [InlineData(1024, 720, 1.0)]
    public void EveryWindowSizeFitsSmallScreens(double w, double h, double scale)
    {
        var area = new Box(0, 0, w / scale, h / scale);
        foreach (var (width, height) in new[] { (1100, 640), (820, 680), (780, 700), (620, 760), (680, 600), (620, 560) })
        {
            // Centred like WPF does it, before the screen's size is considered.
            var placed = new Box((area.Width - width) / 2, (area.Height - height) / 2, width, height);
            Assert.True(area.Contains(WindowPlacement.Fit(placed, area), 0.001), $"{width}x{height}");
        }
    }

    [Fact]
    public void WindowOffTheScreenMovesInAndTooBigShrinks()
    {
        var area = new Box(0, 40, 1000, 600);   // taskbar on top
        Assert.Equal(new Box(600, 440, 400, 200), WindowPlacement.Fit(new Box(5000, 5000, 400, 200), area));
        Assert.Equal(new Box(0, 40, 400, 200), WindowPlacement.Fit(new Box(-300, -300, 400, 200), area));
        Assert.Equal(area, WindowPlacement.Fit(new Box(-10, -10, 3000, 3000), area));
        // A monitor left of the primary has negative coordinates.
        Assert.Equal(new Box(-1280, 0, 1280, 700), WindowPlacement.Fit(new Box(-1500, -5, 1400, 700), new Box(-1280, 0, 1280, 720)));
    }

    [Fact]
    public void MinimumNeverExceedsTheScreen()
    {
        Assert.Equal(520, WindowPlacement.Minimum(520, 672));
        Assert.Equal(480, WindowPlacement.Minimum(520, 480));
        Assert.Equal(0, WindowPlacement.Minimum(520, -1));
    }

    [Fact]
    public void InvisibleBordersMayStickOut()
    {
        var area = new Box(0, 0, 1366, 720);
        var window = new Box(93, 0, 814, 607);
        var frame = new Box(100, 0, 800, 600);
        var usable = WindowPlacement.WithInvisibleBorders(area, window, frame, 1);
        Assert.Equal(Box.FromEdges(-7, 0, 1373, 727), usable);
        // No frame yet, or nonsense: the plain area.
        Assert.Equal(area, WindowPlacement.WithInvisibleBorders(area, window, default, 1));
        Assert.Equal(area, WindowPlacement.WithInvisibleBorders(area, window, new Box(400, 300, 10, 10), 1));
    }

    [Fact]
    public void SavedWindowOpensWhereItWas()
    {
        var saved = new WindowBounds { Left = 100, Top = 50, Width = 800, Height = 500 };
        var (box, monitor) = WindowPlacement.Restore(saved, 1.5, [FullHd150, Right4K])!.Value;
        Assert.Equal(new Box(150, 75, 1200, 750), box);
        Assert.True(monitor.Primary);
        // On the 200% monitor.
        saved = new WindowBounds { Left = 1000, Top = 100, Width = 900, Height = 600 };
        (box, monitor) = WindowPlacement.Restore(saved, 2, [FullHd150, Right4K])!.Value;
        Assert.Equal(new Box(2000, 200, 1800, 1200), box);
        Assert.False(monitor.Primary);
    }

    [Fact]
    public void SavedWindowOfAnUnpluggedMonitorComesBackCentred()
    {
        var saved = new WindowBounds { Left = 1000, Top = 100, Width = 800, Height = 500 };
        var (box, _) = WindowPlacement.Restore(saved, 2, [Small100])!.Value;
        Assert.Equal(new Box(283, 110, 800, 500), box);
    }

    [Fact]
    public void SavedWindowTooBigForThisScreenShrinks()
    {
        var saved = new WindowBounds { Left = 400, Top = 200, Width = 1600, Height = 900 };
        var (box, _) = WindowPlacement.Restore(saved, 1, [Small100])!.Value;
        Assert.Equal(Small100.Work, box);
    }

    [Fact]
    public void UnusableSavedBoundsAreIgnored()
    {
        Assert.Null(WindowPlacement.Restore(null, 1, [Small100]));
        Assert.Null(WindowPlacement.Restore(new WindowBounds { Width = 10, Height = 10 }, 1, [Small100]));
        Assert.Null(WindowPlacement.Restore(new WindowBounds { Left = double.NaN, Width = 900, Height = 600 }, 1, [Small100]));
        Assert.Null(WindowPlacement.Restore(new WindowBounds { Width = 900, Height = 600 }, 1, []));
    }

    [Fact]
    public void ColumnOrderKeepsHiddenColumnsInPlace()
    {
        string[] all = ["name", "size", "speed", "status", "added"];
        Assert.Equal(["status", "size", "name", "speed", "added"], WindowPlacement.MergeOrder(all, ["status", "name", "speed", "added"]));
        Assert.Equal(all, WindowPlacement.MergeOrder(all, all));
        Assert.Equal(["added", "name", "size", "speed", "status"], WindowPlacement.RestoreOrder(all, ["added", "gone", "added"]));
        Assert.Equal(all, WindowPlacement.RestoreOrder(all, null));
    }
}

/// <summary>Bugs found while testing every window of the Windows app.</summary>
public class AppCoreTestsWindowBugs
{
    [Fact]
    public void SettingsWindowKeepsWhatHaulSavedMeanwhile()
    {
        using var f = new AppFixture(s => { s.TempFolder = "/tmp/x"; s.TotalSpeedLimitKB = 0; });
        var opened = f.Settings.Current.Clone();
        var edited = f.Settings.Current.Clone();
        edited.MaxSimultaneous = 7;
        edited.TempFolder = null;
        edited.Skip.Extensions.Add("gif");
        // While the window is open: the tray's limiter, a recent folder, the extension's check-in, a learned server.
        var seen = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        f.Settings.Update(s =>
        {
            s.TotalSpeedLimitKB = 500;
            s.RememberFolder("Video", "/films");
            s.ExtensionLastSeen = seen;
            s.HostConnections["cdn.test"] = 6;
        });
        f.Settings.Apply(opened, edited);

        var saved = new SettingsStore(f.SettingsPath).Current;
        Assert.Equal(7, saved.MaxSimultaneous);
        Assert.Null(saved.TempFolder);
        Assert.Equal(["gif"], saved.Skip.Extensions);
        Assert.Equal(500, saved.TotalSpeedLimitKB);
        Assert.Equal(["/films"], saved.RecentFolders);
        Assert.Equal(seen, saved.ExtensionLastSeen);
        Assert.Equal(6, saved.HostConnections["CDN.test"]);
        Assert.Equal(500, f.Settings.Current.TotalSpeedLimitKB);
    }

    [Fact]
    public void OvernightScheduleStopsTheNextMorning()
    {
        // Friday 22:59; only Fridays, 23:00 to 07:00.
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 4, 22, 59, 0, TimeSpan.Zero));
        using var f = new AppFixture(s => s.MainQueue.Schedule = new QueueSchedule
            { Enabled = true, StartTime = new TimeOnly(23, 0), StopTime = new TimeOnly(7, 0), Days = [DayOfWeek.Friday] }, clock);
        using var scheduler = new QueueScheduler(f.Store, f.Settings, clock);
        var fired = new List<bool>();
        scheduler.Fired += (_, e) => fired.Add(e.Started);
        clock.Advance(TimeSpan.FromMinutes(2));   // Friday 23:01
        scheduler.Tick();
        Assert.Equal([true], fired);
        while (clock.Now < new DateTimeOffset(2026, 12, 11, 22, 0, 0, TimeSpan.Zero))   // almost a week on
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            scheduler.Tick();
            if (fired.Count == 2 && clock.Now.DayOfWeek == DayOfWeek.Saturday && clock.Now.Hour == 7) fired.Add(true);   // stopped at the right time
        }
        Assert.False(fired[1]);
        Assert.All(fired.Skip(2), Assert.True);
        Assert.True(fired.Count > 2, "stopped on Saturday at 07:00");
    }

    [Fact]
    public void RemovedQueuesDownloadsMoveToTheMainQueueAtOnce()
    {
        using var f = new AppFixture(s => s.Queues.Add(new QueueSettings { Id = "night", Name = "Night" }));
        var a = f.Add("http://h.test/a.zip", r => { r.QueueId = "night"; r.Start = false; });
        Assert.Equal("night", f.Store.Get(a.Id)!.QueueId);
        f.Settings.Update(s => s.Queues.RemoveAll(q => q.Id == "night"));
        Assert.Equal(QueueSettings.MainId, f.Store.Get(a.Id)!.QueueId);
        Assert.Equal(DownloadState.Scheduled, f.State(a.Id));
    }

    [Fact]
    public void PauseAllAlsoStopsDownloadsWaitingToRetry()
    {
        using var f = new AppFixture();
        f.Store.Start();
        var a = f.Add("http://h.test/a.zip");
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "running");
        f.Runner.Fail(a.Id, "connection lost", retryable: true);
        Wait.Until(() => f.Store.Get(a.Id)!.WaitingToRetry, "waiting to retry");
        f.Store.PauseAll();
        Assert.Equal(DownloadState.Paused, f.State(a.Id));
        Assert.Null(f.Store.Get(a.Id)!.RetryAt);
    }

    [Fact]
    public async Task DownloadPausedJustBeforeExitStaysPaused()
    {
        using var f = new AppFixture();
        f.Store.Start();
        var a = f.Add("http://h.test/a.zip");
        var b = f.Add("http://h.test/b.zip");
        Wait.Until(() => f.Runner.ActiveIds.Count() == 2, "running");
        f.Store.Pause(a.Id);
        await f.Store.PrepareForExitAsync();
        Assert.Equal(DownloadState.Paused, f.State(a.Id));
        Assert.Equal(DownloadState.Queued, f.State(b.Id));   // continues at the next start
    }

    [Theory]
    [InlineData(260, 610, 870, 610, 1000, 390)]   // filled the list: keeps filling it when the window grows
    [InlineData(260, 610, 870, 610, 800, 190)]    // and gives room when it shrinks
    [InlineData(260, 610, 870, 610, 600, 160)]    // never below its least
    [InlineData(160, 610, 600, 610, 870, 260)]    // and comes back from there
    [InlineData(260, 610, 870, 735, 870, 160)]    // another column is shown
    [InlineData(200, 610, 870, 610, 1000, 200)]   // the user left room at the edge: unchanged
    [InlineData(200, 610, 870, 610, 790, 180)]    // unless it doesn't fit any more
    [InlineData(500, 610, 870, 610, 1000, 500)]   // the user made it wider than the list: unchanged
    public void NameColumnTakesTheFreeRoom(double width, double othersBefore, double roomBefore, double others, double room, double expected) =>
        Assert.Equal(expected, WindowPlacement.FillColumn(width, othersBefore, roomBefore, others, room, 160));

    [Fact]
    public void BoxesInTheCornerDoNotCoverEachOther()
    {
        var area = new Box(0, 0, 1350, 704);
        var open = new List<Box>();
        for (int i = 0; i < 6; i++)
        {
            var place = WindowPlacement.Stack(520, 210, area, open, 8);
            Assert.True(area.Contains(place));
            Assert.All(open, o => Assert.Equal(0, o.Overlap(place)));
            open.Add(place);
        }
        Assert.Equal(new Box(830, 494, 520, 210), open[0]);
        Assert.Equal(new Box(830, 276, 520, 210), open[1]);
        // The screen is full: still inside, and not exactly on another one.
        var next = WindowPlacement.Stack(520, 210, area, open, 8);
        Assert.True(area.Contains(next));
        Assert.DoesNotContain(next, open);
        // A closed box leaves its place to the next one.
        var first = open[0];
        open.RemoveAt(0);
        Assert.Equal(first, WindowPlacement.Stack(520, 210, area, open, 8));
    }

    [Fact]
    public void UntouchedOldColumnsGetTheFittingLayoutOthersStay()
    {
        Dictionary<string, double> Old() => new()
        {
            ["name"] = 300, ["size"] = 85, ["progress"] = 190, ["speed"] = 90, ["eta"] = 75, ["status"] = 200, ["group"] = 120, ["sync"] = 110, ["added"] = 110,
        };
        AppSettings Load(Dictionary<string, double> widths)
        {
            string dir = Directory.CreateTempSubdirectory("haul-columns").FullName;
            try
            {
                string file = Path.Combine(dir, "settings.json");
                File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new { columnWidths = widths, hiddenColumns = Array.Empty<string>() }));
                return new SettingsStore(file).Current;
            }
            finally { Directory.Delete(dir, true); }
        }
        var untouched = Load(Old());
        Assert.Empty(untouched.ColumnWidths);
        Assert.Equal(["group", "sync", "added"], untouched.HiddenColumns);
        var changed = Old();
        changed["name"] = 350;
        var kept = Load(changed);
        Assert.Equal(350, kept.ColumnWidths["name"]);
        Assert.Equal(95, kept.ColumnWidths["eta"]);
        Assert.Empty(kept.HiddenColumns);
    }

    [Fact]
    public void AFolderIsTriedWithARealFileThatIsRemovedAgain()
    {
        string dir = Directory.CreateTempSubdirectory("haul-folder").FullName;
        try
        {
            string made = Path.Combine(dir, "new", "Téléchargements 1");
            Assert.True(FolderCheck.CanSaveIn("  " + made + " "));
            Assert.True(Directory.Exists(made));
            Assert.Empty(Directory.GetFileSystemEntries(made));
            string file = Path.Combine(dir, "a file");
            File.WriteAllText(file, "x");
            Assert.False(FolderCheck.CanSaveIn(file));
            Assert.False(FolderCheck.CanSaveIn("Downloads"));
            Assert.False(FolderCheck.CanSaveIn(" "));
            if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
            {
                // Exists, but nothing may be created in it.
                File.SetUnixFileMode(made, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                Assert.False(FolderCheck.CanSaveIn(made));
                File.SetUnixFileMode(made, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        finally { Directory.Delete(dir, true); }
    }
}
