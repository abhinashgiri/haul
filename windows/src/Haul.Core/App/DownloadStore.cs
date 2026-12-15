using System.Text.Json;

namespace Haul.Core.App;

/// <summary>
/// The download list and queue: adds, pauses, resumes, orders and starts downloads, keeps them within
/// "files at a time", per-queue limits and the per-server connection cap, applies speed limits live, and saves
/// everything to <c>downloads.json</c>. Port of the Mac app's DownloadStore.swift, plus named queues, priorities
/// and IDM's extras.
///
/// Thread-safe. Events fire on whatever thread caused them (never while the store's lock is held); the UI
/// marshals them to its own thread. Items handed out are copies.
/// </summary>
public sealed class DownloadStore : IDisposable
{
    sealed class Job
    {
        public required CancellationTokenSource Cts;
        public required SpeedLimiter Limiter;
        public required DownloadItem Item;   // the live item, kept for cleanup after removal
        public bool Removed;
        public bool DeleteFile;
        public long LastEmit;
        public Task? Task;
    }

    readonly object _lock = new();
    readonly object _saveLock = new();
    readonly SettingsStore _settings;
    readonly IDownloadRunner _runner;
    readonly ISystemActions? _system;
    readonly TimeProvider _time;
    readonly List<DownloadItem> _items = [];
    readonly Dictionary<Guid, Job> _jobs = [];
    readonly SpeedLimiter _totalLimiter = new();
    readonly List<Action> _pending = [];
    ITimer? _saveTimer;
    bool _hadWork, _completedSinceIdle, _awake, _started, _disposed;
    long _nextOrder;

    /// <summary>Shared by all downloads of this store ("max connections per server").</summary>
    public ConnectionGate Gate { get; }
    public string FilePath { get; }
    /// <summary>Set when the saved list could not be read; where the broken file was moved to.</summary>
    public string? CorruptBackupPath { get; private set; }
    /// <summary>Progress events per item are at most this often (state changes always fire at once).</summary>
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(250);
    /// <summary>Changes are saved this long after the first unsaved one.</summary>
    public TimeSpan SaveDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>A download was added (a copy).</summary>
    public event EventHandler<DownloadItem>? ItemAdded;
    /// <summary>A download's state, progress or details changed (a copy; progress at most every <see cref="ProgressInterval"/>).</summary>
    public event EventHandler<DownloadItem>? ItemChanged;
    /// <summary>A download was removed from the list (its last copy).</summary>
    public event EventHandler<DownloadItem>? ItemRemoved;
    /// <summary>Order or queues changed for several items; re-read <see cref="Items"/>.</summary>
    public event EventHandler? ListChanged;
    /// <summary>A download finished: show the "Download complete" box / notification, play the sound.</summary>
    public event EventHandler<DownloadItem>? DownloadCompleted;
    public event EventHandler<DownloadItem>? DownloadFailed;
    /// <summary>The queue ran empty after finishing work. The when-done action (if any) has been passed to <see cref="ISystemActions"/>.</summary>
    public event EventHandler<WhenDoneAction>? AllDone;

    public DownloadStore(SettingsStore settings, IDownloadRunner runner, string? filePath = null,
        ISystemActions? system = null, TimeProvider? time = null, ConnectionGate? gate = null)
    {
        _settings = settings;
        _runner = runner;
        _system = system;
        _time = time ?? TimeProvider.System;
        Gate = gate ?? new ConnectionGate();
        FilePath = filePath ?? AppPaths.DownloadsFile;
        Load();
        _settings.Changed += OnSettingsChanged;
        lock (_lock) ApplyLimits();
    }

    public SettingsStore Settings => _settings;

    /// <summary>Starts queued downloads. Call once, after subscribing to the events.</summary>
    public void Start() => Run(() => { _started = true; Pump(false); });

    // MARK: Reading

    /// <summary>Copies of all items, in queue order (priority is applied when starting, not here).</summary>
    public IReadOnlyList<DownloadItem> Items
    {
        get { lock (_lock) return _items.OrderBy(i => i.Order).Select(i => i.Clone()).ToList(); }
    }

    public DownloadItem? Get(Guid id) { lock (_lock) return Find(id)?.Clone(); }

