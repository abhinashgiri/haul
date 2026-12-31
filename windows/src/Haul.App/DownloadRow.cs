using System.ComponentModel;
using System.Runtime.CompilerServices;
using Haul.Core;
using Haul.Core.App;

namespace Haul.App;

/// <summary>One line of the download list (a view of a <see cref="DownloadItem"/> copy).</summary>
public sealed class DownloadRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public DownloadItem Item { get; private set; }
    public Guid Id => Item.Id;

    public DownloadRow(DownloadItem item) => Item = item;

    public void Update(DownloadItem item)
    {
        Item = item;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null)); // everything may have changed
    }

    public string Name => Item.DisplayName;
    public string SizeText => Item.Size is > 0 ? Format.Bytes(Item.Size.Value) : Item.State == DownloadState.Done && Item.Received > 0 ? Format.Bytes(Item.Received) : "Unknown";
    public double Fraction => Item.Fraction ?? 0;
    public string PercentText => Item.State == DownloadState.Done ? "100%" : Item.Fraction is { } f ? $"{f * 100:0.0}%" : Item.Received > 0 ? Format.Bytes(Item.Received) : "";
    public IReadOnlyList<SegmentSnapshot>? Segments => Item.State == DownloadState.Done ? null : Item.Segments;
    public long Total => Item.Size ?? 0;
    public string SpeedText => Item.State == DownloadState.Running && Item.BytesPerSecond > 0 ? Format.Speed(Item.BytesPerSecond) : "";
    public string EtaText => Item.State == DownloadState.Running && Item.Eta is { } e ? Format.Duration(e.TotalSeconds) : "";
    public string AddedText => Item.Added.LocalDateTime.ToString("d MMM, HH:mm");
    public string ConnectionsText => Item.State == DownloadState.Running && Item.Connections > 0 ? $"{Item.Connections}" : "";
    public bool IsFailed => Item.State == DownloadState.Failed;
    /// <summary>The playlist this video came from (the list groups by it), or null.</summary>
    public string? GroupName => Item.GroupId is null ? null : Item.GroupTitle ?? "Playlist";
    public string GroupText => GroupName ?? "";
    /// <summary>What the list groups by (null = not in a playlist: no group header).</summary>
    public string? GroupKey => Item.GroupId;
    public string SyncText => Item.Sync is not { Enabled: true } sync ? ""
        : sync.LastChecked is { } at ? $"{(sync.LastCheckFailed ? "⚠" : "✓")} {at.LocalDateTime:d MMM HH:mm}" : "↻ not checked yet";

    // Sort keys (the list sorts by these when a column header is clicked).
    public double SortSize => Item.Size ?? (Item.State == DownloadState.Done ? Item.Received : -1);
    public double SortProgress => Item.State == DownloadState.Done ? 2 : Item.Fraction ?? 0;
    public double SortSpeed => Item.State == DownloadState.Running ? Item.BytesPerSecond : -1;
    public double SortEta => Item.State == DownloadState.Running && Item.Eta is { } e ? e.TotalSeconds : double.MaxValue;
    public int SortStatus => Item.State switch
    {
        DownloadState.Running => 0, DownloadState.Queued => 1, DownloadState.Scheduled => 2, DownloadState.Paused => 3,
        DownloadState.Failed => 4, _ => 5,
    };
    public DateTimeOffset SortAdded => Item.Added;

    public string StatusText => Item.State switch
    {
        DownloadState.Running when Item.Replace == ReplaceMode.SyncUpdate && Item.Note is null => "Downloading the new version…",
        DownloadState.Running => Item.Note ?? Item.Phase switch
        {
            DownloadPhase.LookingUp => "Looking up…",
            DownloadPhase.Merging => "Joining video and audio…",
            DownloadPhase.Converting => "Converting…",
            _ => Item.Connections > 1 ? $"Downloading ({Item.Connections} connections)" : "Downloading",
        },
        DownloadState.Queued when Item.Note is { } note => note,   // e.g. "Quota reached, resumes at 14:32"
        DownloadState.Queued when Item.Replace == ReplaceMode.SyncUpdate => "New version found · waiting",
        DownloadState.Queued when Item.RetryCount > 0 => $"Waiting (try {Item.RetryCount + 1})",
        DownloadState.Queued => "Waiting",
        DownloadState.Paused => "Paused",
        DownloadState.Done when Item.Sync is { Enabled: true, LastResult: { } result } => result,
        DownloadState.Done when Item.KeepsInSync => "Finished · kept up to date",
        DownloadState.Done => "Finished",
        DownloadState.Failed when Item.WaitingToRetry => Item.RetryText(DateTimeOffset.UtcNow, MaxTries) + " · " + (Item.Error ?? "failed"),
        DownloadState.Failed => "Failed: " + (Item.Error ?? "unknown error"),
        DownloadState.Scheduled => "Waiting for its queue",
        _ => "",
    };

    int MaxTries => (App.Current.Settings.Current.Queue(Item.QueueId) ?? App.Current.Settings.Current.MainQueue).RetryCount;

    public string ToolTip => $"{Item.Url}\n{Item.Folder}" + (Item.QualityLabel is { } q ? $"\nQuality: {q}" : "")
        + (Item.State == DownloadState.Failed && Item.Error is { } error ? $"\n{error}" : "")
        + (Item.Description is { } d ? $"\n{d}" : "")
        + (Item.Sync is { Enabled: true } sync ? $"\nKept up to date" + (sync.LastChecked is { } at ? $", last checked {at.LocalDateTime:g}: {sync.LastResult}" : "") : "");
}
