using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Haul.Core;

/// <summary>
/// Downloads one file over several connections at once. Port of the Mac engine (SegmentedDownload.swift).
/// <list type="bullet">
/// <item>The file is split into ranges, each fetched on its <b>own HttpClient</b>, so every range gets its own TCP connection.</item>
/// <item><b>Dynamic re-splitting</b>: when a connection finishes its range it takes over the back half of the largest
/// range still in progress, so every connection stays busy until the end.</item>
/// <item>Bytes are written straight into a pre-sized (sparse) file with <see cref="RandomAccess.Write(SafeFileHandle, ReadOnlySpan{byte}, long)"/>; no merge step.</item>
/// <item>Progress is saved every second, so a paused, crashed or interrupted download resumes.</item>
/// <item><b>Adaptive connections</b>: start with one, double while it helps by at least 15%, back off when the server objects.</item>
/// </list>
/// <item>ftp:// and ftps:// links work the same way: each connection logs in and asks for its range with REST
/// (see SegmentedDownload.Ftp.cs).</item>
/// All shared state is guarded by <see cref="_lock"/>; network reads and disk writes happen outside it.
/// </summary>
public sealed partial class SegmentedDownload
{
    public sealed class Options
    {
        public int Connections { get; set; } = 8;
        /// <summary>Ranges are never split below twice this size.</summary>
        public long MinSegmentSize { get; set; } = 512 * 1024;
        /// <summary>Failed attempts a single connection may make before it is retired.</summary>
        public int MaxRetries { get; set; } = 8;
        public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Bytes per second for this download only, or null for no limit.</summary>
        public long? SpeedLimit { get; set; }
        /// <summary>Limiters shared with other downloads (per-download limit of a video's streams, total limit).</summary>
        public List<SpeedLimiter> Limiters { get; set; } = [];
        /// <summary>Caps connections to this server across all downloads sharing the gate. Null = no cap.</summary>
        public ConnectionGate? ConnectionGate { get; set; }
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
        /// <summary>Start with one connection and add more only while they make the download faster. False = open all at once.</summary>
        public bool Adaptive { get; set; } = true;
        /// <summary>Largest byte range asked for in one request (YouTube throttles big ones). Null = no cap.</summary>
        public long? MaxRequestSize { get; set; }
        /// <summary>Matches saved progress to this key instead of the URL, for links that expire (video sites). Size must still match.</summary>
        public string? ResumeKey { get; set; }
        /// <summary>With Adaptive, the connection count to start at (what worked last time on this site).</summary>
        public int? StartConnections { get; set; }
        /// <summary>
        /// A login for this download only (from its link; see <see cref="Http.StripUserInfo"/> and
        /// <see cref="Net.DownloadCredentials"/>): FTP login, and HTTP Basic/Digest on the link's own site only.
        /// </summary>
        public System.Net.NetworkCredential? Credential { get; set; }
        /// <summary>
        /// Resume check ignores Last-Modified (strong ETag if any, else size only). Null = the network setting
        /// <see cref="App.NetworkSettings.IgnoreModifiedTimeOnResume"/>.
        /// </summary>
        public bool? IgnoreModifiedTime { get; set; }
    }

    public Uri Url { get; }
    public string Destination { get; }
    public Options Settings { get; }
    /// <summary>Called about four times a second from a background thread, and once more at the end.</summary>
    public Action<DownloadProgress>? OnProgress { get; set; }
    public RemoteInfo? Info { get; private set; }
    /// <summary>The connection count that worked best, for remembering per site. Read after RunAsync.</summary>
    public int BestConnections { get { lock (_lock) return _learnedLevel; } }

    public string PartPath => Destination + ".haul";
    public string StatePath => Destination + ".haul-state";

    readonly Lock _lock = new();
    readonly TaskCompletionSource<string> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly SpeedLimiter[] _limiters;
    readonly string? _host;
    readonly bool _isFtp;

    SafeFileHandle? _file;
    List<Segment> _segments = [];
    readonly List<Worker> _workers = [];
    bool _rangeMode = true;
    bool _finished;
    bool _started;
    Exception? _lastError;
    int _learnedLevel = 1;
    int _ticks;