    /// <summary>Sum of all running downloads' speeds (for the tray icon).</summary>
    public double TotalSpeed { get { lock (_lock) return _items.Where(i => i.State == DownloadState.Running).Sum(i => i.BytesPerSecond); } }

    public int RunningCount { get { lock (_lock) return _jobs.Count; } }

    // MARK: Adding

    /// <summary>Adds a download (the name is cleaned and made unique in its folder) and starts it when a slot is free.</summary>
    public DownloadItem Add(AddRequest request)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Only http and https links can be downloaded.", nameof(request));
        DownloadItem? added = null;
        Run(() =>
        {
            var s = _settings.Current;
            var item = new DownloadItem
            {
                Kind = request.Kind,
                Url = url.AbsoluteUri,
                Size = request.Size,
                QualityId = request.QualityId,
                QualityLabel = request.QualityLabel,
                VideoId = request.VideoId,
                Thumbnail = request.Thumbnail,
                QueueId = s.Queue(request.QueueId)?.Id ?? QueueSettings.MainId,
                Priority = request.Priority,
                State = request.Start ? DownloadState.Queued : DownloadState.Scheduled,
                ConnectionLimit = request.ConnectionLimit,
                SpeedLimitKB = request.SpeedLimitKB,
                Referrer = request.Referrer,
                Cookies = request.Cookies,
                UserAgent = request.UserAgent,
                Headers = request.Headers is null ? null : new Dictionary<string, string>(request.Headers),
                Added = _time.GetLocalNow(),
                Order = ++_nextOrder,
            };
            if (request.Kind == DownloadKind.File)
            {
                string name = FileNames.Sanitize(string.IsNullOrWhiteSpace(request.FileName) ? NameFromUrl(url) : request.FileName);
                item.Category = request.Category is { } chosen && s.Category(chosen) is not null ? chosen : s.CategoryFor(name).Name;
                item.Folder = request.Folder ?? s.FolderFor(item.Category);
                item.FileName = UniqueName(name, item.Folder);
                item.Title = request.Title ?? item.FileName;
                item.ResumeKey = $"haul-{item.Id:N}";
            }
            else
            {
                item.Category = request.QualityId?.StartsWith("audio", StringComparison.OrdinalIgnoreCase) == true ? "Music" : "Video";
                if (s.Category(item.Category) is null) item.Category = s.CategoryFor("x." + (item.Category == "Music" ? "mp3" : "mp4")).Name;
                if (request.Category is { } picked && s.Category(picked) is not null) item.Category = picked;
                item.Folder = request.Folder ?? s.FolderFor(item.Category);
                item.Title = request.Title ?? url.AbsoluteUri;
            }
            _items.Add(item);
            Emit(Event.Added, item);
            MarkDirty();
            Pump(false);
            added = item.Clone();
        });
        return added!;
    }

    /// <summary>The file name a link would be saved as, before the server is asked.</summary>
    public static string NameFromUrl(Uri url)
    {
        string last = url.Segments.LastOrDefault()?.Trim('/') ?? "";
        try { last = Uri.UnescapeDataString(last); } catch (Exception) { }
        return FileNames.Sanitize(last.Length > 0 ? last : url.Host);
    }

    /// <summary>"file.zip" → "file (1).zip" when another download in that folder uses the name or a file exists.</summary>
    string UniqueName(string name, string folder)
    {
        var taken = _items
            .Where(i => i.State != DownloadState.Done && i.FileName is not null && SameFolder(i.Folder, folder))
            .Select(i => i.FileName!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        string candidate = name;
        for (int n = 1; taken.Contains(candidate) || File.Exists(Path.Combine(folder, candidate)) || Directory.Exists(Path.Combine(folder, candidate)); n++)
            candidate = $"{stem} ({n}){ext}";
        return candidate;
    }

    static bool SameFolder(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    // MARK: Controls

    public void Pause(Guid id) => Run(() =>
    {
        if (Find(id) is not { } item || item.State is DownloadState.Done or DownloadState.Paused or DownloadState.Failed) return;
        item.State = DownloadState.Paused;
        StopJob(id);
        ClearLive(item);
        Emit(Event.Changed, item);
        MarkDirty();
    });

    /// <summary>Paused, failed or scheduled → queued (starts when a slot is free; keeps what was downloaded).</summary>
    public void Resume(Guid id) => Run(() =>
    {
        if (Find(id) is not { } item || item.State is not (DownloadState.Paused or DownloadState.Failed or DownloadState.Scheduled)) return;
        item.State = DownloadState.Queued;
        item.Error = null;
        Emit(Event.Changed, item);
        MarkDirty();
        Pump(false);
    });

    /// <summary>Tries a failed download again (same as <see cref="Resume"/>; the engine keeps good parts).</summary>
    public void Retry(Guid id) => Resume(id);

    /// <summary>Starts this download now, even if "files at a time" or the server cap is reached.</summary>
    public void StartNow(Guid id) => Run(() =>
    {
        if (Find(id) is not { } item || item.State == DownloadState.Done) return;
        item.State = DownloadState.Queued;
        item.Error = null;
        if (!_jobs.ContainsKey(id)) StartJob(item);
        else Emit(Event.Changed, item);   // still stopping; Pump restarts it when it has
        MarkDirty();
    });

    /// <summary>Removes the download. Partial data is deleted; with <paramref name="deleteFile"/> a finished file goes to the Recycle Bin.</summary>
    public void Remove(Guid id, bool deleteFile = false) => Run(() =>
    {
        if (Find(id) is not { } item) return;
        _items.Remove(item);
        if (_jobs.TryGetValue(id, out var job))
        {
            job.Removed = true;
            job.DeleteFile = deleteFile;
            job.Cts.Cancel();
        }
        else if (item.State != DownloadState.Done)
        {
            var copy = item.Clone();
            _pending.Add(() => _ = Task.Run(() => _runner.DeletePartialFiles(copy)));
        }
        else if (deleteFile && item.SavedPath is { } saved)
        {
            _pending.Add(() => DeleteFinished(saved));
        }
        Emit(Event.Removed, item);
        MarkDirty();
        Pump(false);
    });

    public void PauseAll() => Run(() =>
    {
        foreach (var i in _items.Where(i => i.State is DownloadState.Running or DownloadState.Queued).ToList()) Pause(i.Id);
    });

    public void ResumeAll() => Run(() =>
    {
        foreach (var i in _items.Where(i => i.State is DownloadState.Paused or DownloadState.Failed).ToList()) Resume(i.Id);
    });

    /// <summary>Removes finished downloads from the list (files stay).</summary>
    public void ClearCompleted() => Run(() =>
    {
        foreach (var i in _items.Where(i => i.State == DownloadState.Done).ToList())
        {
            _items.Remove(i);
            Emit(Event.Removed, i);
        }
        MarkDirty();
    });

    public void MoveUp(Guid id) => Move(id, -1);
    public void MoveDown(Guid id) => Move(id, +1);

    /// <summary>Swaps places with the neighbouring unfinished download of the same queue.</summary>
    void Move(Guid id, int direction) => Run(() =>
    {
        if (Find(id) is not { } item) return;
        var line = _items.Where(i => i.QueueId == item.QueueId && i.State != DownloadState.Done).OrderBy(i => i.Order).ToList();
        int at = line.IndexOf(item), to = at + direction;
        if (at < 0 || to < 0 || to >= line.Count) return;
        (item.Order, line[to].Order) = (line[to].Order, item.Order);
        _pending.Add(() => ListChanged?.Invoke(this, EventArgs.Empty));
        MarkDirty();
    });

    public void SetPriority(Guid id, DownloadPriority priority) => Run(() =>
    {
        if (Find(id) is not { } item) return;
        item.Priority = priority;
        Emit(Event.Changed, item);
        MarkDirty();
        Pump(false);
    });

    public void MoveToQueue(Guid id, string queueId) => Run(() =>
    {
        if (Find(id) is not { } item || _settings.Current.Queue(queueId) is null) return;
        item.QueueId = queueId;
        item.Order = ++_nextOrder;
        Emit(Event.Changed, item);
        _pending.Add(() => ListChanged?.Invoke(this, EventArgs.Empty));
        MarkDirty();
        Pump(false);
    });

    /// <summary>Per-download overrides (null = Settings; speed 0 = no limit). A running download's speed changes at once.</summary>
    public void SetLimits(Guid id, int? connectionLimit, int? speedLimitKB) => Run(() =>
    {
        if (Find(id) is not { } item) return;
        item.ConnectionLimit = connectionLimit;
        item.SpeedLimitKB = speedLimitKB;
        if (_jobs.TryGetValue(id, out var job)) job.Limiter.BytesPerSecond = SpeedLimitFor(item);
        Emit(Event.Changed, item);
        MarkDirty();
    });

    /// <summary>
    /// "Refresh download address": the link expired, so download the same file from a new link, keeping what has
    /// arrived (the partial file is matched by the item's resume key, and must have the same size).
    /// </summary>
    public void RefreshAddress(Guid id, string newUrl)
    {
        if (!Uri.TryCreate(newUrl, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Only http and https links can be downloaded.", nameof(newUrl));
        Run(() =>
        {
            if (Find(id) is not { } item || item.State == DownloadState.Done) return;
            item.Url = url.AbsoluteUri;
            item.Error = null;
            StopJob(id);
            if (item.State != DownloadState.Scheduled) item.State = DownloadState.Queued;
            ClearLive(item);
            Emit(Event.Changed, item);
            MarkDirty();
            Pump(false);
        });
    }

    /// <summary>Starts a queue: its scheduled downloads become queued.</summary>
    public void StartQueue(string queueId) => Run(() =>
    {
        foreach (var i in _items.Where(i => i.QueueId == queueId && i.State == DownloadState.Scheduled))
        {
            i.State = DownloadState.Queued;
            Emit(Event.Changed, i);
        }
        MarkDirty();
        Pump(false);
    });

    /// <summary>Stops a queue: its running and queued downloads wait (Scheduled) until it starts again.</summary>
    public void StopQueue(string queueId) => Run(() =>
    {
        foreach (var i in _items.Where(i => i.QueueId == queueId && i.State is DownloadState.Running or DownloadState.Queued))
        {
            i.State = DownloadState.Scheduled;
            StopJob(i.Id);
            ClearLive(i);
            Emit(Event.Changed, i);
        }
        MarkDirty();
    });

    /// <summary>Before closing Haul: stop everything (running ones resume next launch) and save. Waits up to <paramref name="timeout"/>.</summary>
    public async Task PrepareForExitAsync(TimeSpan? timeout = null)
    {
        Task[] running;
        lock (_lock)
        {
            foreach (var (id, job) in _jobs)
            {
                if (Find(id) is { } item) item.State = DownloadState.Queued;
                job.Cts.Cancel();
            }
            _started = false;   // nothing new starts
            running = _jobs.Values.Select(j => j.Task).OfType<Task>().ToArray();
        }
        try { await Task.WhenAll(running).WaitAsync(timeout ?? TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception) { /* outcomes don't matter here */ }
        SaveNow();
    }

    // MARK: Queue

    /// <summary>Starts as many queued downloads as the limits allow. Caller holds the lock.</summary>
    void Pump(bool afterCompletion)
    {
        if (!_started || _disposed) { UpdateIdle(false); return; }
        var s = _settings.Current;
        int slots = s.MaxSimultaneous - _jobs.Count;
        var running = _items.Where(i => _jobs.ContainsKey(i.Id)).ToList();
        var perQueue = running.GroupBy(i => i.QueueId).ToDictionary(g => g.Key, g => g.Count());
        var perHost = running.Where(i => i.Kind == DownloadKind.File && i.Host is not null)
            .GroupBy(i => i.Host!).ToDictionary(g => g.Key, g => g.Count());
        var candidates = _items.Where(i => i.State == DownloadState.Queued && !_jobs.ContainsKey(i.Id))
            .OrderBy(i => i.Priority).ThenBy(i => i.Order).ToList();
        foreach (var item in candidates)
        {
            if (slots <= 0) break;
            int queueCap = s.Queue(item.QueueId)?.MaxSimultaneous ?? 0;
            if (queueCap > 0 && perQueue.GetValueOrDefault(item.QueueId) >= queueCap) continue;
            if (ServerIsFull(item, perHost, s)) continue;   // starts when a download from that server ends
            StartJob(item);
            slots--;
            perQueue[item.QueueId] = perQueue.GetValueOrDefault(item.QueueId) + 1;
            if (item.Kind == DownloadKind.File && item.Host is { } h) perHost[h] = perHost.GetValueOrDefault(h) + 1;
        }
        UpdateIdle(afterCompletion);
    }

    /// <summary>Max connections per server: don't start another file from a server whose connections are all in use.</summary>
    bool ServerIsFull(DownloadItem item, Dictionary<string, int> perHost, AppSettings s)
    {
        int cap = s.MaxConnectionsPerServer;
        if (cap <= 0 || item.Kind != DownloadKind.File || item.Host is not { } host) return false;
        return Math.Max(perHost.GetValueOrDefault(host), Gate.InUse(host)) >= cap;
    }

    void UpdateIdle(bool afterCompletion)
    {
        bool busy = _jobs.Count > 0;
        if (busy != _awake && _system is { } sys)
        {
            _awake = busy;
            _pending.Add(() => sys.KeepAwake(busy));
        }
        if (busy) { _hadWork = true; return; }
        if (!_hadWork || _items.Any(i => i.State == DownloadState.Queued)) return;
        _hadWork = false;
        bool fire = afterCompletion && _completedSinceIdle;
        _completedSinceIdle = false;
        if (!fire) return;
        var action = _settings.Current.WhenDone;
        _pending.Add(() => AllDone?.Invoke(this, action));
        if (action != WhenDoneAction.Nothing && _system is { } system) _pending.Add(() => system.PerformWhenDone(action));
    }

    long SpeedLimitFor(DownloadItem item) => Math.Max(0, item.SpeedLimitKB ?? _settings.Current.SpeedLimitKB) * 1000L;

    int? RememberedConnections(Uri url)
    {
        // Copy-on-write (see OnEnded), so reading without a lock is safe.
        return _settings.Current.HostConnections.TryGetValue(url.Host, out int n) && n > 0 ? n : null;
    }

    void StartJob(DownloadItem item)
    {
        var s = _settings.Current;
        var job = new Job { Cts = new CancellationTokenSource(), Limiter = new SpeedLimiter(SpeedLimitFor(item)), Item = item };
        _jobs[item.Id] = job;
        item.State = DownloadState.Running;
        item.Error = null;
        item.Phase = item.Kind == DownloadKind.Video ? DownloadPhase.LookingUp : DownloadPhase.Downloading;
        item.Note = item.Kind == DownloadKind.Video ? "Looking up the video…" : null;
        var definition = new DownloadJob
        {
            Item = item.Clone(),
            Connections = Math.Max(1, item.ConnectionLimit is > 0 ? item.ConnectionLimit.Value : s.Connections),
            Adaptive = s.AdaptiveConnections,
            Limiters = [job.Limiter, _totalLimiter],
            Gate = Gate,
            RememberedConnections = RememberedConnections,
            Report = update => OnReport(item.Id, job, update),
        };
        var token = job.Cts.Token;
        job.Task = Task.Run(() => _runner.RunAsync(definition, token))
            .ContinueWith(t => OnEnded(item.Id, job, t), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        Emit(Event.Changed, item);
        MarkDirty();
    }

    void StopJob(Guid id)
    {
        if (_jobs.TryGetValue(id, out var job)) job.Cts.Cancel();
    }

    void OnReport(Guid id, Job job, RunnerUpdate u) => Run(() =>
    {
        if (!_jobs.TryGetValue(id, out var current) || current != job || Find(id) is not { } item || item.State != DownloadState.Running) return;
        bool important = u.Phase != item.Phase || u.Title is not null || u.QualityId is not null;
        item.Phase = u.Phase;
        if (u.Title is not null) item.Title = u.Title;
        if (u.QualityId is not null) item.QualityId = u.QualityId;
        if (u.QualityLabel is not null) item.QualityLabel = u.QualityLabel;
        if (u.VideoId is not null) item.VideoId = u.VideoId;
        if (u.Thumbnail is not null) item.Thumbnail = u.Thumbnail;
        item.Note = u.Note;
        if (u.Phase == DownloadPhase.Downloading)
        {
            if (u.Received > 0 || u.Segments is not null) item.Received = u.Received;
            if (u.Total is not null) item.Size = u.Total;
            item.BytesPerSecond = u.BytesPerSecond;
            item.Connections = u.Connections;
            item.Eta = item.Size is { } total && u.BytesPerSecond > 1 ? TimeSpan.FromSeconds(Math.Max(0, total - item.Received) / u.BytesPerSecond) : null;
            if (u.Segments is not null) item.Segments = [.. u.Segments];
        }
        else
        {
            item.BytesPerSecond = 0;
            item.Eta = null;
            item.Connections = 0;
        }
        long now = _time.GetTimestamp();
        if (important || job.LastEmit == 0 || _time.GetElapsedTime(job.LastEmit, now) >= ProgressInterval)
        {
            job.LastEmit = now;
            Emit(Event.Changed, item);
        }
        MarkDirty();
    });

    void OnEnded(Guid id, Job job, Task<DownloadResult> task) => Run(() =>
    {
        if (_jobs.TryGetValue(id, out var current) && current == job) _jobs.Remove(id);
        job.Cts.Dispose();
        var item = Find(id);
        bool ok = task.IsCompletedSuccessfully;
        if (job.Removed || item is null)
        {
            var leftover = job.Item.Clone();
            if (!ok) _pending.Add(() => _runner.DeletePartialFiles(leftover));
            else if (job.DeleteFile) { string saved = task.Result.SavedPath; _pending.Add(() => DeleteFinished(saved)); }
            Pump(false);
            return;
        }
        ClearLive(item);
        if (ok)
        {
            var result = task.Result;
            item.State = DownloadState.Done;
            item.Error = null;
            item.SavedPath = result.SavedPath;
            item.FileName = Path.GetFileName(result.SavedPath);
            item.Finished = _time.GetLocalNow();
            item.Segments = null;
            try { long size = new FileInfo(result.SavedPath).Length; item.Size = size; item.Received = size; }
            catch (Exception) { if (item.Size is { } s) item.Received = s; }
            var settings = _settings.Current;
            if (result.BestConnections is > 0 && item.Kind == DownloadKind.File && item.Host is { } host)
            {
                int best = result.BestConnections.Value;
                _pending.Add(() => _settings.Update(st => st.HostConnections =
                    new Dictionary<string, int>(st.HostConnections, StringComparer.OrdinalIgnoreCase) { [host] = best }));
            }
            if (settings.ScanAfterDownload && _system is { } sys)
            {
                string path = result.SavedPath, source = item.Url;
                string? referrer = item.Referrer;
                _pending.Add(() => sys.ScanFile(path, source, referrer));
            }
            _completedSinceIdle = true;
            Emit(Event.Changed, item);
            Emit(Event.Completed, item);
            MarkDirty();
            Pump(true);
            return;
        }
        var error = task.Exception?.GetBaseException();
        bool stopped = task.IsCanceled || error is OperationCanceledException || error is HaulException { Kind: HaulErrorKind.Paused or HaulErrorKind.Cancelled };
        bool failed = false;
        if (item.State == DownloadState.Running)
        {
            if (stopped) item.State = DownloadState.Paused;
            else
            {
                item.State = DownloadState.Failed;
                item.Error = error?.Message ?? "The download failed.";
                failed = true;
            }
        }
        Emit(Event.Changed, item);
        if (failed) Emit(Event.Failed, item);
        MarkDirty();
        Pump(failed);
    });

    void DeleteFinished(string path)
    {
        try
        {
            if (_system?.RecycleFile(path) == true) return;
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception) { }
    }

    static void ClearLive(DownloadItem item)
    {
        item.Phase = DownloadPhase.None;
        item.BytesPerSecond = 0;
        item.Eta = null;
        item.Connections = 0;
        item.Note = null;
    }

    // MARK: Settings

    void OnSettingsChanged(object? sender, EventArgs e) => Run(() =>
    {
        ApplyLimits();
        Pump(false);
    });

    /// <summary>Speed and connection settings, applied to running downloads too.</summary>
    void ApplyLimits()
    {
        var s = _settings.Current;
        _totalLimiter.BytesPerSecond = s.TotalSpeedLimitKB * 1000L;
        Gate.MaxPerHost = s.MaxConnectionsPerServer;
        foreach (var (id, job) in _jobs)
            if (Find(id) is { } item) job.Limiter.BytesPerSecond = SpeedLimitFor(item);
    }

    /// <summary>The limiter shared by all downloads (for tests and the tray's "limited" hint).</summary>
    public long TotalSpeedLimit => _totalLimiter.BytesPerSecond;

    // MARK: Events

    enum Event { Added, Changed, Removed, Completed, Failed }

    void Emit(Event kind, DownloadItem item)
    {
        var copy = item.Clone();
        _pending.Add(kind switch
        {
            Event.Added => () => ItemAdded?.Invoke(this, copy),
            Event.Changed => () => ItemChanged?.Invoke(this, copy),
            Event.Removed => () => ItemRemoved?.Invoke(this, copy),
            Event.Completed => () => DownloadCompleted?.Invoke(this, copy),
            _ => () => DownloadFailed?.Invoke(this, copy),
        });
    }

    /// <summary>Runs a change under the lock, then raises the events it queued (outside the lock, in order).</summary>
    void Run(Action body)
    {
        lock (_lock) body();
        if (Monitor.IsEntered(_lock)) return;   // nested call: the outermost one raises
        while (true)
        {
            Action[] batch;
            lock (_lock)
            {
                if (_pending.Count == 0) return;
                batch = [.. _pending];
                _pending.Clear();
            }
            foreach (var a in batch)
            {
                try { a(); } catch (Exception) { /* a UI handler must never break the queue */ }
            }
        }
    }

    DownloadItem? Find(Guid id) => _items.FirstOrDefault(i => i.Id == id);

    // MARK: Saving

    void MarkDirty()
    {
        if (_saveTimer is not null || _disposed) return;
        _saveTimer = _time.CreateTimer(_ => SaveNow(), null, SaveDelay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Writes <c>downloads.json</c> now (atomically).</summary>
    public void SaveNow()
    {
        byte[] bytes;
        lock (_lock)
        {
            _saveTimer?.Dispose();
            _saveTimer = null;
            var file = new DownloadsFile { Items = _items.OrderBy(i => i.Order).Select(i => i.Clone()).ToList() };
            bytes = JsonSerializer.SerializeToUtf8Bytes(file, AppJson.Default.DownloadsFile);
        }
        lock (_saveLock)
        {
            try { AtomicFile.Write(FilePath, bytes); }
            catch (Exception) { /* disk full or folder gone: try again on the next change */ }
        }
    }

    void Load()
    {
        if (!File.Exists(FilePath)) return;
        DownloadsFile? file;
        try { file = JsonSerializer.Deserialize(File.ReadAllBytes(FilePath), AppJson.Default.DownloadsFile); }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException or FormatException or InvalidOperationException)
        {
            CorruptBackupPath = $"{FilePath}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            try { File.Move(FilePath, CorruptBackupPath, overwrite: true); } catch (Exception) { CorruptBackupPath = null; }
            return;
        }
        foreach (var item in file?.Items ?? [])
        {
            if (item is null || string.IsNullOrEmpty(item.Url)) continue;
            if (item.State == DownloadState.Running) item.State = DownloadState.Queued;   // was running when Haul closed: carry on
            item.QueueId ??= QueueSettings.MainId;
            if (_settings.Current.Queue(item.QueueId) is null) item.QueueId = QueueSettings.MainId;
            item.Category ??= "Other";
            item.Title ??= item.FileName ?? item.Url;
            item.Folder ??= _settings.Current.DownloadFolder;
            if (item.Kind == DownloadKind.File && item.ResumeKey is null) item.ResumeKey = $"haul-{item.Id:N}";
            _items.Add(item);
        }
        long order = 0;
        foreach (var item in _items.OrderBy(i => i.Order)) item.Order = ++order;   // unique and dense
        _nextOrder = order;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _settings.Changed -= OnSettingsChanged;
        }
        SaveNow();
        lock (_lock)
        {
            _disposed = true;
            _saveTimer?.Dispose();
            _saveTimer = null;
            foreach (var job in _jobs.Values) job.Cts.Cancel();
        }
    }
}
