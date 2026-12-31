using System.Net;
using System.Text.Json;
using Haul.Core.Net;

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
        public required DownloadItem RunItem;   // the copy the runner works on (temp name while replacing a file)
        public bool Removed;
        public bool DeleteFile;
        public long LastEmit;
        public long LastReceived;   // for the download quota
        public Task? Task;
    }

    readonly object _lock = new();
    readonly object _saveLock = new();
    readonly SettingsStore _settings;
    readonly IDownloadRunner _runner;
    readonly ISystemActions? _system;
    readonly ISecretStore _secrets;
    readonly TimeProvider _time;
    readonly List<DownloadItem> _items = [];
    readonly Dictionary<Guid, Job> _jobs = [];
    readonly SpeedLimiter _totalLimiter = new();
    readonly List<Action> _pending = [];
    ITimer? _saveTimer;
    ITimer? _wakeTimer;   // next automatic retry or end of the quota wait
    DateTimeOffset? _wakeAt;
    // Download quota: bytes counted in the current window; downloads wait until QuotaResumesAt.
    DateTimeOffset? _quotaWindowStart;
    long _quotaBytes;
    DateTimeOffset? _quotaUntil;
    // Per queue: something finished since the queue was last idle (its "when done" fires when it runs empty).
    readonly HashSet<string> _queueCompleted = [];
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
    /// <summary>A file kept up to date was changed on the server and its new version replaced the old one.</summary>
    public event EventHandler<DownloadItem>? Synchronized;
    /// <summary>Every queue ran empty after finishing work (for the "all done" sound).</summary>
    public event EventHandler<WhenDoneAction>? AllDone;
    /// <summary>
    /// A queue ran empty after finishing work (not because the user stopped it). Its when-done action, if any, has been
    /// passed to <see cref="ISystemActions.PerformWhenDone"/>.
    /// </summary>
    public event EventHandler<WhenDoneRequest>? QueueDone;
    /// <summary>The download quota was reached (downloads wait until the time given) or lifted (null).</summary>
    public event EventHandler<DateTimeOffset?>? QuotaChanged;

    public DownloadStore(SettingsStore settings, IDownloadRunner runner, string? filePath = null,
        ISystemActions? system = null, TimeProvider? time = null, ConnectionGate? gate = null, ISecretStore? secrets = null)
    {
        _settings = settings;
        _secrets = secrets ?? new InMemorySecretStore();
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
    public void Start() => Run(() => { _started = true; ScheduleWake(); Pump(false); });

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

    /// <summary>While the download quota holds: when downloads start again. Null = no quota wait.</summary>
    public DateTimeOffset? QuotaResumesAt { get { lock (_lock) return _quotaUntil; } }

    /// <summary>"Quota reached, resumes at 14:32" (the status of waiting downloads while the quota holds).</summary>
    public static string QuotaNote(DateTimeOffset until) => $"Quota reached, resumes at {until.ToLocalTime():HH:mm}";

    // MARK: Adding

    /// <summary>Adds a download (the name is cleaned and made unique in its folder) and starts it when a slot is free.</summary>
    public DownloadItem Add(AddRequest request)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var url) || !Http.IsSupported(url))
            throw new ArgumentException(LinkDetection.UnsupportedMessage, nameof(request));
        // FTP links are always files (no video pages there).
        var kind = Http.IsFtp(url) ? DownloadKind.File : request.Kind;
        request = request with { Kind = kind };
        // A password in the link goes to the secret store, never into the list or downloads.json.
        var id = Guid.NewGuid();
        url = LinkCredentials.Strip(url, out var credential);
        if (credential is not null) SaveCredential(id, credential);
        DownloadItem? added = null;
        Run(() =>
        {
            var s = _settings.Current;
            var item = new DownloadItem
            {
                Id = id,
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
                Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
                Resumable = request.Resumable,
                GroupId = request.GroupId,
                GroupTitle = request.GroupId is null ? null : request.GroupTitle,
            };
            if (request.Kind == DownloadKind.File)
            {
                string name = FileNames.Sanitize(string.IsNullOrWhiteSpace(request.FileName) ? NameFromUrl(url) : request.FileName);
                item.Category = request.Category is { } chosen && s.Category(chosen) is not null ? chosen : s.CategoryFor(name, url.Host).Name;
                item.Folder = request.Folder ?? s.FolderFor(item.Category);
                item.FileName = UniqueName(name, item.Folder, overwrite: request.Overwrite);
                if (request.Overwrite && File.Exists(Path.Combine(item.Folder, item.FileName)))
                {
                    item.Replace = ReplaceMode.Overwrite;
                    item.SavedPath = Path.Combine(item.Folder, item.FileName);   // the file it replaces
                }
                item.Title = request.Title ?? item.FileName;
                item.ResumeKey = $"haul-{item.Id:N}";
                if (s.TempFolder is { Length: > 0 } temp && !EngineRunner.SameFolder(temp, item.Folder)) item.PartialFolder = temp;
                if (request.Sync is { } sync) item.Sync = sync with { LastChecked = null, LastChanged = null, LastResult = null, LastCheckFailed = false };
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

    /// <summary>
    /// "file.zip" → "file (1).zip" when another download in that folder uses the name or a file exists.
    /// With <paramref name="overwrite"/> an existing file doesn't count (it will be replaced), another unfinished download still does.
    /// </summary>
    string UniqueName(string name, string folder, bool overwrite = false)
    {
        var taken = TakenNames(folder);
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        string candidate = name;
        for (int n = 1; taken.Contains(candidate) || Directory.Exists(Path.Combine(folder, candidate)) || (!overwrite && File.Exists(Path.Combine(folder, candidate))); n++)
            candidate = $"{stem} ({n}){ext}";
        return candidate;
    }

    HashSet<string> TakenNames(string folder) => _items
        .Where(i => (i.State != DownloadState.Done || i.Replace is not null) && i.FileName is not null && SameFolder(i.Folder, folder))
        .Select(i => i.FileName!)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Before adding: is this link already in the list, or does a file (or an unfinished download) already have this
    /// name in that folder? The Add dialog then asks: overwrite, pick another name, or skip.
    /// </summary>
    public DuplicateCheck FindDuplicates(string url, string folder, string? fileName)
    {
        lock (_lock)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var parsed)) parsed = LinkCredentials.Strip(parsed, out _);
            var u = parsed;
            string normalized = u?.AbsoluteUri ?? url;
            var same = _items.Where(i => string.Equals(i.Url, normalized, StringComparison.Ordinal)).OrderByDescending(i => i.Order).FirstOrDefault();
            string path = Path.Combine(folder, FileNames.Sanitize(fileName ?? (u is null ? "download" : NameFromUrl(u))));
            bool exists = File.Exists(path) || TakenNames(folder).Contains(Path.GetFileName(path));
            return new DuplicateCheck(same?.Clone(), exists, path);
        }
    }

    static bool SameFolder(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    // MARK: Controls

    public void Pause(Guid id) => Run(() =>
    {
        if (Find(id) is not { } item || item.State is DownloadState.Done or DownloadState.Paused) return;
        if (item.State == DownloadState.Failed && item.RetryAt is null) return;
        item.State = DownloadState.Paused;
        item.RetryAt = null;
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
        ResetRetries(item);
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
        ResetRetries(item);
        // "Start now" skips the queue's limits, but not the download quota: it waits like the others (the UI says until when).
        if (QuotaHolds(_settings.Current) && _quotaUntil is { } until)
        {
            item.Note = QuotaNote(until);
            Emit(Event.Changed, item);
            MarkDirty();
            return;
        }
        if (!_jobs.ContainsKey(id)) StartJob(item);
        else Emit(Event.Changed, item);   // still stopping; Pump restarts it when it has
        MarkDirty();
    });

    /// <summary>Removes the download. Partial data is deleted; with <paramref name="deleteFile"/> a finished file goes to the Recycle Bin.</summary>
    public void Remove(Guid id, bool deleteFile = false) => Run(() =>
    {
        if (Find(id) is not { } item) return;
        _items.Remove(item);
        _pending.Add(() => DeleteCredential(id));
        if (_jobs.TryGetValue(id, out var job))
        {
            job.Removed = true;
            job.DeleteFile = deleteFile;
            job.Cts.Cancel();
        }
        else
        {
            if (item.State != DownloadState.Done)
            {
                var copy = RunCopy(item);
                _pending.Add(() => _ = Task.Run(() => _runner.DeletePartialFiles(copy)));
            }
            if (deleteFile && item.SavedPath is { } saved) _pending.Add(() => DeleteFinished(saved));
        }
        Emit(Event.Removed, item);
        MarkDirty();
        Pump(false);
    });

    public void PauseAll() => Run(() =>
    {
        foreach (var i in _items.Where(i => i.State is DownloadState.Running or DownloadState.Queued || i.WaitingToRetry).ToList()) Pause(i.Id);
    });

    public void ResumeAll() => Run(() =>
    {
        foreach (var i in _items.Where(i => i.State is DownloadState.Paused or DownloadState.Failed).ToList()) Resume(i.Id);
    });

    /// <summary>Removes finished downloads from the list (files stay). Files kept up to date stay in the list.</summary>
    public void ClearCompleted() => Run(() =>
    {
        foreach (var i in _items.Where(i => i.State == DownloadState.Done && !i.KeepsInSync).ToList())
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
        if (!Uri.TryCreate(newUrl, UriKind.Absolute, out var url) || !Http.IsSupported(url))
            throw new ArgumentException(LinkDetection.UnsupportedMessage, nameof(newUrl));
        // A new password replaces the old one; a link without one keeps the saved one (same server, usually).
        url = LinkCredentials.Strip(url, out var credential);
        if (credential is not null) SaveCredential(id, credential);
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

    /// <summary>Starts a queue: its waiting, paused and failed downloads become queued (like IDM's "Start queue").</summary>
    public void StartQueue(string queueId) => Run(() =>
    {
        foreach (var i in _items.Where(i => i.QueueId == queueId && i.State is DownloadState.Scheduled or DownloadState.Paused or DownloadState.Failed))
        {
            i.State = DownloadState.Queued;
            i.Error = null;
            ResetRetries(i);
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
        // Stopped by the user: no more automatic tries, and its "when done" doesn't fire.
        foreach (var i in _items.Where(i => i.QueueId == queueId && i.RetryAt is not null))
        {
            i.RetryAt = null;
            Emit(Event.Changed, i);
        }
        _queueCompleted.Remove(queueId);
        ScheduleWake();
        MarkDirty();
    });

    /// <summary>Pauses every unfinished download of a playlist group.</summary>
    public void PauseGroup(string groupId) => Run(() =>
    {
        foreach (var i in _items.Where(i => i.GroupId == groupId && (i.State is DownloadState.Running or DownloadState.Queued or DownloadState.Scheduled || i.WaitingToRetry)).ToList()) Pause(i.Id);
    });

    /// <summary>Resumes every paused, failed or waiting download of a playlist group.</summary>
    public void ResumeGroup(string groupId) => Run(() =>
    {
        foreach (var i in _items.Where(i => i.GroupId == groupId && i.State is DownloadState.Paused or DownloadState.Failed or DownloadState.Scheduled).ToList()) Resume(i.Id);
    });

    /// <summary>The user's note for a download (Properties).</summary>
    public void SetDescription(Guid id, string? description) => Run(() =>
    {
        if (Find(id) is not { } item) return;
        item.Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        Emit(Event.Changed, item);
        MarkDirty();
    });

    /// <summary>
    /// "Redownload": downloads the file again from the start. A finished file stays until the new copy is complete and
    /// then is replaced in one step; an unfinished one starts over (its partial data is dropped).
    /// </summary>
    public void Redownload(Guid id) => Run(() =>
    {
        if (Find(id) is not { } item) return;
        StopJob(id);
        if (_jobs.ContainsKey(id) || item.State != DownloadState.Done)
        {
            // Drop what was downloaded so far; the new run gets a fresh resume key so nothing old is reused.
            var old = RunCopy(item);
            _pending.Add(() => _ = Task.Run(() => _runner.DeletePartialFiles(old)));
        }
        if (item.State == DownloadState.Done || item.Replace is not null)
        {
            if (item.SavedPath is not null) item.Replace = ReplaceMode.Overwrite;
        }
        item.ResumeKey = $"haul-{Guid.NewGuid():N}";
        item.State = DownloadState.Queued;
        item.Error = null;
        ResetRetries(item);
        item.Received = 0;
        item.Segments = null;
        item.Finished = null;
        ClearLive(item);
        Emit(Event.Changed, item);
        MarkDirty();
        Pump(false);
    });

    /// <summary>
    /// "Keep this file up to date": on (with an optional own interval in minutes and backup choice; null = Settings)
    /// or off. Only for files. What earlier checks found is kept.
    /// </summary>
    public void SetSync(Guid id, bool enabled, int? intervalMinutes = null, bool? keepBackup = null) => Run(() =>
    {
        if (Find(id) is not { } item || item.Kind != DownloadKind.File) return;
        item.Sync = enabled
            ? (item.Sync ?? new SyncInfo()) with { Enabled = true, IntervalMinutes = intervalMinutes is > 0 ? intervalMinutes : null, KeepBackup = keepBackup }
            : null;
        Emit(Event.Changed, item);
        MarkDirty();
    });

    /// <summary>
    /// Records a synchronization check (from <see cref="SyncManager"/>). When the file changed, the new version is
    /// queued: it downloads like any other (queue limits apply) and replaces the file when complete.
    /// Returns false if the item can't take it (gone, no longer kept in sync, busy).
    /// </summary>
    public bool ApplySyncCheck(Guid id, SyncVerdict verdict, string result, RemoteInfo? remote, DateTimeOffset checkedAt)
    {
        bool applied = false;
        Run(() =>
        {
            if (Find(id) is not { } item || item.Sync is not { Enabled: true } sync || item.State != DownloadState.Done || item.Replace is not null) return;
            applied = true;
            item.Sync = sync with { LastChecked = checkedAt, LastResult = result, LastCheckFailed = verdict is SyncVerdict.Failed or SyncVerdict.Unknown };
            if (remote is not null && verdict == SyncVerdict.Unchanged)
            {
                // First check of a file downloaded without validators (or older Haul): remember them now.
                item.ETag ??= remote.ETag;
                item.LastModified ??= remote.LastModified;
                item.Resumable = remote.AcceptsRanges;
            }
            if (verdict == SyncVerdict.Changed)
            {
                item.Replace = ReplaceMode.SyncUpdate;
                item.State = DownloadState.Queued;
                item.Received = 0;
                item.Segments = null;
                item.Error = null;
                if (remote?.Size is { } size) item.Size = size;
            }
            Emit(Event.Changed, item);
            MarkDirty();
            if (verdict == SyncVerdict.Changed) Pump(false);
        });
        return applied;
    }

    /// <summary>Before closing Haul: stop everything (running ones resume next launch) and save. Waits up to <paramref name="timeout"/>.</summary>
    public async Task PrepareForExitAsync(TimeSpan? timeout = null)
    {
        Task[] running;
        lock (_lock)
        {
            foreach (var (id, job) in _jobs)
            {
                // Only what is really running: one the user paused or stopped a moment ago may still be winding down.
                if (Find(id) is { State: DownloadState.Running } item) item.State = DownloadState.Queued;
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
        if (QuotaHolds(s))
        {
            // Waiting for the quota: say so on every waiting download.
            string note = QuotaNote(_quotaUntil!.Value);
            foreach (var w in _items.Where(i => i.State == DownloadState.Queued && !_jobs.ContainsKey(i.Id) && i.Note != note))
            {
                w.Note = note;
                Emit(Event.Changed, w);
            }
            UpdateIdle(afterCompletion);
            return;
        }
        // Queues with their own "downloads at a time" have their own slots; the others share "files at a time".
        int OwnCap(string queueId) => s.Queue(queueId)?.MaxSimultaneous ?? 0;
        int slots = s.MaxSimultaneous - _jobs.Values.Count(j => OwnCap(j.Item.QueueId) <= 0);
        var running = _items.Where(i => _jobs.ContainsKey(i.Id)).ToList();
        var perQueue = running.GroupBy(i => i.QueueId).ToDictionary(g => g.Key, g => g.Count());
        var perHost = running.Where(i => i.Kind == DownloadKind.File && i.Host is not null)
            .GroupBy(i => i.Host!).ToDictionary(g => g.Key, g => g.Count());
        var candidates = _items.Where(i => i.State == DownloadState.Queued && !_jobs.ContainsKey(i.Id))
            .OrderBy(i => i.Priority).ThenBy(i => i.Order).ToList();
        foreach (var item in candidates)
        {
            int queueCap = OwnCap(item.QueueId);
            if (queueCap > 0 ? perQueue.GetValueOrDefault(item.QueueId) >= queueCap : slots <= 0) continue;
            if (ServerIsFull(item, perHost, s)) continue;   // starts when a download from that server ends
            StartJob(item);
            if (queueCap <= 0) slots--;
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
        CheckQueuesDone(afterCompletion);
        if (busy) { _hadWork = true; return; }
        if (!_hadWork || _items.Any(i => i.State == DownloadState.Queued || i.WaitingToRetry)) return;
        _hadWork = false;
        bool fire = afterCompletion && _completedSinceIdle;
        _completedSinceIdle = false;
        if (!fire) return;
        var action = _settings.Current.WhenDoneFor(_settings.Current.MainQueue);
        _pending.Add(() => AllDone?.Invoke(this, action));
    }

    /// <summary>
    /// A queue that finished something and now has nothing running, waiting or about to be retried is done: run its
    /// "when done". A queue that went idle because the user paused or stopped its downloads only forgets.
    /// </summary>
    void CheckQueuesDone(bool afterCompletion)
    {
        foreach (string queueId in _queueCompleted.ToList())
        {
            bool busy = _items.Any(i => i.QueueId == queueId &&
                (_jobs.ContainsKey(i.Id) || i.State == DownloadState.Queued || i.WaitingToRetry));
            if (busy) continue;
            _queueCompleted.Remove(queueId);
            if (!afterCompletion) continue;
            var s = _settings.Current;
            if (s.Queue(queueId) is not { } queue) continue;
            var request = new WhenDoneRequest(s.WhenDoneFor(queue), queue.Id, queue.Name, queue.WhenDoneProgram, queue.WhenDoneArguments);
            _pending.Add(() => QueueDone?.Invoke(this, request));
            if (request.Action == WhenDoneAction.RunProgram && request.Program is null) continue;
            if (request.Action != WhenDoneAction.Nothing && _system is { } system) _pending.Add(() => system.PerformWhenDone(request));
        }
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
        var runItem = RunCopy(item);
        var job = new Job { Cts = new CancellationTokenSource(), Limiter = new SpeedLimiter(SpeedLimitFor(item)), Item = item, RunItem = runItem, LastReceived = item.Received };
        _jobs[item.Id] = job;
        item.State = DownloadState.Running;
        item.Error = null;
        item.Phase = item.Kind == DownloadKind.Video ? DownloadPhase.LookingUp : DownloadPhase.Downloading;
        item.Note = item.Kind == DownloadKind.Video ? "Looking up the video…" : item.Replace == ReplaceMode.SyncUpdate ? "Downloading the new version…" : null;
        var definition = new DownloadJob
        {
            Item = runItem.Clone(),
            Connections = Math.Max(1, item.ConnectionLimit is > 0 ? item.ConnectionLimit.Value : s.Connections),
            Adaptive = s.AdaptiveConnections,
            Limiters = [job.Limiter, _totalLimiter],
            Gate = Gate,
            RememberedConnections = RememberedConnections,
            Credential = CredentialFor(item.Id),
            Report = update => OnReport(item.Id, job, update),
        };
        var token = job.Cts.Token;
        // Replacing a file: the new copy downloads under a temporary name and replaces the old file only when complete.
        // Videos: the pipeline saves under a free name ("Title [1080p] (1).mp4") which then replaces the old file.
        string? replaceTarget = item.Replace is not null ? item.TargetPath : null;
        bool keepBackup = item.Replace == ReplaceMode.SyncUpdate && (item.Sync?.KeepBackup ?? s.Sync.KeepBackup);
        job.Task = Task.Run(async () =>
            {
                if (replaceTarget is not null && runItem.Kind == DownloadKind.File) DropStaleUpdate(runItem);
                var result = await _runner.RunAsync(definition, token).ConfigureAwait(false);
                if (replaceTarget is null) return result;
                string final = ReplaceFile(result.SavedPath, replaceTarget, keepBackup);
                if (Uri.TryCreate(runItem.Url, UriKind.Absolute, out var source))
                    FileSystem.AddMarkOfTheWeb(final, source, Uri.TryCreate(runItem.Referrer, UriKind.Absolute, out var r) ? r : null);
                return result with { SavedPath = final };
            })
            .ContinueWith(t => OnEnded(item.Id, job, t), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        Emit(Event.Changed, item);
        MarkDirty();
    }

    /// <summary>
    /// The copy of an item the runner works on. While a new version replaces an existing file it downloads as
    /// "name.ext.haul-update" (own resume key) next to it, so the old file stays usable until the new one is complete.
    /// </summary>
    DownloadItem RunCopy(DownloadItem item)
    {
        var copy = item.Clone();
        // Videos: yt-dlp reads a login from the link itself. Files: the engine gets it as Options.Credential (DownloadJob.Credential).
        if (item.Kind == DownloadKind.Video) copy.Url = LinkForRunning(item);
        if (item.Replace is not null && item.Kind == DownloadKind.File && item.FileName is { } name)
        {
            copy.FileName = name + UpdateSuffix;
            copy.ResumeKey = (item.ResumeKey ?? $"haul-{item.Id:N}") + "-update";
            copy.SavedPath = null;
        }
        return copy;
    }

    public const string UpdateSuffix = ".haul-update";

    /// <summary>A finished update file left by an earlier attempt whose replace failed: it may be stale, start fresh.</summary>
    static void DropStaleUpdate(DownloadItem runItem)
    {
        try
        {
            string path = Path.Combine(runItem.PartialFolder is { Length: > 0 } pf ? pf : runItem.Folder, runItem.FileName!);
            if (File.Exists(path) && !File.Exists(path + ".haul")) File.Delete(path);
            string moved = Path.Combine(runItem.Folder, runItem.FileName!);
            if (File.Exists(moved) && !File.Exists(moved + ".haul")) File.Delete(moved);
        }
        catch (Exception) { }
    }

    /// <summary>
    /// Puts a completed new version in place of the old file in one step (the old one optionally kept as
    /// "name (previous).ext"). If the old file is gone, the new one simply takes its name.
    /// </summary>
    internal static string ReplaceFile(string downloaded, string target, bool keepBackup)
    {
        if (EngineRunner.SameFolder(downloaded, target)) return target;   // same path
        string? dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (keepBackup && File.Exists(target))
                {
                    string backup = Path.Combine(dir ?? "", $"{Path.GetFileNameWithoutExtension(target)} (previous){Path.GetExtension(target)}");
                    File.Replace(downloaded, target, backup, ignoreMetadataErrors: true);
                }
                else File.Move(downloaded, target, overwrite: true);
                return target;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Antivirus or a player holding the file for a moment; after that, report it (the old file is untouched).
                if (attempt >= 20)
                    throw HaulException.IO($"the new version is ready, but \"{Path.GetFileName(target)}\" is in use and couldn't be replaced. Close it and choose Resume.", e);
                Thread.Sleep(250);
            }
        }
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
        if (u.Phase == DownloadPhase.Downloading)
        {
            CountForQuota(job, u.Received);
            if (item.State != DownloadState.Running) { MarkDirty(); return; }   // the quota just stopped it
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
            var leftover = job.RunItem.Clone();
            if (!ok) _pending.Add(() => _runner.DeletePartialFiles(leftover));
            else if (job.DeleteFile) { string saved = task.Result.SavedPath; _pending.Add(() => DeleteFinished(saved)); }
            Pump(false);
            return;
        }
        ClearLive(item);
        if (ok)
        {
            var result = task.Result;
            var replaced = item.Replace;
            item.Replace = null;
            item.State = DownloadState.Done;
            item.Error = null;
            ResetRetries(item);
            _queueCompleted.Add(item.QueueId);
            item.SavedPath = result.SavedPath;
            item.FileName = Path.GetFileName(result.SavedPath);
            item.Finished = _time.GetLocalNow();
            item.Segments = null;
            if (result.Remote is { } remote)
            {
                item.ETag = remote.ETag;
                item.LastModified = remote.LastModified;
                item.Resumable = remote.AcceptsRanges;
            }
            if (replaced == ReplaceMode.SyncUpdate && item.Sync is { } sync)
                item.Sync = sync with { LastChanged = item.Finished, LastResult = "Updated to the new version", LastCheckFailed = false };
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
            Emit(Event.Changed, item);
            if (replaced == ReplaceMode.SyncUpdate) Emit(Event.Synchronized, item);
            else
            {
                _completedSinceIdle = true;
                Emit(Event.Completed, item);
            }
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
                item.Error = LinkCredentials.Redact(error?.Message ?? "The download failed.", CredentialFor(item.Id)?.Password);
                var queue = _settings.Current.Queue(item.QueueId) ?? _settings.Current.MainQueue;
                bool isFtp = Uri.TryCreate(item.Url, UriKind.Absolute, out var link) && Http.IsFtp(link);
                if (RetryPolicy.IsRetryable(error, isFtp) && item.RetryCount < queue.RetryCount)
                {
                    // Try again by itself after a while (shown as "Retrying in 25 s (2/5)").
                    item.RetryCount++;
                    item.RetryAt = _time.GetUtcNow() + TimeSpan.FromSeconds(queue.RetryDelaySeconds);
                    ScheduleWake();
                }
                else
                {
                    item.RetryAt = null;
                    if (item.Replace == ReplaceMode.SyncUpdate && item.Sync is { } sync)
                        item.Sync = sync with { LastResult = "New version found, but downloading it failed: " + item.Error, LastCheckFailed = true };
                    failed = true;
                    _queueCompleted.Add(item.QueueId);   // a queue that ends with failures is still done
                }
            }
        }
        Emit(Event.Changed, item);
        if (failed) Emit(Event.Failed, item);
        MarkDirty();
        Pump(failed);
    });

    static void ResetRetries(DownloadItem item)
    {
        item.RetryCount = 0;
        item.RetryAt = null;
    }

    // MARK: Automatic retries and the download quota

    /// <summary>Arms one timer for the earliest thing waiting on the clock: a retry, or the end of a quota wait. Lock held.</summary>
    void ScheduleWake()
    {
        if (_disposed) return;
        DateTimeOffset? next = _quotaUntil;
        foreach (var i in _items)
            if (i.WaitingToRetry && (next is null || i.RetryAt < next)) next = i.RetryAt;
        if (next == _wakeAt && (_wakeTimer is not null || next is null)) return;
        _wakeTimer?.Dispose();
        _wakeTimer = null;
        _wakeAt = next;
        if (next is not { } at) return;
        var due = at - _time.GetUtcNow();
        if (due < TimeSpan.Zero) due = TimeSpan.Zero;
        _wakeTimer = _time.CreateTimer(_ => Wake(), null, due, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Time's up for some retries or the quota wait (tests call it after moving a fake clock).</summary>
    public void Wake() => Run(() =>
    {
        if (_disposed) return;
        _wakeTimer?.Dispose();
        _wakeTimer = null;
        _wakeAt = null;
        var now = _time.GetUtcNow();
        if (_quotaUntil is { } until && now >= until) LiftQuota();
        foreach (var i in _items.Where(i => i.WaitingToRetry && i.RetryAt <= now).ToList())
        {
            i.RetryAt = null;
            i.State = DownloadState.Queued;   // RetryCount stays, so the next failure counts on (3/5…)
            Emit(Event.Changed, i);
        }
        MarkDirty();
        ScheduleWake();
        Pump(false);
    });

    bool QuotaHolds(AppSettings s)
    {
        if (_quotaUntil is not { } until) return false;
        if (!s.Quota.Enabled || _time.GetUtcNow() >= until) { LiftQuota(); return false; }
        return true;
    }

    void LiftQuota()
    {
        if (_quotaUntil is null) return;
        _quotaUntil = null;
        _quotaWindowStart = null;
        _quotaBytes = 0;
        foreach (var i in _items.Where(i => i.State == DownloadState.Queued && i.Note is not null))
        {
            i.Note = null;
            Emit(Event.Changed, i);
        }
        _pending.Add(() => QuotaChanged?.Invoke(this, null));
    }

    /// <summary>Counts what arrived since the last report; reaching the quota stops every download until the window ends.</summary>
    void CountForQuota(Job job, long received)
    {
        long delta = received - job.LastReceived;
        job.LastReceived = received;
        var quota = _settings.Current.Quota;
        if (!quota.Enabled || delta <= 0) return;
        var now = _time.GetUtcNow();
        var window = TimeSpan.FromMinutes(quota.Minutes);
        if (_quotaUntil is null && (_quotaWindowStart is not { } s0 || now - s0 >= window))
        {
            _quotaWindowStart = now;
            _quotaBytes = 0;
        }
        var start = _quotaWindowStart ?? now;
        _quotaBytes += delta;   // every byte counts, also from a download still stopping while the quota holds
        if (_quotaUntil is not null || _quotaBytes < quota.Bytes) return;
        var until = start + window;
        _quotaUntil = until;
        string note = QuotaNote(until);
        foreach (var (id, running) in _jobs.ToList())
        {
            if (Find(id) is not { } item) continue;
            item.State = DownloadState.Queued;   // starts again by itself when the window ends
            running.Cts.Cancel();
            ClearLive(item);
            item.Note = note;
            Emit(Event.Changed, item);
        }
        _pending.Add(() => QuotaChanged?.Invoke(this, until));
        ScheduleWake();
        MarkDirty();
    }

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
        // A stopped download's bar keeps what arrived, but no range is being downloaded any more.
        if (item.Segments is { } segs && segs.Any(x => x.Active)) item.Segments = segs.Select(x => x with { Active = false }).ToList();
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
        // Downloads of a queue that was removed move to the main queue (otherwise no queue button or list shows them).
        var known = _settings.Current.Queues.Select(q => q.Id).ToHashSet();
        foreach (var item in _items.Where(i => !known.Contains(i.QueueId)).ToList())
        {
            item.QueueId = QueueSettings.MainId;
            Emit(Event.Changed, item);
            MarkDirty();
        }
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

    enum Event { Added, Changed, Removed, Completed, Failed, Synchronized }

    void Emit(Event kind, DownloadItem item)
    {
        var copy = item.Clone();
        _pending.Add(kind switch
        {
            Event.Added => () => ItemAdded?.Invoke(this, copy),
            Event.Changed => () => ItemChanged?.Invoke(this, copy),
            Event.Removed => () => ItemRemoved?.Invoke(this, copy),
            Event.Completed => () => DownloadCompleted?.Invoke(this, copy),
            Event.Synchronized => () => Synchronized?.Invoke(this, copy),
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
            if (item.State == DownloadState.Queued && !_settings.Current.StartQueuedOnLaunch) item.State = DownloadState.Paused;
            item.QueueId ??= QueueSettings.MainId;
            if (_settings.Current.Queue(item.QueueId) is null) item.QueueId = QueueSettings.MainId;
            item.Category ??= "Other";
            // Lists saved by older versions may hold a password in the link: move it to the secret store first, and
            // take it out of every text that may have copied the link (video titles were the link until looked up).
            string oldUrl = item.Url;
            string? password = null;
            if (Uri.TryCreate(item.Url, UriKind.Absolute, out var saved))
            {
                var clean = LinkCredentials.Strip(saved, out var credential);
                if (credential is not null)
                {
                    SaveCredential(item.Id, credential);
                    item.Url = clean.AbsoluteUri;
                    password = credential.Password;
                    _migratedCredentials = true;
                }
            }
            if (item.Title is { } title && (title == oldUrl || (saved is not null && title == saved.AbsoluteUri))) item.Title = item.Url;
            string? Clean(string? text)
            {
                if (text is null) return null;
                string redacted = LinkCredentials.Redact(text, password);
                if (redacted != text) _migratedCredentials = true;
                return redacted;
            }
            item.Title = Clean(item.Title) ?? "";
            item.Note = Clean(item.Note);
            item.Error = Clean(item.Error);
            item.Description = Clean(item.Description);
            if (string.IsNullOrEmpty(item.Title)) item.Title = item.FileName ?? item.Url;
            item.Folder ??= _settings.Current.DownloadFolder;
            if (item.Kind == DownloadKind.File && item.ResumeKey is null) item.ResumeKey = $"haul-{item.Id:N}";
            _items.Add(item);
        }
        long order = 0;
        foreach (var item in _items.OrderBy(i => i.Order)) item.Order = ++order;   // unique and dense
        _nextOrder = order;
        if (_migratedCredentials) SaveNow();   // the old file still has the passwords: rewrite it at once
    }

    bool _migratedCredentials;

    // MARK: Passwords in links

    void SaveCredential(Guid id, NetworkCredential credential)
    {
        try { DownloadCredentials.Save(id.ToString("N"), credential, _secrets); }
        catch (Exception) { /* Credential Manager unavailable: the download then needs a site login */ }
    }

    void DeleteCredential(Guid id)
    {
        DownloadCredentials.Delete(id.ToString("N"), _secrets);
    }

    /// <summary>The login kept for a download (from its link), for the engine or a probe. Never store or show it.</summary>
    public NetworkCredential? CredentialFor(Guid id)
    {
        return DownloadCredentials.Load(id.ToString("N"), _secrets);
    }

    /// <summary>
    /// The link to give the engine (or a probe): the stored link plus the password kept for this download, if any.
    /// Never store or show the result.
    /// </summary>
    public string LinkForRunning(DownloadItem item)
    {
        if (CredentialFor(item.Id) is not { } credential || !Uri.TryCreate(item.Url, UriKind.Absolute, out var url)) return item.Url;
        return LinkCredentials.WithCredential(url, credential).AbsoluteUri;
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
            _wakeTimer?.Dispose();
            _wakeTimer = null;
            foreach (var job in _jobs.Values) job.Cts.Cancel();
        }
    }
}