    // Speed measurement
    long _lastSampleBytes;
    long _lastSampleTime = Stopwatch.GetTimestamp();
    double _smoothedSpeed;

    // Adaptive connection count
    int _level = 1;              // connections we want right now
    int _maxLevel = 1;           // ceiling, lowered when the server pushes back
    int _nextWorkerId;
    (long Time, long Bytes)? _probeStart;
    long _probeReadyAt = Stopwatch.GetTimestamp();
    long _levelSetAt = Stopwatch.GetTimestamp();
    (int Level, double Speed)? _baseline;
    long? _holdUntil;
    double _holdSeconds = 10;

    // Speed limit
    long _throttledUntil;
    bool _limitedSinceProbe;
    bool _waitingForGate;

    sealed class Worker(int id, HttpClient? client)
    {
        public readonly int Id = id;
        /// <summary>The worker's own HTTP connection; null for FTP.</summary>
        public readonly HttpClient? Client = client;
        /// <summary>FTP control connection, opened on first use and kept for the worker's next ranges.</summary>
        public Net.FtpSession? Ftp;
        /// <summary>True once this connection has received file data (the ramp measures only flowing connections).</summary>
        public bool GotBytes;
        public readonly CancellationTokenSource Cts = new();
        public int? SegmentIndex;
        public long RequestEnd;
        public int Failures;
        public bool HoldsGateSlot;
        public bool Retired;
    }

    public SegmentedDownload(Uri url, string destination, Options? options = null)
    {
        Url = url;
        Destination = Path.GetFullPath(destination);
        Settings = options ?? new Options();
        _limiters = [.. (Settings.SpeedLimit is { } l ? [new SpeedLimiter(l)] : Array.Empty<SpeedLimiter>()), .. Settings.Limiters];
        _host = url.IsAbsoluteUri ? url.Host : null;
        _isFtp = Http.IsFtp(url);
    }

    // MARK: Public control

