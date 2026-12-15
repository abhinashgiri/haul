using Haul.Core.App;

namespace Haul.Core.Tests;

/// <summary>M7 queue extras: own queue slots, groups, redownload, overwrite, start-on-launch, temporary folder.</summary>
public class AppCoreTestsQueueExtras
{
    [Fact]
    public void QueuesWithTheirOwnLimitDontUseTheGlobalSlots()
    {
        using var f = new AppFixture(s =>
        {
            s.MaxSimultaneous = 1;
            s.Queues.Add(new QueueSettings { Id = "night", Name = "Night", MaxSimultaneous = 2 });
            s.Queues.Add(new QueueSettings { Id = "shared", Name = "Shared" });   // 0 = shares "files at a time"
        });
        var m1 = f.Add("http://h.test/m1.zip");
        var m2 = f.Add("http://h.test/m2.zip");
        var n1 = f.Add("http://h.test/n1.zip", r => r.QueueId = "night");
        var n2 = f.Add("http://h.test/n2.zip", r => r.QueueId = "night");
        var n3 = f.Add("http://h.test/n3.zip", r => r.QueueId = "night");
        var s1 = f.Add("http://h.test/s1.zip", r => r.QueueId = "shared");
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Count() == 3, "m1 + n1 + n2");
        Assert.Equal(new HashSet<Guid> { m1.Id, n1.Id, n2.Id }, f.Runner.ActiveIds.ToHashSet());
        Assert.Equal(DownloadState.Queued, f.State(m2.Id));
        Assert.Equal(DownloadState.Queued, f.State(n3.Id));
        Assert.Equal(DownloadState.Queued, f.State(s1.Id));

