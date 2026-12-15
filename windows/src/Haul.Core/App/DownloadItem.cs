using System.Text.Json.Serialization;

namespace Haul.Core.App;

public enum DownloadKind { File, Video }

/// <summary>
/// Where a download is in its life. <c>Queued</c> starts by itself when a slot is free; <c>Scheduled</c> waits for
/// its queue to be started (by the scheduler or "Start queue"); <c>Paused</c> waits for the user.
/// </summary>
public enum DownloadState { Queued, Running, Paused, Done, Failed, Scheduled }

/// <summary>What a running download is doing right now (not saved).</summary>
public enum DownloadPhase { None, LookingUp, Downloading, Merging, Converting }

/// <summary>Queue priority: High items start before Normal ones, Normal before Low; same priority goes by order.</summary>
public enum DownloadPriority { High, Normal, Low }

/// <summary>How a download that will replace an existing file was started.</summary>
public enum ReplaceMode
{
    /// <summary>"Redownload" or "Overwrite" in the file-exists box: the new file replaces the old one when it is complete.</summary>
    Overwrite,
    /// <summary>The synchronization check found a newer version on the server.</summary>
    SyncUpdate,
}

/// <summary>
/// "Keep this file up to date" (IDM's synchronization queue): options and what the last check found. Immutable, so
/// item copies can share it.
/// </summary>
public sealed record SyncInfo
{
    public bool Enabled { get; init; } = true;
    /// <summary>Minutes between checks; null = Settings › Synchronization (an interval, or its schedule).</summary>
    public int? IntervalMinutes { get; init; }
    /// <summary>Keep the previous version when the file changes; null = Settings.</summary>
    public bool? KeepBackup { get; init; }
    public DateTimeOffset? LastChecked { get; init; }
    /// <summary>When a changed version was last downloaded.</summary>
    public DateTimeOffset? LastChanged { get; init; }
    /// <summary>What the last check found, in words ("Up to date", "Changed on the server", "Check failed: …").</summary>
    public string? LastResult { get; init; }
    /// <summary>True when the last check couldn't reach the server or the server gives nothing to compare.</summary>
    public bool LastCheckFailed { get; init; }
}

/// <summary>
/// One row in the download list. Saved in <c>downloads.json</c>. The store hands out copies
/// (<see cref="Clone"/>), so a copy never changes under the UI; listen to the store's events for new copies.
/// </summary>
public sealed class DownloadItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DownloadKind Kind { get; set; } = DownloadKind.File;
    /// <summary>The link being downloaded (a file, or a video page for <see cref="DownloadKind.Video"/>).</summary>
    public string Url { get; set; } = "";
    /// <summary>Shown in the list: the file name, or the video title once known.</summary>
    public string Title { get; set; } = "";
    /// <summary>The folder the file is saved in (already routed by category).</summary>
    public string Folder { get; set; } = "";
    /// <summary>Files: the name to save as. Videos: null until finished.</summary>
    public string? FileName { get; set; }
    /// <summary>Full path of the finished file.</summary>
    public string? SavedPath { get; set; }
    /// <summary>Total size in bytes, when known (estimated for videos until finished).</summary>
    public long? Size { get; set; }
    public long Received { get; set; }
    public DownloadState State { get; set; } = DownloadState.Queued;
    public string? Error { get; set; }

    /// <summary>Videos: which quality to fetch (QualityOption.Id, e.g. "1080p60" or "audio-mp3").</summary>
    public string? QualityId { get; set; }
    public string? QualityLabel { get; set; }
    /// <summary>Videos: the site's id for the video, once looked up (its streams resume by "videoId-formatId").</summary>
    public string? VideoId { get; set; }
    public string? Thumbnail { get; set; }
    /// <summary>
    /// Files: the key the engine stores with the partial file, so the download resumes even when its link changes
    /// ("Refresh download address", expiring signed links). Set when the item is added.
    /// </summary>
    public string? ResumeKey { get; set; }

    /// <summary>Category name (one of <see cref="AppSettings.Categories"/>, e.g. "Video", "Programs").</summary>
    public string Category { get; set; } = "Other";
    public string QueueId { get; set; } = QueueSettings.MainId;
    public DownloadPriority Priority { get; set; } = DownloadPriority.Normal;
    /// <summary>Position in its queue; lower starts first (after priority).</summary>
    public long Order { get; set; }

    /// <summary>Connections for this download only; null (or 0) = Settings.</summary>
    public int? ConnectionLimit { get; set; }
    /// <summary>KB/s for this download only; null = Settings, 0 = no limit.</summary>
    public int? SpeedLimitKB { get; set; }

    public string? Referrer { get; set; }
    public string? Cookies { get; set; }
    public string? UserAgent { get; set; }
    /// <summary>Any other request headers to send.</summary>
    public Dictionary<string, string>? Headers { get; set; }

    public DateTimeOffset Added { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? Finished { get; set; }

    /// <summary>The user's own note (Properties).</summary>
    public string? Description { get; set; }
    /// <summary>Files: whether the server accepts split/resumed downloads (null = not known yet).</summary>
    public bool? Resumable { get; set; }
    /// <summary>Files: the server's validators for the downloaded version (synchronization compares them).</summary>
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    /// <summary>Videos of one playlist share a group (shown together; pause/resume the whole group).</summary>
    public string? GroupId { get; set; }
    public string? GroupTitle { get; set; }
    /// <summary>Where unfinished data is kept (Settings › temporary folder when added); null = <see cref="Folder"/>.</summary>
    public string? PartialFolder { get; set; }
    /// <summary>Null = not kept up to date.</summary>
    public SyncInfo? Sync { get; set; }
    /// <summary>Set while a new version is downloading to replace the existing file (atomically, when complete).</summary>
    public ReplaceMode? Replace { get; set; }
    /// <summary>Automatic tries used since the last success or user action (see <see cref="QueueSettings.RetryCount"/>).</summary>
    public int RetryCount { get; set; }
    /// <summary>A failed download that will be tried again by itself at this time; null = not waiting to retry.</summary>
    public DateTimeOffset? RetryAt { get; set; }

    /// <summary>Per-connection progress for the segment bar; kept after pausing so the bar still shows what's done.</summary>
    public List<SegmentSnapshot>? Segments { get; set; }

    // Live values, not saved.
    [JsonIgnore] public DownloadPhase Phase { get; set; }
    [JsonIgnore] public double BytesPerSecond { get; set; }
    [JsonIgnore] public TimeSpan? Eta { get; set; }
    [JsonIgnore] public int Connections { get; set; }
    /// <summary>Short status text such as "Looking up the video…" or "Joining video and audio…".</summary>
    [JsonIgnore] public string? Note { get; set; }

    [JsonIgnore] public double? Fraction => State == DownloadState.Done ? 1 : Size is > 0 ? Math.Min(1, (double)Received / Size.Value) : null;
    [JsonIgnore] public string DisplayName => SavedPath is { } p ? Path.GetFileName(p) : FileName ?? Title;
    [JsonIgnore] public bool IsActive => State == DownloadState.Running;
    [JsonIgnore] public bool KeepsInSync => Sync is { Enabled: true };
    [JsonIgnore] public bool WaitingToRetry => State == DownloadState.Failed && RetryAt is not null;

    /// <summary>"Retrying in 25 s (2/5)" while waiting to retry, else null.</summary>
    public string? RetryText(DateTimeOffset now, int maxTries) =>
        RetryAt is not { } at || State != DownloadState.Failed ? null
        : $"Retrying in {RetryPolicy.Wait(at - now)} ({RetryCount}/{Math.Max(maxTries, RetryCount)})";
    /// <summary>Full path of the file: where it was saved, or where it will be.</summary>
    [JsonIgnore] public string TargetPath => SavedPath ?? Path.Combine(Folder, FileName ?? Title);
    [JsonIgnore] public string? Host => Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Host.ToLowerInvariant() : null;

    /// <summary>All request headers for this download: Referer, Cookie, User-Agent and any others.</summary>
    public Dictionary<string, string> RequestHeaders()
    {
        var h = new Dictionary<string, string>(Headers ?? [], StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(Referrer)) h["Referer"] = Referrer;
        if (!string.IsNullOrEmpty(Cookies)) h["Cookie"] = Cookies;
        if (!string.IsNullOrEmpty(UserAgent)) h["User-Agent"] = UserAgent;
        return h;
    }

    public DownloadItem Clone()
    {
        var copy = (DownloadItem)MemberwiseClone();
        if (Headers is not null) copy.Headers = new Dictionary<string, string>(Headers);
        if (Segments is not null) copy.Segments = [.. Segments];
        return copy;
    }
}

