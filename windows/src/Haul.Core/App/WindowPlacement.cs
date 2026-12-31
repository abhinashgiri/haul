namespace Haul.Core.App;

/// <summary>A rectangle on the desktop (physical pixels or DIPs, the caller says which).</summary>
public readonly record struct Box(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;
    public static Box FromEdges(double left, double top, double right, double bottom) => new(left, top, right - left, bottom - top);

    public bool Contains(Box b, double slack = 0) =>
        b.Left >= Left - slack && b.Top >= Top - slack && b.Right <= Right + slack && b.Bottom <= Bottom + slack;

    /// <summary>The area both cover; 0 when they don't touch.</summary>
    public double Overlap(Box b) =>
        Math.Max(0, Math.Min(Right, b.Right) - Math.Max(Left, b.Left)) * Math.Max(0, Math.Min(Bottom, b.Bottom) - Math.Max(Top, b.Top));
}

/// <summary>A monitor: its work area (without the taskbar) in physical pixels, and its scaling (1.5 = 150%).</summary>
public readonly record struct MonitorArea(Box Work, double Scale, bool Primary);

/// <summary>Where and how big windows may be, so they always fit the screen. Pure calculations, no Windows calls.</summary>
public static class WindowPlacement
{
    /// <summary>
    /// The window made no larger than the area and moved inside it. A window that already fits doesn't change; one
    /// sticking out on the right or bottom moves just far enough.
    /// </summary>
    public static Box Fit(Box window, Box area)
    {
        double width = Math.Min(window.Width, area.Width), height = Math.Min(window.Height, area.Height);
        double left = Math.Max(area.Left, Math.Min(window.Left, area.Right - width));
        double top = Math.Max(area.Top, Math.Min(window.Top, area.Bottom - height));
        return new Box(left, top, width, height);
    }

    /// <summary>
    /// The area the whole window may use when only its visible frame has to be inside the work area: Windows 10/11 windows
    /// have invisible resize borders (about 7 pixels left, right and below). Values that make no sense count as no border.
    /// </summary>
    public static Box WithInvisibleBorders(Box area, Box window, Box frame, double scale)
    {
        double most = 16 * Math.Max(1, scale);
        double Border(double d) => d > 0 && d <= most ? d : 0;
        if (frame.Width <= 0 || frame.Height <= 0) return area;
        return Box.FromEdges(area.Left - Border(frame.Left - window.Left), area.Top - Border(frame.Top - window.Top),
            area.Right + Border(window.Right - frame.Right), area.Bottom + Border(window.Bottom - frame.Bottom));
    }

    /// <summary>A minimum size that never exceeds what the screen offers.</summary>
    public static double Minimum(double wanted, double available) => Math.Max(0, Math.Min(wanted, available));

    /// <summary>
    /// Where a remembered window opens. <paramref name="saved"/> is in DIPs of a monitor with scaling
    /// <paramref name="savedScale"/>; the result is in physical pixels, sized for the monitor it lands on. On the monitor
    /// it overlaps most; if that monitor is gone (unplugged, other resolution), centred on the primary one.
    /// </summary>
    public static (Box Pixels, MonitorArea Monitor)? Restore(WindowBounds? saved, double savedScale, IReadOnlyList<MonitorArea> monitors)
    {
        if (saved is null || monitors.Count == 0) return null;
        if (!double.IsFinite(saved.Left) || !double.IsFinite(saved.Top) || !double.IsFinite(saved.Width) || !double.IsFinite(saved.Height)) return null;
        if (saved.Width < 100 || saved.Height < 100) return null;
        if (!double.IsFinite(savedScale) || savedScale <= 0) savedScale = 1;
        var before = new Box(saved.Left * savedScale, saved.Top * savedScale, saved.Width * savedScale, saved.Height * savedScale);
        var best = monitors.MaxBy(m => m.Work.Overlap(before));
        bool visible = best.Work.Overlap(before) > 0;
        if (!visible) best = monitors.FirstOrDefault(m => m.Primary, monitors[0]);
        double width = saved.Width * best.Scale, height = saved.Height * best.Scale;
        var now = visible
            ? new Box(before.Left, before.Top, width, height)
            : new Box(best.Work.Left + (best.Work.Width - width) / 2, best.Work.Top + (best.Work.Height - height) / 2, width, height);
        return (Fit(now, best.Work), best);
    }

    /// <summary>
    /// The new width of the column that takes the free room of a list, after the list or the other columns changed. It
    /// keeps filling a list it filled, and shrinks (not below <paramref name="least"/>) before a scroll bar is needed.
    /// Columns the user made wider than the list, or left short of its edge, stay as they are.
    /// </summary>
    public static double FillColumn(double width, double othersBefore, double roomBefore, double others, double room, double least)
    {
        double free = Math.Max(least, room - others);
        double total = width + othersBefore;
        bool squeezed = width <= least + 0.5 && total >= roomBefore - 2;   // at its least because there was no room
        if (total > roomBefore + 2 && !squeezed) return width;
        bool filled = squeezed || total >= roomBefore - 2;
        return filled ? free : Math.Min(width, free);
    }

    /// <summary>
    /// Where a box in the lower right corner goes when others are already there: above them, then in a column to their
    /// left; with the screen full, a little up and left of the corner for each one, so every title stays visible.
    /// </summary>
    public static Box Stack(double width, double height, Box area, IReadOnlyList<Box> taken, double gap)
    {
        for (double right = area.Right; right - width >= area.Left; right -= width + gap)
        {
            double bottom = area.Bottom;
            while (bottom - height >= area.Top)
            {
                var place = new Box(right - width, bottom - height, width, height);
                var inTheWay = taken.Where(t => t.Overlap(place) > 0).ToList();
                if (inTheWay.Count == 0) return place;
                bottom = inTheWay.Min(t => t.Top) - gap;
            }
        }
        double step = 2 * gap * (taken.Count % 10 + 1);
        return Fit(new Box(area.Right - width - step, area.Bottom - height - step, width, height), area);
    }

    /// <summary>
    /// The full column order after the user dragged a column header: the shown columns in their new order, hidden ones
    /// staying at their places.
    /// </summary>
    public static List<string> MergeOrder(IReadOnlyList<string> all, IReadOnlyList<string> shown)
    {
        var next = new Queue<string>(shown.Where(all.Contains).Distinct());
        var moved = next.ToHashSet();
        return all.Select(k => moved.Contains(k) ? next.Dequeue() : k).ToList();
    }

    /// <summary>The saved column order applied to the columns this version has (unknown ones dropped, new ones at the end).</summary>
    public static List<string> RestoreOrder(IReadOnlyList<string> usual, IReadOnlyList<string>? saved)
    {
        var known = (saved ?? []).Where(usual.Contains).Distinct().ToList();
        known.AddRange(usual.Where(k => !known.Contains(k)));
        return known;
    }
}
