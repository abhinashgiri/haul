using System.Collections.Concurrent;
using Haul.Core.App;

namespace Haul.Core.Tests;

/// <summary>The synchronization queue ("Keep this file up to date") with a fake clock and a fake server answer.</summary>
public class SyncTests
{
    /// <summary>A probe answering what the test sets, counting calls.</summary>
    sealed class FakeProbe
    {
        public volatile RemoteInfo? Answer;
        public volatile Exception? Error;
        public readonly ConcurrentQueue<Uri> Calls = new();

        public Task<RemoteInfo> Probe(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            Calls.Enqueue(url);
            if (Error is { } e) return Task.FromException<RemoteInfo>(e);
            return Task.FromResult(Answer! with { OriginalUrl = url, FinalUrl = url });
        }
    }

    static RemoteInfo Remote(string? etag = null, string? lastModified = null, long? size = 123, string? mime = "application/zip") => new()
    {
        OriginalUrl = new Uri("http://h.test/a.zip"), FinalUrl = new Uri("http://h.test/a.zip"), Size = size, AcceptsRanges = true,
        ETag = etag, LastModified = lastModified, SuggestedFilename = "a.zip", MimeType = mime,
    };

    static readonly DateTimeOffset Start = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);   // a Monday

    [Fact]
    public void CompareUsesETagThenDateThenSize()
    {
        var item = new DownloadItem { FileName = "a.zip", ETag = "\"v1\"", LastModified = "Mon, 14 Dec 2026 10:00:00 GMT", Size = 123 };
        Assert.Equal(SyncVerdict.Unchanged, SyncManager.Compare(item, Remote("\"v1\"", "Tue, 15 Dec 2026 10:00:00 GMT", 999)).Verdict);   // ETag wins
        Assert.Equal(SyncVerdict.Unchanged, SyncManager.Compare(item, Remote("W/\"v1\"")).Verdict);
        Assert.Equal(SyncVerdict.Changed, SyncManager.Compare(item, Remote("\"v2\"")).Verdict);

        var dated = new DownloadItem { FileName = "a.zip", LastModified = "Mon, 14 Dec 2026 10:00:00 GMT", Size = 123 };
        Assert.Equal(SyncVerdict.Unchanged, SyncManager.Compare(dated, Remote(lastModified: "Mon, 14 Dec 2026 10:00:00 GMT")).Verdict);
        Assert.Equal(SyncVerdict.Changed, SyncManager.Compare(dated, Remote(lastModified: "Mon, 14 Dec 2026 11:00:00 GMT")).Verdict);

        var bare = new DownloadItem { FileName = "a.zip", Size = 123 };
        Assert.Equal(SyncVerdict.Changed, SyncManager.Compare(bare, Remote(size: 124)).Verdict);
        var same = SyncManager.Compare(bare, Remote(size: 123));
        Assert.Equal(SyncVerdict.Unchanged, same.Verdict);
        Assert.Contains("only size changes", same.Result);
        Assert.Equal(SyncVerdict.Unknown, SyncManager.Compare(new DownloadItem { FileName = "a.zip" }, Remote(size: null)).Verdict);
        // No validators remembered yet (older item): the server's are learned, not treated as a change.
        Assert.Equal(SyncVerdict.Unchanged, SyncManager.Compare(bare, Remote("\"x\"")).Verdict);

        Assert.Equal(SyncVerdict.Failed, SyncManager.Compare(item, Remote("\"v1\"", mime: "text/html")).Verdict);   // a login page
        Assert.Equal(SyncVerdict.Changed, SyncManager.Compare(item, Remote("\"v1\""), fileExists: false).Verdict);
    }

    [Fact]
    public void DueByOwnIntervalSettingsIntervalOrSchedule()
    {
        var settings = new SyncSettings { IntervalMinutes = 60 };
        var item = new DownloadItem { Finished = Start, Sync = new SyncInfo() };
        Assert.False(SyncManager.IsDue(item, settings, Start.AddMinutes(59)));
        Assert.True(SyncManager.IsDue(item, settings, Start.AddMinutes(60)));
        Assert.Equal(Start.AddHours(1), SyncManager.NextCheck(item, settings, Start));

        item.Sync = new SyncInfo { IntervalMinutes = 15, LastChecked = Start.AddMinutes(30) };
        Assert.False(SyncManager.IsDue(item, settings, Start.AddMinutes(44)));
        Assert.True(SyncManager.IsDue(item, settings, Start.AddMinutes(45)));

        // Schedule: 03:00 on weekdays. Finished Monday 10:00 → next is Tuesday 03:00.
        settings = new SyncSettings { UseSchedule = true, Schedule = new QueueSchedule { Enabled = true, StartTime = new TimeOnly(3, 0), Days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday] } };
        item.Sync = new SyncInfo();
        Assert.False(SyncManager.IsDue(item, settings, Start.AddHours(16)));   // Tue 02:00
        Assert.True(SyncManager.IsDue(item, settings, Start.AddHours(17)));    // Tue 03:00
        Assert.True(SyncManager.IsDue(item, settings, Start.AddHours(30)));    // missed (PC was off): caught up once
        item.Sync = item.Sync with { LastChecked = Start.AddHours(30) };
        Assert.False(SyncManager.IsDue(item, settings, Start.AddHours(31)));
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 3, 0, 0, TimeSpan.Zero), SyncManager.NextCheck(item, settings, Start.AddHours(31)));
        // Friday after 03:00 → next is Monday (no weekend checks).
        item.Sync = item.Sync with { LastChecked = new DateTimeOffset(2026, 12, 18, 3, 0, 0, TimeSpan.Zero) };
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 3, 0, 0, TimeSpan.Zero), SyncManager.NextCheck(item, settings, new DateTimeOffset(2026, 12, 18, 4, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task ChangedFileIsDownloadedAgainAndReplacedWithBackup()
    {
        var clock = new FakeClock(Start);
        using var f = new AppFixture(s => { s.Sync.IntervalMinutes = 60; s.Sync.KeepBackup = true; }, clock);
        var probe = new FakeProbe { Answer = Remote("\"v1\"") };
        using var sync = new SyncManager(f.Store, f.Settings, probe.Probe, clock);
        var a = f.Add("http://h.test/a.zip", r => r.Sync = new SyncInfo());
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "a running");
        string path = f.Runner.Finish(a.Id, [1, 1, 1], Remote("\"v1\""));
        Wait.Until(() => f.State(a.Id) == DownloadState.Done, "a done");
        Assert.Equal("\"v1\"", f.Store.Get(a.Id)!.ETag);

        var synced = new List<DownloadItem>();
        var completed = new List<DownloadItem>();
        f.Store.Synchronized += (_, i) => synced.Add(i);
        f.Store.DownloadCompleted += (_, i) => completed.Add(i);

        await sync.TickAsync();
        Assert.Empty(probe.Calls);   // not due yet

        clock.Advance(TimeSpan.FromMinutes(61));
        await sync.TickAsync();
        Assert.Single(probe.Calls);
        var checkedItem = f.Store.Get(a.Id)!;
        Assert.Equal(DownloadState.Done, checkedItem.State);
        Assert.Equal("Up to date", checkedItem.Sync!.LastResult);
        Assert.Equal(clock.Now, checkedItem.Sync.LastChecked);
        await sync.TickAsync();
        Assert.Single(probe.Calls);   // checked just now: not again

        // The server's file changes.
        probe.Answer = Remote("\"v2\"", size: 5);
        clock.Advance(TimeSpan.FromMinutes(61));
        await sync.TickAsync();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "new version downloading");
        var update = f.Runner.Active(a.Id).Job.Item;
        Assert.Equal("a.zip" + DownloadStore.UpdateSuffix, update.FileName);   // the old file stays until it is complete
        Assert.EndsWith("-update", update.ResumeKey);
        Assert.Equal([1, 1, 1], File.ReadAllBytes(path));
        Assert.Equal(ReplaceMode.SyncUpdate, f.Store.Get(a.Id)!.Replace);
        await sync.TickAsync();
        Assert.Equal(2, probe.Calls.Count);   // busy updating: not checked

        f.Runner.Finish(a.Id, [2, 2, 2, 2, 2], Remote("\"v2\"", size: 5));
        Wait.Until(() => f.State(a.Id) == DownloadState.Done, "updated");
        var done = f.Store.Get(a.Id)!;
        Assert.Equal(path, done.SavedPath);
        Assert.Equal([2, 2, 2, 2, 2], File.ReadAllBytes(path));
        Assert.Equal([1, 1, 1], File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(path)!, "a (previous).zip")));
        Assert.False(File.Exists(path + DownloadStore.UpdateSuffix));
        Assert.Equal("\"v2\"", done.ETag);
        Assert.Null(done.Replace);
        Assert.Equal(clock.Now, done.Sync!.LastChanged);
        Wait.Until(() => synced.Count == 1, "synchronized event");
        Assert.Empty(completed);   // no "Download complete" box for a background update

        // Kept-in-sync items survive "Clear finished".
        f.Store.ClearCompleted();
        Assert.NotNull(f.Store.Get(a.Id));
    }

    [Fact]
    public async Task FailedChecksAndSwitchesAreReported()
    {
        var clock = new FakeClock(Start);
        using var f = new AppFixture(s => s.Sync.IntervalMinutes = 10, clock);
        var probe = new FakeProbe { Error = HaulException.BadStatus(404) };
        using var sync = new SyncManager(f.Store, f.Settings, probe.Probe, clock);
        var a = f.Add("http://h.test/a.zip");
        var video = f.Add("https://www.youtube.com/watch?v=x", r => { r.Kind = DownloadKind.Video; r.Sync = new SyncInfo(); });
        Assert.Null(video.Sync);   // videos can't be kept in sync
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "a running");
        f.Runner.Finish(a.Id, [1], Remote("\"v1\""));
        Wait.Until(() => f.State(a.Id) == DownloadState.Done, "a done");

        clock.Advance(TimeSpan.FromHours(1));
        await sync.TickAsync();
        Assert.Empty(probe.Calls);   // not marked yet

        f.Store.SetSync(a.Id, true, intervalMinutes: 30, keepBackup: false);
        Assert.Equal(30, f.Store.Get(a.Id)!.Sync!.IntervalMinutes);
        await sync.TickAsync();
        var failed = f.Store.Get(a.Id)!;
        Assert.True(failed.Sync!.LastCheckFailed);
        Assert.Contains("404", failed.Sync.LastResult);
        Assert.Equal(DownloadState.Done, failed.State);   // the file we have is still fine

        // Switched off in Settings: no checks; "Check now" still works.
        f.Settings.Update(s => s.Sync.Enabled = false);
        clock.Advance(TimeSpan.FromHours(1));
        await sync.TickAsync();
        Assert.Single(probe.Calls);
        probe.Error = null;
        probe.Answer = Remote("\"v1\"");
        Assert.Equal(SyncVerdict.Unchanged, await sync.CheckNowAsync(a.Id));
        Assert.False(f.Store.Get(a.Id)!.Sync!.LastCheckFailed);

        f.Store.SetSync(a.Id, false);
        Assert.Null(f.Store.Get(a.Id)!.Sync);
        Assert.Null(await sync.CheckNowAsync(a.Id));

        // Saved and loaded with the list.
        f.Store.SetSync(a.Id, true, intervalMinutes: 45);
        f.Store.SaveNow();
        using var again = f.NewStore();
        Assert.Equal(45, again.Get(a.Id)!.Sync!.IntervalMinutes);
        Assert.Equal("\"v1\"", again.Get(a.Id)!.ETag);
    }

    [Fact]
    public async Task UpdateThatFailsKeepsTheOldFileAndRetries()
    {
        var clock = new FakeClock(Start);
        using var f = new AppFixture(s => s.Sync.IntervalMinutes = 10, clock);
        var probe = new FakeProbe { Answer = Remote("\"v2\"") };
        using var sync = new SyncManager(f.Store, f.Settings, probe.Probe, clock);
        var a = f.Add("http://h.test/a.zip", r => r.Sync = new SyncInfo());
        f.Store.Start();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "a running");
        string path = f.Runner.Finish(a.Id, [1], Remote("\"v1\""));
        Wait.Until(() => f.State(a.Id) == DownloadState.Done, "a done");

        clock.Advance(TimeSpan.FromMinutes(11));
        await sync.TickAsync();
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "updating");
        f.Runner.Fail(a.Id);
        Wait.Until(() => f.State(a.Id) == DownloadState.Failed, "update failed");
        var failed = f.Store.Get(a.Id)!;
        Assert.Equal([1], File.ReadAllBytes(path));
        Assert.Equal(path, failed.SavedPath);
        Assert.Contains("downloading it failed", failed.Sync!.LastResult);

        f.Store.Retry(a.Id);
        Wait.Until(() => f.Runner.ActiveIds.Contains(a.Id), "retrying the update");
        Assert.Equal("a.zip" + DownloadStore.UpdateSuffix, f.Runner.Active(a.Id).Job.Item.FileName);
        f.Runner.Finish(a.Id, [9, 9], Remote("\"v2\""));
        Wait.Until(() => f.State(a.Id) == DownloadState.Done, "updated");
        Assert.Equal([9, 9], File.ReadAllBytes(path));
        Assert.False(File.Exists(Path.Combine(f.Downloads, "a (previous).zip")));   // no backup unless asked
    }

    [Fact]
    public async Task RealServerChangeIsNoticedAndDownloaded()
    {
        using var files = new TestFiles();
        string source = files.Make("data.bin", 600_000, 1);
        File.SetLastWriteTimeUtc(source, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        using var server = new RangeServer(files.Served, "--per-conn", "20M");
        var clock = new FakeClock(Start);
        var settings = new SettingsStore(Path.Combine(files.Root, "settings.json"));
        settings.Update(s => { s.DownloadFolder = files.Out; s.Sync.IntervalMinutes = 60; s.Sync.KeepBackup = true; });
        using var store = new DownloadStore(settings, new EngineRunner(), Path.Combine(files.Root, "downloads.json"), time: clock);
        using var sync = new SyncManager(store, settings, time: clock);
        var item = store.Add(new AddRequest { Url = server.Url("data.bin").AbsoluteUri, Sync = new SyncInfo() });
        store.Start();
        await Wait.UntilAsync(() => store.Get(item.Id)!.State is DownloadState.Done or DownloadState.Failed, "downloaded");
        var first = store.Get(item.Id)!;
        Assert.True(first.State == DownloadState.Done, first.Error);
        Assert.NotNull(first.ETag);
        Assert.True(first.Resumable);
        string saved = first.SavedPath!;
        string oldSha = TestFiles.Sha(saved);

        clock.Advance(TimeSpan.FromMinutes(61));
        await sync.TickAsync();
        Assert.Equal("Up to date", store.Get(item.Id)!.Sync!.LastResult);

        // New content and a new modification time: the server's ETag changes.
        files.Make("data.bin", 700_000, 2);
        File.SetLastWriteTimeUtc(source, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        clock.Advance(TimeSpan.FromMinutes(61));
        await sync.TickAsync();
        await Wait.UntilAsync(() => store.Get(item.Id) is { State: DownloadState.Done or DownloadState.Failed, Replace: null }, "updated", 60);
        var done = store.Get(item.Id)!;
        Assert.True(done.State == DownloadState.Done, done.Error);
        Assert.Equal(saved, done.SavedPath);
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.Equal(oldSha, TestFiles.Sha(Path.Combine(files.Out, "data (previous).bin")));
        Assert.NotEqual(first.ETag, done.ETag);
        Assert.Equal(700_000, done.Size);
        Assert.Empty(Directory.GetFiles(files.Out, "*.haul*"));
    }
}
