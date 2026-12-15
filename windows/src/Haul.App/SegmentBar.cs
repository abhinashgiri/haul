using System.Windows;
using System.Windows.Media;
using Haul.Core;

namespace Haul.App;

/// <summary>
/// IDM-style progress bar: one strip per connection's range, filled as its bytes arrive; ranges being downloaded
/// right now are brighter. Without range details it is a plain progress bar.
/// </summary>
public sealed class SegmentBar : FrameworkElement
{
    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(nameof(Segments),
        typeof(IReadOnlyList<SegmentSnapshot>), typeof(SegmentBar), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TotalProperty = DependencyProperty.Register(nameof(Total),
        typeof(long), typeof(SegmentBar), new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FractionProperty = DependencyProperty.Register(nameof(Fraction),
        typeof(double), typeof(SegmentBar), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<SegmentSnapshot>? Segments { get => (IReadOnlyList<SegmentSnapshot>?)GetValue(SegmentsProperty); set => SetValue(SegmentsProperty, value); }
    public long Total { get => (long)GetValue(TotalProperty); set => SetValue(TotalProperty, value); }
    public double Fraction { get => (double)GetValue(FractionProperty); set => SetValue(FractionProperty, value); }

    public SegmentBar()
    {
        MinHeight = 8;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        var track = TryFindResource("Track") as Brush ?? Brushes.LightGray;
        var accent = TryFindResource("Accent") as Brush ?? Brushes.SteelBlue;
        var dim = TryFindResource("AccentDim") as Brush ?? Brushes.LightSteelBlue;
        dc.DrawRoundedRectangle(track, null, new Rect(0, 0, w, h), 2, 2);

        var segments = Segments;
        long total = Total;
        if (segments is { Count: > 0 } && total > 0)
        {
            foreach (var s in segments)
            {
                double x = s.Start / (double)total * w;
                double filled = Math.Min(s.Received, Math.Max(0, (s.End == long.MaxValue ? total - 1 : s.End) - s.Start + 1)) / (double)total * w;
                if (filled <= 0) continue;
                dc.DrawRectangle(s.Active ? accent : dim, null, new Rect(x, 0, Math.Min(filled, w - x), h));
            }
            // Thin dividers where connections' ranges meet, like IDM.
            var line = TryFindResource("Bg") as Brush ?? Brushes.White;
            foreach (var s in segments.Skip(1))
            {
                double x = s.Start / (double)total * w;
                dc.DrawRectangle(line, null, new Rect(Math.Round(x), 0, 1, h));
            }
        }
        else if (Fraction > 0)
        {
            dc.DrawRoundedRectangle(accent, null, new Rect(0, 0, Math.Min(1, Fraction) * w, h), 2, 2);
        }
    }
}
