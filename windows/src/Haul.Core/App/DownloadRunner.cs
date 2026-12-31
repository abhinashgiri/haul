namespace Haul.Core.App;

/// <summary>Everything a runner needs to perform one download. Built by the store when it starts an item.</summary>
public sealed class DownloadJob
{
    /// <summary>A copy of the item as it was when it started.</summary>
    public required DownloadItem Item { get; init; }
    public required int Connections { get; init; }
    public required bool Adaptive { get; init; }
    /// <summary>The download's own limiter first, then the total limiter shared by all downloads. Rates change live.</summary>
    public required IReadOnlyList<SpeedLimiter> Limiters { get; init; }
    public required ConnectionGate Gate { get; init; }
    /// <summary>Connections remembered for a host (HostMemory), or null.</summary>
    public required Func<Uri, int?> RememberedConnections { get; init; }
    /// <summary>The download's own login (typed into its link as user:password@, kept in the secret store), or null.</summary>
    public System.Net.NetworkCredential? Credential { get; init; }
    /// <summary>Progress and discoveries (video title, quality…). Safe to call from any thread, as often as wanted.</summary>
    public required Action<RunnerUpdate> Report { get; init; }
}

/// <summary>What a runner tells the store while working. Null fields mean "unchanged".</summary>
public sealed record RunnerUpdate
{
    public DownloadPhase Phase { get; init; } = DownloadPhase.Downloading;
    public long Received { get; init; }
    public long? Total { get; init; }
    public double BytesPerSecond { get; init; }
    public int Connections { get; init; }
    public IReadOnlyList<SegmentSnapshot>? Segments { get; init; }
    public string? Title { get; init; }
    public string? QualityId { get; init; }
    public string? QualityLabel { get; init; }
    public string? VideoId { get; init; }
    public string? Thumbnail { get; init; }
    public string? Note { get; init; }
}

/// <param name="SavedPath">Where the finished file is.</param>
/// <param name="BestConnections">For adaptive file downloads: the connection count that worked best (HostMemory).</param>
/// <param name="Remote">For files: what the server said (validators for synchronization, resume support).</param>
public sealed record DownloadResult(string SavedPath, int? BestConnections = null, RemoteInfo? Remote = null);

/// <summary>
/// Performs downloads for <see cref="DownloadStore"/>. The real one is <see cref="EngineRunner"/>; tests use fakes.
/// </summary>
public interface IDownloadRunner
{
    /// <summary>
    /// Downloads and returns the saved file. When <paramref name="stop"/> fires, stop soon keeping partial data
    /// (throw <see cref="HaulException"/> Paused or <see cref="OperationCanceledException"/>).
    /// </summary>
    Task<DownloadResult> RunAsync(DownloadJob job, CancellationToken stop);

    /// <summary>Deletes what a stopped download left behind (the item was removed).</summary>
    void DeletePartialFiles(DownloadItem item);
}

/// <summary>The real runner: <see cref="SegmentedDownload"/> for files, <see cref="MediaDownload"/> for videos.</summary>
public sealed class EngineRunner(MediaLookups? lookups = null) : IDownloadRunner
{
    /// <summary>Shared with the Add dialog, so the video it just looked up isn't looked up again.</summary>
    readonly MediaLookups _lookups = lookups ?? MediaLookups.Shared;

    public async Task<DownloadResult> RunAsync(DownloadJob job, CancellationToken stop)
    {
        var item = job.Item;
        var url = new Uri(item.Url);
        DownloadResult result = item.Kind == DownloadKind.File
            ? await RunFileAsync(job, url, stop).ConfigureAwait(false)
            : await RunVideoAsync(job, url, stop).ConfigureAwait(false);
        Uri.TryCreate(item.Referrer, UriKind.Absolute, out var referrer);
        FileSystem.AddMarkOfTheWeb(result.SavedPath, url, referrer);
        return result;
    }

    static async Task<DownloadResult> RunFileAsync(DownloadJob job, Uri url, CancellationToken stop)
    {
        var item = job.Item;
        var options = new SegmentedDownload.Options
        {
            Connections = job.Connections,
            Adaptive = job.Adaptive,
            Limiters = [.. job.Limiters],
            ConnectionGate = job.Gate,
            ResumeKey = item.ResumeKey,
            StartConnections = job.RememberedConnections(url),
            Credential = job.Credential,
        };
        foreach (var (k, v) in item.RequestHeaders()) options.Headers[k] = v;
        string name = item.FileName ?? FileNames.Sanitize(url.Segments.LastOrDefault() ?? "download");
        // Unfinished data may live in the temporary folder; the finished file then moves to its real folder.
        string workFolder = item.PartialFolder is { Length: > 0 } pf ? pf : item.Folder;
        Directory.CreateDirectory(workFolder);
        var engine = new SegmentedDownload(url, Path.Combine(workFolder, name), options)
        {
            OnProgress = p => job.Report(new RunnerUpdate
            {
                Phase = DownloadPhase.Downloading,
                Received = p.Received,
                Total = p.Total,
                BytesPerSecond = p.BytesPerSecond,
                Connections = p.ActiveConnections,
                Segments = p.Segments,
            }),
        };
        string saved = await engine.RunAsync(cancellationToken: stop).ConfigureAwait(false);
        if (!SameFolder(workFolder, item.Folder))
        {
            Directory.CreateDirectory(item.Folder);
            string final = FileNames.Unique(Path.Combine(item.Folder, Path.GetFileName(saved)));
            await FileSystem.MoveWithRetryAsync(saved, final).ConfigureAwait(false);
            saved = final;
        }
        return new DownloadResult(saved, job.Adaptive ? engine.BestConnections : null, engine.Info);
    }