    /// <summary>
    /// Downloads the file and returns where it was saved. Throws <see cref="HaulException"/> with Kind Paused after
    /// <see cref="Pause"/> (or when <paramref name="cancellationToken"/> fires). Pass <paramref name="info"/> to skip probing.
    /// </summary>
    public async Task<string> RunAsync(RemoteInfo? info = null, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_started) throw new InvalidOperationException("A SegmentedDownload runs once; create a new one to resume.");
            _started = true;
        }
        await using var registration = cancellationToken.Register(Pause).ConfigureAwait(false);
        if (info is null)
        {
            try { info = await Prober.ProbeAsync(Url, Settings.Headers, Settings.Timeout, Settings.Credential, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw HaulException.Paused(); }
        }
        Info = info;
        lock (_lock) Begin(info);
        return await _done.Task.ConfigureAwait(false);
    }

    /// <summary>Stops and keeps the partial file so a new download of the same link resumes it.</summary>
    public void Pause() { lock (_lock) Stop(HaulException.Paused(), keepPartial: true); }

    /// <summary>Stops and deletes the partial file.</summary>
    public void Cancel() { lock (_lock) Stop(HaulException.Cancelled(), keepPartial: false); }

    // MARK: Start

    void Begin(RemoteInfo info)
    {
        if (_finished)
        {
            // Paused or cancelled while the server was being probed.
            _done.TrySetException(_lastError ?? HaulException.Paused());
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Destination)!);
        }
        catch (Exception e)
        {
            Stop(HaulException.IO(e.Message, e), keepPartial: false);
            return;
        }

        _rangeMode = info.AcceptsRanges && info.Size is not null;
        List<Segment>? resumed = _rangeMode ? LoadState(info) : null;
        if (resumed is null) TryDelete(PartPath);

        if (info.Size is { } total && total > 0)
        {
            long already = resumed?.Sum(s => s.Received) ?? 0;
            if (FileSystem.CheckRoom(Destination, total, already) is { } problem)
            {
                Stop(HaulException.IO(problem), keepPartial: resumed is not null);
                return;
            }
        }

        try
        {
            _file = File.OpenHandle(PartPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.Read | FileShare.Delete, FileOptions.None);
            if (info.Size == 0) { Complete(); return; }
            if (_rangeMode && info.Size is { } size)
            {
                FileSystem.TryMakeSparse(_file);
                if (RandomAccess.GetLength(_file) != size) RandomAccess.SetLength(_file, size);
            }
            else
            {
                RandomAccess.SetLength(_file, 0);
            }
        }
        catch (Exception e)
        {
            Stop(HaulException.IO(e.Message, e), keepPartial: false);
            return;
        }

        if (resumed is not null) _segments = resumed;
        else if (_rangeMode) _segments = Split(info.Size!.Value, Settings.Connections, Settings.MinSegmentSize);
        else _segments = [new Segment(0, info.Size is { } s ? s - 1 : long.MaxValue)];

        if (_segments.All(s => s.IsDone)) { Complete(); return; }

        _lastSampleBytes = ReceivedBytes;
        _maxLevel = _rangeMode ? Math.Max(1, Settings.Connections) : 1;
        SetLevel(Settings.Adaptive ? Settings.StartConnections ?? 1 : _maxLevel);
        _ = Task.Run(TimerLoop);
    }

    internal static List<Segment> Split(long size, int parts, long minSize)
    {
        long n = Math.Max(1, Math.Min(parts, size / Math.Max(1, minSize)));
        long chunk = size / n;
        var list = new List<Segment>((int)n);
        for (long i = 0; i < n; i++)
        {
            long start = i * chunk;
            list.Add(new Segment(start, i == n - 1 ? size - 1 : start + chunk - 1));
        }
        return list;
    }

    // MARK: Scheduling (call with _lock held)

    /// <summary>An unowned unfinished range if there is one; otherwise split the largest range in progress.</summary>
    int? NextSegment()
    {
        var owned = _workers.Where(w => w.SegmentIndex is not null).Select(w => w.SegmentIndex!.Value).ToHashSet();
        for (int i = 0; i < _segments.Count; i++)
            if (!_segments[i].IsDone && !owned.Contains(i)) return i;
        if (!_rangeMode) return null;
        return SplitLargest(_segments, owned, Settings.MinSegmentSize);
    }

    /// <summary>Splits the owned range with the most left at the midpoint of what is left; returns the new back half.</summary>
    internal static int? SplitLargest(List<Segment> segments, IEnumerable<int> owned, long minSegmentSize)
    {
        int? best = null;
        long bestRemaining = 0;
        foreach (int i in owned)
        {
            if (!segments[i].IsDone && segments[i].Remaining > bestRemaining) { best = i; bestRemaining = segments[i].Remaining; }
        }
        if (best is null || bestRemaining < 2 * minSegmentSize) return null;
        var segment = segments[best.Value];
        long middle = segment.Position + bestRemaining / 2;
        segments.Add(new Segment(middle, segment.End));
        segment.End = middle - 1;
        return segments.Count - 1;
    }

    /// <summary>Under a speed limit, ask for about half a second of data per request (see AGENTS.md §5, paced requests).</summary>
    long? PacedRequestSize
    {
        get
        {
            long rate = _limiters.Select(l => l.BytesPerSecond).Where(r => r > 0).DefaultIfEmpty(0).Min();
            if (rate <= 0) return null;
            long perWorker = rate / (2L * Math.Max(1, _workers.Count));
            return Math.Min(16L << 20, Math.Max(128L << 10, perWorker));
        }
    }

    bool Throttled => Stopwatch.GetTimestamp() < Volatile.Read(ref _throttledUntil);

    // MARK: Workers

    async Task WorkerLoop(Worker w, TimeSpan initialDelay)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            if (initialDelay > TimeSpan.Zero) await Task.Delay(initialDelay, w.Cts.Token).ConfigureAwait(false);
            while (true)
            {
                Uri target;
                long start, end;
                int index;
                string? validator;
                lock (_lock)
                {
                    if (_finished || w.Retired) return;
                    if (w.SegmentIndex is null)
                    {
                        int? next = NextSegment();
                        if (next is null) { Retire(w); CheckCompletion(); return; }
                        w.SegmentIndex = next;
                    }
                    index = w.SegmentIndex.Value;
                    var segment = _segments[index];
                    if (segment.IsDone) { w.SegmentIndex = null; continue; }
                    start = segment.Position;
                    end = segment.End;
                    // FTP asks for the rest of the range and stops itself (REST has no end), so no request caps.
                    if (_rangeMode && !_isFtp)
                    {
                        long? cap = Settings.MaxRequestSize is > 0 ? Settings.MaxRequestSize : null;
                        if (PacedRequestSize is { } paced) cap = Math.Min(cap ?? long.MaxValue, paced);
                        if (cap is { } c) end = Math.Min(end, start + c - 1);
                    }
                    w.RequestEnd = end;
                    target = Info!.FinalUrl;
                    validator = IgnoreModifiedTime ? Info.StrongETag : Info.IfRangeValidator;
                }

                await WaitWhileThrottled(w).ConfigureAwait(false);
                var outcome = await FetchAsync(w, target, index, start, end, validator, buffer).ConfigureAwait(false);

                TimeSpan delay = TimeSpan.Zero;
                lock (_lock)
                {
                    if (_finished || w.Retired) return;
                    switch (outcome.Result)
                    {
                        case FetchResult.SegmentDone:
                            w.SegmentIndex = null;
                            break;
                        case FetchResult.PieceDone:
                            break; // next piece of a capped range
                        case FetchResult.BodyEnded:
                            if (_rangeMode)
                            {
                                if (_segments[index].IsDone) w.SegmentIndex = null;
                                else if (_segments[index].Position > w.RequestEnd) { /* next piece */ }
                                else if (!Retry(w, HaulException.PrematureEnd(), out delay)) return;
                            }
                            else
                            {
                                long got = _segments[index].Position;
                                if (Info!.Size is { } size && got != size)
                                {
                                    if (!Retry(w, HaulException.PrematureEnd(), out delay)) return;
                                }
                                else
                                {
                                    _segments[index].End = got - 1;
                                    Complete();
                                    return;
                                }
                            }
                            break;
                        case FetchResult.Failed:
                            if (!Retry(w, outcome.Error!, out delay)) return;
                            break;
                        case FetchResult.Stopped:
                            return;
                    }
                }
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, w.Cts.Token).ConfigureAwait(false);
                    lock (_lock)
                    {
                        if (_finished || w.Retired) return;
                        if (!_rangeMode && w.SegmentIndex is { } i)
                        {
                            // No range support: the only way to retry is from the beginning.
                            _segments[i].Received = 0;
                            try { RandomAccess.SetLength(_file!, 0); } catch (Exception) { }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) { /* retired or stopped */ }
        catch (ObjectDisposedException) { /* stopped while finishing */ }
        catch (Exception e)
        {
            lock (_lock) Stop(e as HaulException ?? HaulException.IO(e.Message, e), keepPartial: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    enum FetchResult { SegmentDone, PieceDone, BodyEnded, Failed, Stopped }
    readonly record struct FetchOutcome(FetchResult Result, HaulException? Error = null);

    async Task<FetchOutcome> FetchAsync(Worker w, Uri target, int index, long start, long end, string? validator, byte[] buffer)
    {
        if (_isFtp) return await FetchFtpAsync(w, target, index, start, buffer).ConfigureAwait(false);
        // Ranges go straight to the final URL found by the probe; if a redirect led to another site, the browser's
        // Cookie/Authorization must not go there (same rule as RedirectHandler).
        using var request = Http.Request(target, Http.HeadersFor(Url, target, Settings.Headers));
        if (_rangeMode)
        {
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);
            if (validator is not null) request.Headers.TryAddWithoutValidation("If-Range", validator);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(w.Cts.Token);
        timeout.CancelAfter(Settings.Timeout);
        try
        {
            using var response = await w.Client!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (_rangeMode)
            {
                if (status == 206)
                {
                    string contentRange = Http.ContentRange(response) ?? "";
                    if (Http.ParseContentRangeStart(contentRange) != start)
                    {
                        lock (_lock) Stop(HaulException.UnexpectedRange(start, contentRange), keepPartial: true);
                        return new(FetchResult.Stopped);
                    }
                }
                else if (status == 200)
                {
                    // Either If-Range failed (the file changed) or the server dropped range support.
                    lock (_lock) Stop(HaulException.ServerIgnoredRange(), keepPartial: false);
                    return new(FetchResult.Stopped);
                }
                else
                {
                    return new(FetchResult.Failed, HaulException.BadStatus(status));
                }
            }
            else if (status is < 200 or >= 300)
            {
                return new(FetchResult.Failed, HaulException.BadStatus(status));
            }

            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            while (true)
            {
                timeout.CancelAfter(Settings.Timeout);
                int read = await body.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
                if (read == 0) return new(FetchResult.BodyEnded);

                long position, count;
                SafeFileHandle? file;
                lock (_lock)
                {
                    file = _file;
                    if (_finished || w.Retired || file is null) return new(FetchResult.Stopped);
                    var segment = _segments[index];
                    position = segment.Position;
                    count = read;
                    if (segment.End != long.MaxValue) count = Math.Min(count, segment.End - position + 1);
                }
                if (count > 0)
                {
                    // Outside the lock: this range belongs to this worker. A split only ever cuts at least
                    // 512 KB ahead of the current position, far beyond one 64 KB read.
                    try { RandomAccess.Write(file, buffer.AsSpan(0, (int)count), position); }
                    catch (ObjectDisposedException) { return new(FetchResult.Stopped); }
                    catch (Exception e)
                    {
                        lock (_lock) Stop(HaulException.IO(e.Message, e), keepPartial: true);
                        return new(FetchResult.Stopped);
                    }
                }

                bool segmentDone, pieceDone;
                lock (_lock)
                {
                    if (_finished || w.Retired) return new(FetchResult.Stopped);
                    var segment = _segments[index];
                    segment.Received += count;
                    w.Failures = 0;
                    w.GotBytes = true;
                    ApplySpeedLimit(count);
                    segmentDone = _rangeMode && segment.IsDone;
                    pieceDone = _rangeMode && segment.Position > w.RequestEnd;
                }
                // This range is finished (possibly early, because another connection took its tail).
                if (segmentDone) return new(FetchResult.SegmentDone);
                if (pieceDone) return new(FetchResult.PieceDone);
                await WaitWhileThrottled(w).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (w.Cts.IsCancellationRequested)
        {
            return new(FetchResult.Stopped);
        }
        catch (OperationCanceledException)
        {
            return new(FetchResult.Failed, HaulException.Network("The server stopped sending data (timed out)."));
        }
        catch (HttpRequestException e)
        {
            return new(FetchResult.Failed, Http.NetworkError(e));
        }
        catch (IOException e)
        {
            return new(FetchResult.Failed, Http.NetworkError(e));
        }
    }

    async Task WaitWhileThrottled(Worker w)
    {
        while (true)
        {
            long until = Volatile.Read(ref _throttledUntil);
            var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), until);
            if (wait <= TimeSpan.Zero) return;
            await Task.Delay(wait, w.Cts.Token).ConfigureAwait(false);
        }
    }

    // MARK: Errors and retries (call with _lock held)

    /// <summary>Returns false when the worker must stop (retired or the download stopped), else the delay before retrying.</summary>
    bool Retry(Worker w, HaulException error, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        if (_finished) return false;
        _lastError = error;
        w.Failures++;

        if (_workers.Count > 1)
        {
            // Other connections are still working, so this is most likely the server limiting how many
            // connections it accepts. Drop this one and stop growing past what works.
            _maxLevel = Math.Max(1, _workers.Count - 1);
            _learnedLevel = Math.Min(_learnedLevel, _maxLevel);
            _level = Math.Min(_level, _maxLevel);
            _baseline = null;
            _holdUntil = Stopwatch.GetTimestamp() + Ticks(_holdSeconds);
            _holdSeconds = Math.Min(120, _holdSeconds * 2);
            _probeStart = null;
            Retire(w);
            return false;
        }
        if (w.Failures > Settings.MaxRetries)
        {
            Stop(error, keepPartial: true);
            return false;
        }
        delay = Backoff(w.Failures);
        return true;
    }

    static TimeSpan Backoff(int failures) => TimeSpan.FromSeconds(Math.Min(30, 0.5 * Math.Pow(2, Math.Max(0, failures - 1))));

    // MARK: Adaptive connections (call with _lock held)

    void SetLevel(int target)
    {
        _level = Math.Max(1, Math.Min(target, _maxLevel));
        GrowWorkers();
        if (_waitingForGate && Settings.Adaptive)
        {
            // The per-server cap allows fewer; measure what we actually have.
            _level = Math.Max(1, _workers.Count);
        }
        while (_workers.Count > _level) Retire(_workers[^1]);
        // Measure the new level once its connections have had a moment to get going (see EvaluateLevel).
        _levelSetAt = Stopwatch.GetTimestamp();
        _probeReadyAt = _levelSetAt + Ticks(0.25);
        _probeStart = null;
    }

    /// <summary>Opens connections until there are _level of them, as far as the per-server cap allows.</summary>
    void GrowWorkers()
    {
        _waitingForGate = false;
        while (_workers.Count < _level && !_finished)
        {
            var worker = AddWorker(force: _workers.Count == 0);
            if (worker is null) { _waitingForGate = true; break; }
            worker.SegmentIndex = NextSegment();
            if (worker.SegmentIndex is null)
            {
                // Nothing left worth splitting; no point opening more connections.
                Retire(worker);
                CheckCompletion();
                break;
            }
            Launch(worker, TimeSpan.Zero);
        }
    }

    Worker? AddWorker(bool force)
    {
        var gate = Settings.ConnectionGate;
        if (gate is not null && !gate.Acquire(_host, force)) return null;
        var worker = new Worker(_nextWorkerId++, _isFtp ? null : Http.CreateClient(Settings.Timeout, Settings.Credential, Url)) { HoldsGateSlot = gate is not null };
        _workers.Add(worker);
        return worker;
    }

    void Launch(Worker worker, TimeSpan delay) => _ = Task.Run(() => WorkerLoop(worker, delay));

    void ReleaseGateSlot(Worker w)
    {
        if (!w.HoldsGateSlot) return;
        w.HoldsGateSlot = false;
        Settings.ConnectionGate?.Release(_host);
    }

    void Retire(Worker w)
    {
        if (w.Retired) return;
        w.Retired = true;
        w.SegmentIndex = null;
        w.Cts.Cancel();
        w.Client?.Dispose();
        w.Ftp?.Dispose();
        ReleaseGateSlot(w);
        _workers.Remove(w);
        if (_workers.Count == 0 && !_finished && !_segments.All(s => s.IsDone))
        {
            // Always keep at least one connection going.
            var fresh = AddWorker(force: true)!;
            fresh.Failures = w.Failures;
            Launch(fresh, Backoff(w.Failures));
        }
    }

    /// <summary>
    /// Doubles the connection count while each doubling makes the download meaningfully faster; goes
    /// back to the previous count when it doesn't, and tries again later.
    /// </summary>
    void EvaluateLevel()
    {
        if (!Settings.Adaptive || !_rangeMode || Throttled) return;
        long now = Stopwatch.GetTimestamp();
        if (_limitedSinceProbe)
        {
            // The speed limit, not the connection count, holds the download back: more connections won't help.
            _limitedSinceProbe = false;
            _probeStart = null;
            return;
        }
        if (_holdUntil is { } hold && now < hold) return;
        if (now < _probeReadyAt) return;
        if (_probeStart is not { } start)
        {
            // New connections need a TCP (+TLS, + FTP login) round trip or more before data flows; measuring before
            // that makes a doubling look useless (seen on slow CI and high-latency links). Start the measurement
            // once every connection has received data, or after 3 s with whatever is flowing by then.
            bool allFlowing = _workers.TrueForAll(w => w.GotBytes);
            if (!allFlowing && Stopwatch.GetElapsedTime(_levelSetAt, now).TotalSeconds < MaxWaitForFirstBytes) return;
            _probeStart = (now, ReceivedBytes);
            return;
        }
        double seconds = Stopwatch.GetElapsedTime(start.Time, now).TotalSeconds;
        if (seconds < MeasureSeconds) return;
        double speed = (ReceivedBytes - start.Bytes) / seconds;
        _probeStart = null;

        if (_baseline is { } b && _level > b.Level && speed < b.Speed * 1.15)
        {
            // More connections did not help (or made it worse): go back and wait before retrying.
            SetLevel(b.Level);
            _learnedLevel = b.Level;
            _holdUntil = now + Ticks(_holdSeconds);
            _holdSeconds = Math.Min(120, _holdSeconds * 2);
            _baseline = null;
            return;
        }
        _holdUntil = null;
        _baseline = (_level, speed);
        _learnedLevel = _level;
        if (_level < _maxLevel) SetLevel(_level * 2);
    }

    const double MaxWaitForFirstBytes = 3.0;
    const double MeasureSeconds = 1.0;

    static long Ticks(double seconds) => (long)(seconds * Stopwatch.Frequency);

    // MARK: Speed limit (call with _lock held)

    void ApplySpeedLimit(long count)
    {
        if (_limiters.Length == 0) return;
        // Every limiter must count the bytes, so no short-circuiting.
        TimeSpan wait = TimeSpan.Zero;
        foreach (var limiter in _limiters)
        {
            var w = limiter.Consume(count);
            if (w > wait) wait = w;
        }
        if (wait <= TimeSpan.Zero) return;
        _limitedSinceProbe = true;
        if (Throttled) return;
        Volatile.Write(ref _throttledUntil, Stopwatch.GetTimestamp() + Ticks(wait.TotalSeconds));
    }

    // MARK: Progress, state, completion

    long ReceivedBytes
    {
        get
        {
            long sum = 0;
            foreach (var s in _segments) sum += s.Received;
            return sum;
        }
    }

    async Task TimerLoop()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            DownloadProgress progress;
            lock (_lock)
            {
                if (_finished) return;
                _ticks++;
                SampleSpeed();
                progress = Snapshot();
                EvaluateLevel();
                if (_ticks % 4 == 0)
                {
                    SaveState();
                    // Fixed connection count: pick up server slots other downloads have freed.
                    if (_waitingForGate && !Settings.Adaptive) GrowWorkers();
                }
            }
            Emit(progress);
        }
    }

    void SampleSpeed()
    {
        long now = Stopwatch.GetTimestamp();
        double dt = Stopwatch.GetElapsedTime(_lastSampleTime, now).TotalSeconds;
        if (dt <= 0) return;
        long bytes = ReceivedBytes;
        double instant = (bytes - _lastSampleBytes) / dt;
        _smoothedSpeed = _smoothedSpeed == 0 ? instant : 0.3 * instant + 0.7 * _smoothedSpeed;
        _lastSampleBytes = bytes;
        _lastSampleTime = now;
    }

    DownloadProgress Snapshot()
    {
        var active = _workers.Where(w => w.SegmentIndex is not null).Select(w => w.SegmentIndex!.Value).ToHashSet();
        var segments = _segments.Select((s, i) => new SegmentSnapshot(s.Start, s.End, s.Received, active.Contains(i))).ToArray();
        return new DownloadProgress(ReceivedBytes, Info?.Size, _smoothedSpeed, active.Count, segments);
    }

    void Emit(DownloadProgress progress)
    {
        try { OnProgress?.Invoke(progress); } catch (Exception) { /* a UI callback must never break the download */ }
    }

    List<Segment>? LoadState(RemoteInfo info)
    {
        try
        {
            if (!File.Exists(PartPath) || !File.Exists(StatePath)) return null;
            var state = JsonSerializer.Deserialize(File.ReadAllBytes(StatePath), StateJson.Default.PersistedState);
            if (state is null || state.Size != info.Size || state.Segments.Count == 0) return null;
            // A resume key replaces only the "same URL" check (signed links expire, "Refresh download address"
            // swaps the link); the file must still be unchanged on the server, or old and new bytes would mix.
            if (Settings.ResumeKey is { } key) { if (state.Key != key) return null; }
            else if (!SameUrl(state.Url, info.OriginalUrl)) return null;
            if (IgnoreModifiedTime)
            {
                // IDM's "ignore modification time": only a strong ETag on both sides can veto; else the size decides.
                if (RemoteInfo.Strong(state.ETag) is { } oldStrong && info.StrongETag is { } newStrong && oldStrong != newStrong) return null;
            }
            else
            {
                if (state.ETag is { } oldTag && info.ETag is { } newTag && oldTag != newTag) return null;
                if (state.ETag is null && state.LastModified is { } oldDate && info.LastModified is { } newDate && oldDate != newDate) return null;
            }
            // Never trust a state that doesn't describe this file exactly.
            if (state.Segments.Any(s => s.Start < 0 || s.Received < 0 || s.End >= info.Size || s.Start + s.Received > s.End + 1)) return null;
            return state.Segments;
        }
        catch (Exception) { return null; }
    }

    bool IgnoreModifiedTime => Settings.IgnoreModifiedTime ?? Net.NetworkConfig.Current.Settings.IgnoreModifiedTimeOnResume;

    /// <summary>The link without "user:password@", so a password in an ftp:// link never lands in the state file.</summary>
    internal static string SafeUrl(Uri url) =>
        url.IsAbsoluteUri && url.UserInfo.Length > 0
            ? new UriBuilder(url) { UserName = "", Password = "" }.Uri.AbsoluteUri
            : url.AbsoluteUri;

    static bool SameUrl(string saved, Uri current) =>
        Uri.TryCreate(saved, UriKind.Absolute, out var u) && Uri.Compare(new Uri(SafeUrl(u)), new Uri(SafeUrl(current)),
            UriComponents.AbsoluteUri, UriFormat.UriEscaped, StringComparison.Ordinal) == 0;

    void SaveState()
    {
        if (!_rangeMode || Info is null || _segments.Count == 0) return;
        var state = new PersistedState
        {
            Url = SafeUrl(Info.OriginalUrl),
            Key = Settings.ResumeKey,
            Size = Info.Size,
            ETag = Info.ETag,
            LastModified = Info.LastModified,
            Segments = _segments.Select(s => new Segment(s.Start, s.End, s.Received)).ToList(),
        };
        try
        {
            string temp = StatePath + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(state, StateJson.Default.PersistedState));
            File.Move(temp, StatePath, overwrite: true);
        }
        catch (Exception) { /* next second's save will try again */ }
    }

    void CheckCompletion()
    {
        if (!_rangeMode || _finished || !_segments.All(s => s.IsDone)) return;
        Complete();
    }

    void Complete()
    {
        if (_finished) return;
        SampleSpeed();
        var progress = Snapshot();
        Teardown();
        _ = Task.Run(async () =>
        {
            Emit(progress);
            try
            {
                if (!File.Exists(PartPath)) File.WriteAllBytes(PartPath, []);
                string target = FileNames.Unique(Destination);
                await FileSystem.MoveWithRetryAsync(PartPath, target).ConfigureAwait(false);
                TryDelete(StatePath);
                _done.TrySetResult(target);
            }
            catch (Exception e)
            {
                _done.TrySetException(HaulException.IO(e.Message, e));
            }
        });
    }

    void Stop(HaulException error, bool keepPartial)
    {
        // Already completed or stopped: a late error from a connection that was shutting down must not
        // overwrite the real result.
        if (_finished) return;
        _lastError = error;
        if (keepPartial) SaveState();
        var progress = Snapshot();
        Teardown();
        _ = Task.Run(async () =>
        {
            Emit(progress);
            if (!keepPartial)
            {
                // A write may still hold the file for a moment on Windows.
                for (int i = 0; i < 20 && (File.Exists(PartPath) || File.Exists(StatePath)); i++)
                {
                    TryDelete(PartPath);
                    TryDelete(StatePath);
                    if (File.Exists(PartPath)) await Task.Delay(100).ConfigureAwait(false);
                }
            }
            _done.TrySetException(error);
        });
    }

    void Teardown()
    {
        _finished = true;
        foreach (var w in _workers.ToArray())
        {
            w.Retired = true;
            w.SegmentIndex = null;
            w.Cts.Cancel();
            w.Client?.Dispose();
            w.Ftp?.Dispose();
            ReleaseGateSlot(w);
        }
        _workers.Clear();
        _file?.Dispose();
        _file = null;
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { }
    }
}
