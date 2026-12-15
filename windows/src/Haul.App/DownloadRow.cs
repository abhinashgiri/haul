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

    public string StatusText => Item.State switch
    {
        DownloadState.Running => Item.Note ?? Item.Phase switch
        {
            DownloadPhase.LookingUp => "Looking up…",
            DownloadPhase.Merging => "Joining video and audio…",
            DownloadPhase.Converting => "Converting…",
            _ => Item.Connections > 1 ? $"Downloading ({Item.Connections} connections)" : "Downloading",
        },
        DownloadState.Queued => "Waiting",
        DownloadState.Paused => "Paused",
        DownloadState.Done => "Finished",
        DownloadState.Failed => "Failed: " + (Item.Error ?? "unknown error"),
        DownloadState.Scheduled => "Waiting for its queue",
        _ => "",
    };

    public string ToolTip => $"{Item.Url}\n{Item.Folder}" + (Item.QualityLabel is { } q ? $"\nQuality: {q}" : "");
}