        f.Runner.Finish(n1.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(n3.Id), "n3 takes the night queue's free slot");
        Assert.Equal(DownloadState.Queued, f.State(m2.Id));
        f.Runner.Finish(m1.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(m2.Id), "the global slot goes to the oldest waiting one");
        Assert.Equal(DownloadState.Queued, f.State(s1.Id));   // shares the single global slot
        Assert.Equal(3, f.Store.RunningCount);   // n2, n3, m2
    }

    [Fact]
    public void StartQueueAlsoStartsPausedAndFailedOnes()
    {
        using var f = new AppFixture(s => { s.MaxSimultaneous = 5; s.Queues.Add(new QueueSettings { Id = "q", Name = "Q" }); });
        var a = f.Add("http://h.test/a.zip", r => r.QueueId = "q");
        var b = f.Add("http://h.test/b.zip", r => r.QueueId = "q");
        var c = f.Add("http://h.test/c.zip", r => { r.QueueId = "q"; r.Start = false; });
        var other = f.Add("http://h.test/o.zip", r => r.Start = false);
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Count() == 2, "a and b");
        f.Store.Pause(a.Id);
        f.Runner.Fail(b.Id);
        Wait.Until(() => f.State(b.Id) == DownloadState.Failed && f.State(a.Id) == DownloadState.Paused, "paused and failed");

        f.Store.StartQueue("q");
        Wait.Until(() => f.Runner.ActiveIds.ToHashSet().SetEquals([a.Id, b.Id, c.Id]), "whole queue running");
        Assert.Null(f.Store.Get(b.Id)!.Error);
        Assert.Equal(DownloadState.Scheduled, f.State(other.Id));   // other queues untouched
    }

    [Fact]
    public void PlaylistGroupsPauseAndResumeTogether()
    {
        using var f = new AppFixture(s => s.MaxSimultaneous = 5);
        var v1 = f.Add("https://www.youtube.com/watch?v=1", r => { r.Kind = DownloadKind.Video; r.GroupId = "pl"; r.GroupTitle = "My list"; });
        var v2 = f.Add("https://www.youtube.com/watch?v=2", r => { r.Kind = DownloadKind.Video; r.GroupId = "pl"; r.GroupTitle = "My list"; });
        var single = f.Add("http://h.test/a.zip");
        Assert.Equal("My list", v1.GroupTitle);
        Assert.Null(single.GroupId);
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Count() == 3, "all running");

        f.Store.PauseGroup("pl");
        Assert.Equal(DownloadState.Paused, f.State(v1.Id));
        Assert.Equal(DownloadState.Paused, f.State(v2.Id));
        Assert.Equal(DownloadState.Running, f.State(single.Id));

        f.Store.ResumeGroup("pl");
        Wait.Until(() => f.Runner.ActiveIds.Count() == 3, "group resumed");
    }

    [Fact]
    public void PausedDownloadsKeepTheirBarButNoActiveRanges()
    {
        using var f = new AppFixture();
        var a = f.Add("http://h.test/a.zip");
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "running");
        f.Runner.Active(a.Id).Job.Report(new RunnerUpdate
        {
            Received = 10, Total = 100, Connections = 2,
            Segments = [new SegmentSnapshot(0, 49, 5, true), new SegmentSnapshot(50, 99, 5, true)],
        });
        Wait.Until(() => f.Store.Get(a.Id)!.Segments?.Count == 2, "segments reported");
        f.Store.Pause(a.Id);
        var paused = f.Store.Get(a.Id)!;
        Assert.Equal(2, paused.Segments!.Count);
        Assert.All(paused.Segments, s => Assert.False(s.Active));
    }

    [Fact]
    public void RedownloadReplacesTheFinishedFileWhenComplete()
    {
        using var f = new AppFixture();
        // Events are raised outside the store's lock, after the state changes: count from the start, so the first
        // completion can't arrive late and be counted as the second.
        int completions = 0;
        f.Store.DownloadCompleted += (_, _) => Interlocked.Increment(ref completions);
        var a = f.Add("http://h.test/a.zip");
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "running");
        string path = f.Runner.Finish(a.Id, [1, 2, 3]);
        Wait.Until(() => f.State(a.Id) == DownloadState.Done && Volatile.Read(ref completions) == 1, "done");
        string key = f.Store.Get(a.Id)!.ResumeKey!;
        f.Store.Redownload(a.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "downloading again");
        var run = f.Runner.Active(a.Id).Job.Item;
        Assert.Equal("a.zip" + DownloadStore.UpdateSuffix, run.FileName);
        Assert.NotEqual(key + "-update", run.ResumeKey);   // a fresh start, nothing old reused
        Assert.Equal(ReplaceMode.Overwrite, f.Store.Get(a.Id)!.Replace);
        Assert.Equal(0, f.Store.Get(a.Id)!.Received);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(path));

        f.Runner.Finish(a.Id, [7, 7]);
        Wait.Until(() => f.State(a.Id) == DownloadState.Done, "done again");
        Assert.Equal(path, f.Store.Get(a.Id)!.SavedPath);
        Assert.Equal([7, 7], File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(f.Downloads));
        Wait.Until(() => Volatile.Read(ref completions) == 2, "completed once more");
        Thread.Sleep(50);
        Assert.Equal(2, Volatile.Read(ref completions));

        // Redownload of an unfinished one starts over with a new resume key.
        var b = f.Add("http://h.test/b.zip");
        Wait.Until(() => f.Runner.ActiveIds.Contains(b.Id), "b running");
        string bKey = f.Runner.Active(b.Id).Job.Item.ResumeKey!;
        f.Store.Redownload(b.Id);
        Wait.Until(() => f.Runner.Runs.Count(r => r.Job.Item.Id == b.Id) == 2 && f.Runner.ActiveIds.Contains(b.Id), "b restarted");
        var b2 = f.Runner.Active(b.Id).Job.Item;
        Assert.Equal("b.zip", b2.FileName);
        Assert.NotEqual(bKey, b2.ResumeKey);
        Wait.Until(() => f.Runner.Deleted.Contains(b.Id), "old partial data dropped");
    }

    [Fact]
    public void DuplicatesAreFoundAndOverwriteKeepsTheName()
    {
        using var f = new AppFixture(s => s.MaxSimultaneous = 1);
        Directory.CreateDirectory(f.Downloads);
        File.WriteAllBytes(Path.Combine(f.Downloads, "a.zip"), [1]);

        var check = f.Store.FindDuplicates("http://h.test/a.zip", f.Downloads, "a.zip");
        Assert.True(check.FileExists);
        Assert.Null(check.SameLink);

        var renamed = f.Add("http://h.test/a.zip");
        Assert.Equal("a (1).zip", renamed.FileName);
        check = f.Store.FindDuplicates("http://h.test/a.zip", f.Downloads, "a (1).zip");
        Assert.Equal(renamed.Id, check.SameLink?.Id);
        Assert.True(check.FileExists);   // an unfinished download has the name
        Assert.False(f.Store.FindDuplicates("http://h.test/new.zip", f.Downloads, null).Any);

        var over = f.Add("http://h.test/a.zip", r => r.Overwrite = true);
        Assert.Equal("a.zip", over.FileName);
        Assert.Equal(ReplaceMode.Overwrite, over.Replace);
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(renamed.Id), "first one runs");
        f.Runner.Finish(renamed.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(over.Id), "overwrite runs");
        Assert.Equal("a.zip" + DownloadStore.UpdateSuffix, f.Runner.Active(over.Id).Job.Item.FileName);
        f.Runner.Finish(over.Id, [5, 5, 5]);
        Wait.Until(() => f.State(over.Id) == DownloadState.Done, "overwritten");
        Assert.Equal([5, 5, 5], File.ReadAllBytes(Path.Combine(f.Downloads, "a.zip")));

        // Overwrite with no existing file is a normal download.
        var fresh = f.Add("http://h.test/z.zip", r => r.Overwrite = true);
        Assert.Null(fresh.Replace);
    }

    [Fact]
    public void WaitingDownloadsStayPausedWhenStartOnLaunchIsOff()
    {
        using var f = new AppFixture(s => s.MaxSimultaneous = 1);
        var a = f.Add("http://h.test/a.zip");
        var b = f.Add("http://h.test/b.zip");
        var later = f.Add("http://h.test/c.zip", r => r.Start = false);
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "a running");
        f.Store.SaveNow();
        f.Settings.Update(s => s.StartQueuedOnLaunch = false);

        using var next = f.NewStore(new FakeRunner());
        Assert.Equal(DownloadState.Paused, next.Get(a.Id)!.State);
        Assert.Equal(DownloadState.Paused, next.Get(b.Id)!.State);
        Assert.Equal(DownloadState.Scheduled, next.Get(later.Id)!.State);

        f.Settings.Update(s => s.StartQueuedOnLaunch = true);
        using var third = f.NewStore(new FakeRunner());
        Assert.Equal(DownloadState.Queued, third.Get(a.Id)!.State);
    }

    [Fact]
    public void TemporaryFolderAndDescriptionAreKeptOnTheItem()
    {
        using var f = new AppFixture();
        string temp = Path.Combine(f.Root, "Temp");
        f.Settings.Update(s => s.TempFolder = temp);
        var a = f.Add("http://h.test/a.zip");
        var v = f.Add("https://www.youtube.com/watch?v=1", r => r.Kind = DownloadKind.Video);
        Assert.Equal(temp, a.PartialFolder);
        Assert.Null(v.PartialFolder);   // videos keep their work folder next to the file
        f.Store.SetDescription(a.Id, "  for the build  ");
        Assert.Equal("for the build", f.Store.Get(a.Id)!.Description);
        f.Store.SetDescription(a.Id, " ");
        Assert.Null(f.Store.Get(a.Id)!.Description);
    }

    [Fact]
    public void NewSettingsRoundTripAndRepair()
    {
        using var f = new AppFixture();
        f.Settings.Update(s =>
        {
            s.Sync.IntervalMinutes = 0;
            s.Sync.Schedule = null!;
            s.Sounds = null!;
            s.ColumnWidths = null!;
            s.TempFolder = "  ";
            s.LastTotalSpeedLimitKB = -5;
            s.MainWindowBounds = new WindowBounds { Left = 10, Top = 20, Width = 900, Height = 500, Maximized = true };
        });
        var loaded = new SettingsStore(f.SettingsPath).Current;
        Assert.Equal(1, loaded.Sync.IntervalMinutes);
        Assert.NotNull(loaded.Sync.Schedule);
        Assert.Equal("default", new AppSettings().Sounds.Complete);
        Assert.NotNull(loaded.Sounds);
        Assert.NotNull(loaded.ColumnWidths);
        Assert.Null(loaded.TempFolder);
        Assert.Equal(1000, loaded.LastTotalSpeedLimitKB);
        Assert.Equal(900, loaded.MainWindowBounds!.Width);
        Assert.True(loaded.MainWindowBounds.Maximized);
    }
}