/// <summary>What <see cref="DownloadStore.Add"/> needs. Only <see cref="Url"/> is required.</summary>
public sealed record AddRequest
{
    public required string Url { get; init; }
    public DownloadKind Kind { get; init; } = DownloadKind.File;
    /// <summary>Files: name to save as (cleaned and made unique). Default: the last part of the link.</summary>
    public string? FileName { get; init; }
    /// <summary>Folder to save in. Null = Settings' folder, routed by category.</summary>
    public string? Folder { get; init; }
    public string? Title { get; init; }
    public long? Size { get; init; }
    public string? QualityId { get; init; }
    public string? QualityLabel { get; init; }
    public string? VideoId { get; init; }
    public string? Thumbnail { get; init; }
    /// <summary>Category chosen by the user. Null = decided from the file name / media kind.</summary>
    public string? Category { get; init; }
    public string? QueueId { get; init; }
    public DownloadPriority Priority { get; init; } = DownloadPriority.Normal;
    /// <summary>false = "Download later": the item waits (Scheduled) until its queue starts.</summary>
    public bool Start { get; init; } = true;
    public int? ConnectionLimit { get; init; }
    public int? SpeedLimitKB { get; init; }
    public string? Referrer { get; init; }
    public string? Cookies { get; init; }
    public string? UserAgent { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    public string? Description { get; init; }
    /// <summary>What the probe said about split/resume, if the link was checked.</summary>
    public bool? Resumable { get; init; }
    /// <summary>Playlist grouping (see <see cref="DownloadItem.GroupId"/>).</summary>
    public string? GroupId { get; init; }
    public string? GroupTitle { get; init; }
    /// <summary>"Keep this file up to date" from the Add dialog (files only).</summary>
    public SyncInfo? Sync { get; init; }
    /// <summary>
    /// The file-exists box said "Overwrite": keep the chosen name even though a file has it, and replace that file
    /// once the new one is complete. Default: a free name ("file (1).zip") is chosen.
    /// </summary>
    public bool Overwrite { get; init; }
}

/// <summary>What <see cref="DownloadStore.FindDuplicates"/> found for a link about to be added.</summary>
/// <param name="SameLink">A download in the list with the same link, if any.</param>
/// <param name="FileExists">A file (or an unfinished download) already has the name in that folder.</param>
/// <param name="Path">The full path that is taken.</param>
public sealed record DuplicateCheck(DownloadItem? SameLink, bool FileExists, string Path)
{
    public bool Any => SameLink is not null || FileExists;
}
