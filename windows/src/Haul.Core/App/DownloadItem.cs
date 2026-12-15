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
}
