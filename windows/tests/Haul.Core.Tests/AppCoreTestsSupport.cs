using System.Collections.Concurrent;
using System.Diagnostics;
using Haul.Core.App;

namespace Haul.Core.Tests;

/// <summary>A runner whose downloads finish, fail or stop when the test says so.</summary>
public sealed class FakeRunner : IDownloadRunner
{
    public sealed class Run
    {
        public required DownloadJob Job;
        public required CancellationToken Stop;
        public readonly TaskCompletionSource<DownloadResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Stopped => Stop.IsCancellationRequested;
    }

    public readonly ConcurrentQueue<Run> Runs = new();
    public readonly ConcurrentBag<Guid> Deleted = [];

    public Task<DownloadResult> RunAsync(DownloadJob job, CancellationToken stop)
    {
        var run = new Run { Job = job, Stop = stop };
        stop.Register(() => run.Result.TrySetException(HaulException.Paused()));
        Runs.Enqueue(run);
        return run.Result.Task;
    }

    public void DeletePartialFiles(DownloadItem item) => Deleted.Add(item.Id);

    /// <summary>The latest run of an item that hasn't ended.</summary>
    public Run Active(Guid id) =>
        Runs.LastOrDefault(r => r.Job.Item.Id == id && !r.Result.Task.IsCompleted) ?? throw new Xunit.Sdk.XunitException($"{id} is not running");

    public IEnumerable<Guid> ActiveIds => Runs.Where(r => !r.Result.Task.IsCompleted).Select(r => r.Job.Item.Id);

    /// <summary>Writes a small file where the download goes and reports success.</summary>
    public void Finish(Guid id) => Finish(id, new byte[123]);

    /// <summary>Writes these bytes where the download goes and reports success (with what the "server" said).</summary>
    public string Finish(Guid id, byte[] content, RemoteInfo? remote = null)
    {
        var run = Active(id);
        var item = run.Job.Item;
        Directory.CreateDirectory(item.Folder);
        string path = Path.Combine(item.Folder, item.FileName ?? $"{item.Id:N}.mp4");
        File.WriteAllBytes(path, content);
        run.Result.TrySetResult(new DownloadResult(path, Remote: remote));
        return path;
    }

    /// <summary>Like the video pipeline, which picks its own (free) name: writes at <paramref name="path"/> and reports success.</summary>
    public void FinishAt(Guid id, string path, byte[] content)
    {
        var run = Active(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        run.Result.TrySetResult(new DownloadResult(path));
    }

    /// <summary>Fails the run. Not <paramref name="retryable"/> (default): a permanent error, so no automatic retry.</summary>
    public void Fail(Guid id, string message = "The server answered with HTTP 404 (not found).", bool retryable = false) =>
        Active(id).Result.TrySetException(retryable ? HaulException.Network(message) : new InvalidOperationException(message));
}

public sealed class FakeSystem : ISystemActions
{
    public readonly ConcurrentQueue<WhenDoneAction> WhenDone = new();
    public readonly ConcurrentQueue<WhenDoneRequest> WhenDoneRequests = new();
    public readonly ConcurrentQueue<bool> Awake = new();
    public readonly ConcurrentQueue<string> Scanned = new();
    public void KeepAwake(bool on) => Awake.Enqueue(on);
    public void PerformWhenDone(WhenDoneRequest request) { WhenDoneRequests.Enqueue(request); WhenDone.Enqueue(request.Action); }
    public void ScanFile(string path, string sourceUrl, string? referrer) => Scanned.Enqueue(path);
    public bool RecycleFile(string path) { File.Delete(path); return true; }
}

/// <summary>A clock the test moves by hand. Local time = UTC so days and hours are predictable.</summary>
public sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>A temp data folder with a settings store, a fake runner and a store.</summary>
public sealed class AppFixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "haul-app-" + Guid.NewGuid().ToString("N")[..8]);
    public string Downloads => Path.Combine(Root, "Downloads");
    public string SettingsPath => Path.Combine(Root, "settings.json");
    public string ListPath => Path.Combine(Root, "downloads.json");
    public SettingsStore Settings { get; }
    public FakeRunner Runner { get; } = new();
    public FakeSystem System { get; } = new();
    public DownloadStore Store { get; private set; }
    public TimeProvider Time { get; }

    public AppFixture(Action<AppSettings>? configure = null, TimeProvider? time = null)
    {
        Directory.CreateDirectory(Root);
        Time = time ?? TimeProvider.System;
        Settings = new SettingsStore(SettingsPath);
        Settings.Update(s =>
        {
            s.DownloadFolder = Downloads;
            configure?.Invoke(s);
        });
        Store = NewStore();
    }

    /// <summary>Passwords from links (shared by every store this fixture makes, like Credential Manager).</summary>
    public Haul.Core.Net.InMemorySecretStore Secrets { get; } = new();

    public DownloadStore NewStore(IDownloadRunner? runner = null) =>
        new(Settings, runner ?? Runner, ListPath, System, Time, secrets: Secrets) { SaveDelay = TimeSpan.FromMilliseconds(50) };

    public DownloadItem Add(string url, Action<AddRequestBuilder>? build = null)
    {
        var b = new AddRequestBuilder { Url = url };
        build?.Invoke(b);
        return Store.Add(b.Build());
    }

    public DownloadState State(Guid id) => Store.Get(id)!.State;

    public void Dispose()
    {
        Store.Dispose();
        try { Directory.Delete(Root, recursive: true); } catch (Exception) { }
    }
}

public sealed class AddRequestBuilder
{
    public required string Url;
    public string? QueueId;
    public DownloadPriority Priority = DownloadPriority.Normal;
    public bool Start = true;
    public string? FileName;
    public int? SpeedLimitKB;
    public DownloadKind Kind = DownloadKind.File;
    public string? QualityId;
    public string? GroupId;
    public string? GroupTitle;
    public SyncInfo? Sync;
    public bool Overwrite;
    public string? Folder;
    public AddRequest Build() => new()
    {
        Url = Url, QueueId = QueueId, Priority = Priority, Start = Start, FileName = FileName,
        SpeedLimitKB = SpeedLimitKB, Kind = Kind, QualityId = QualityId, GroupId = GroupId, GroupTitle = GroupTitle,
        Sync = Sync, Overwrite = Overwrite, Folder = Folder,
    };
}

public static class Wait
{
    /// <summary>Polls until the condition holds (the store works on background threads).</summary>
    public static void Until(Func<bool> condition, string what, double seconds = 5)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed.TotalSeconds > seconds) throw new Xunit.Sdk.XunitException($"timed out waiting for: {what}");
            Thread.Sleep(10);
        }
    }

    public static async Task UntilAsync(Func<bool> condition, string what, double seconds = 30)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed.TotalSeconds > seconds) throw new Xunit.Sdk.XunitException($"timed out waiting for: {what}");
            await Task.Delay(20);
        }
    }
}