    internal static bool SameFolder(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    async Task<DownloadResult> RunVideoAsync(DownloadJob job, Uri url, CancellationToken stop)
    {
        var item = job.Item;
        job.Report(new RunnerUpdate { Phase = DownloadPhase.LookingUp, Note = "Looking up the video…" });
        MediaInfo info;
        try { info = await _lookups.GetAsync(url, cancellationToken: stop).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw HaulException.Paused(); }
        stop.ThrowIfCancellationRequested();
        var choices = QualityPicker.Options(info);
        var option = choices.FirstOrDefault(o => o.Id == item.QualityId)
            ?? QualityPicker.Match(item.QualityId ?? "", choices)
            ?? QualityPicker.DefaultOption(choices)
            ?? throw HaulException.Tool("No downloadable formats on this page.");
        job.Report(new RunnerUpdate
        {
            Phase = DownloadPhase.Downloading,
            Title = info.DisplayTitle,
            QualityId = option.Id,
            QualityLabel = option.Label,
            VideoId = info.Id,
            Thumbnail = info.Thumbnail,
            Total = option.EstimatedSize,
        });
        Uri? streamUrl = Uri.TryCreate(option.Video?.Url ?? option.Audio?.Url, UriKind.Absolute, out var s) ? s : null;
        var media = new MediaDownload(info, option, item.Folder, job.Connections)
        {
            Adaptive = job.Adaptive,
            Limiters = [.. job.Limiters],
            ConnectionGate = job.Gate,
            Refresh = (refused, token) => _lookups.RefreshAsync(url, refused, cancellationToken: token),
            StartConnections = job.RememberedConnections(streamUrl ?? url),
            OnProgress = p => job.Report(p.Phase switch
            {
                MediaDownload.Phase.Downloading => new RunnerUpdate
                {
                    Phase = DownloadPhase.Downloading,
                    Received = p.Received,
                    Total = p.Total,
                    BytesPerSecond = p.BytesPerSecond,
                    Connections = p.Connections,
                },
                MediaDownload.Phase.Merging => new RunnerUpdate { Phase = DownloadPhase.Merging, Note = "Joining video and audio…" },
                _ => new RunnerUpdate { Phase = DownloadPhase.Converting, Note = "Converting to MP3…" },
            }),
        };
        try { return new DownloadResult(await media.RunAsync(stop).ConfigureAwait(false)); }
        catch (HaulException e) when (e.Kind is not (HaulErrorKind.Paused or HaulErrorKind.Cancelled))
        {
            _lookups.Forget(media.Info);   // "Try again" starts with a new lookup
            throw;
        }
    }

    public void DeletePartialFiles(DownloadItem item)
    {
        try
        {
            if (item.Kind == DownloadKind.File && item.FileName is { } name)
            {
                string dest = Path.Combine(item.PartialFolder is { Length: > 0 } pf ? pf : item.Folder, name);
                File.Delete(dest + ".haul");
                File.Delete(dest + ".haul-state");
            }
            else if (item.Kind == DownloadKind.Video && item.VideoId is { } id && item.QualityId is { } q)
            {
                string work = Path.Combine(item.Folder, ".haul-media", FileNames.Sanitize($"{id}-{q}"));
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
                string parent = Path.Combine(item.Folder, ".haul-media");
                if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
            }
        }
        catch (Exception) { /* best effort */ }
    }
}

/// <summary>
/// Windows-only things the app does for the store; the WPF app implements it (tests use a fake).
/// Calls may come from any thread.
/// </summary>
public interface ISystemActions
{
    /// <summary>Keep the PC awake while downloading (SetThreadExecutionState); false when nothing runs.</summary>
    void KeepAwake(bool on);

    /// <summary>
    /// A queue finished and its "when done" says to sleep / hibernate / shut down / close Haul / run a program. Never
    /// called with <see cref="WhenDoneAction.Nothing"/>, nor when the user stopped the queue. The UI may show a short
    /// countdown the user can cancel.
    /// </summary>
    void PerformWhenDone(WhenDoneRequest request);

    /// <summary>Ask Windows' antivirus to check a finished file (IAttachmentExecute::Save). Fire and forget.</summary>
    void ScanFile(string path, string sourceUrl, string? referrer);

    /// <summary>Move a finished file to the Recycle Bin ("Remove and delete file"). Return false if it couldn't.</summary>
    bool RecycleFile(string path);
}

/// <summary>What a finished queue asks for (see <see cref="ISystemActions.PerformWhenDone"/>).</summary>
public sealed record WhenDoneRequest(WhenDoneAction Action, string QueueId, string QueueName, string? Program = null, string? Arguments = null);
