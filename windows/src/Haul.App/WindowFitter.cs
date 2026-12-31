using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Haul.Core.App;

namespace Haul.App;

/// <summary>
/// Keeps every window inside the usable part of its screen (small laptops, 125–150% scaling, unplugged monitors):
/// too big = made smaller, sticking out = moved in, minimum sizes never larger than the screen. Checked when a window
/// opens, grows with its content, comes to another monitor, or the screen's size, scaling or taskbar changes.
/// Attached to every window by <see cref="Theme.Attach"/>. The calculations are in <see cref="WindowPlacement"/>.
/// </summary>
public sealed class WindowFitter
{
    /// <summary>Where a window without a place of its own goes when it opens.</summary>
    public enum Corner { None, BottomRight, TopRight }

    readonly Window _window;
    readonly Corner _corner;
    readonly double _marginX, _marginY;
    IntPtr _hwnd, _monitor;
    double _minWidth, _minHeight, _maxWidth, _maxHeight;
    bool _moving, _pending;

    public static void Attach(Window window) => _ = new WindowFitter(window, Corner.None, 0, 0);

    /// <summary>Also puts the window in a corner of the primary screen when it opens (margins in DIPs).</summary>
    public static void AttachAt(Window window, Corner corner, double marginX, double marginY) => _ = new WindowFitter(window, corner, marginX, marginY);

    WindowFitter(Window window, Corner corner, double marginX, double marginY)
    {
        (_window, _corner, _marginX, _marginY) = (window, corner, marginX, marginY);
        window.SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(window).Handle;
            // The window's own wishes; limited below to what the screen offers.
            (_minWidth, _minHeight, _maxWidth, _maxHeight) = (window.MinWidth, window.MinHeight, window.MaxWidth, window.MaxHeight);
            HwndSource.FromHwnd(_hwnd)?.AddHook(Hook);
            Shell.ScrollAboveButtons(window);
            Fit();
        };
        window.Loaded += (_, _) => { PlaceInCorner(); Fit(); };
        window.SizeChanged += (_, _) => { if (window.SizeToContent != SizeToContent.Manual) FitSoon(); };
        window.DpiChanged += (_, _) => FitSoon();
        window.IsVisibleChanged += (_, _) => { if (window.IsVisible) FitSoon(); };
        window.StateChanged += (_, _) => { if (window.WindowState == WindowState.Normal) FitSoon(); };
    }

    const int WmSettingChange = 0x001A, WmDisplayChange = 0x007E, WmEnterSizeMove = 0x0231, WmExitSizeMove = 0x0232;
    const int SpiSetWorkArea = 0x002F;

    IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WmDisplayChange:
            case WmSettingChange when wParam == SpiSetWorkArea:
                FitSoon();
                break;
            case WmEnterSizeMove:
                _moving = true;
                break;
            case WmExitSizeMove:
                _moving = false;
                // Dragged partly off the screen on purpose: left alone, unless it is on another monitor now.
                if (MonitorFromWindow(_hwnd, MonitorDefaultToNearest) != _monitor) FitSoon();
                break;
        }
        return IntPtr.Zero;
    }

    void FitSoon()
    {
        if (_pending || _hwnd == IntPtr.Zero) return;
        _pending = true;
        _window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { _pending = false; Fit(); });
    }

    void Fit()
    {
        // While the user drags the window, moving it would fight the mouse: WM_EXITSIZEMOVE comes back here.
        if (_moving || _hwnd == IntPtr.Zero || !IsWindow(_hwnd) || _window.WindowState == WindowState.Minimized) return;
        _monitor = MonitorFromWindow(_hwnd, MonitorDefaultToNearest);
        if (Area(_monitor) is not { } monitor || GetWindowRect(_hwnd, out var r) == 0) return;
        double scale = monitor.Scale;
        var window = Box.FromEdges(r.Left, r.Top, r.Right, r.Bottom);
        var frame = DwmGetWindowAttribute(_hwnd, DwmwaExtendedFrameBounds, out var f, Marshal.SizeOf<Rect32>()) == 0
            ? Box.FromEdges(f.Left, f.Top, f.Right, f.Bottom) : default;
        var usable = WindowPlacement.WithInvisibleBorders(monitor.Work, window, frame, scale);

        // Sizes go through WPF (DIPs), whose layout follows them; the place is set in pixels, which needs no unit guessing.
        double maxWidth = Math.Floor(usable.Width / scale), maxHeight = Math.Floor(usable.Height / scale);
        Set(_window.MinWidth, WindowPlacement.Minimum(_minWidth, maxWidth), v => _window.MinWidth = v);
        Set(_window.MinHeight, WindowPlacement.Minimum(_minHeight, maxHeight), v => _window.MinHeight = v);
        if (_window.SizeToContent != SizeToContent.Manual)
        {
            // Grows with its content up to the screen's height; then its content scrolls.
            Set(_window.MaxWidth, Math.Min(_maxWidth, maxWidth), v => _window.MaxWidth = v);
            Set(_window.MaxHeight, Math.Min(_maxHeight, maxHeight), v => _window.MaxHeight = v);
        }
        if (_window.WindowState != WindowState.Normal) return;
        if (_window.SizeToContent == SizeToContent.Manual)
        {
            if (window.Width > usable.Width) _window.Width = maxWidth;
            if (window.Height > usable.Height) _window.Height = maxHeight;
        }
        if (GetWindowRect(_hwnd, out r) == 0) return;
        window = Box.FromEdges(r.Left, r.Top, r.Right, r.Bottom);
        var fitted = WindowPlacement.Fit(window, usable);
        if (Math.Abs(fitted.Left - window.Left) >= 1 || Math.Abs(fitted.Top - window.Top) >= 1) MoveTo(_hwnd, fitted.Left, fitted.Top);
    }

    static void Set(double now, double wanted, Action<double> set) { if (now != wanted) set(wanted); }

    /// <summary>The open windows in the lower right corner (only used on the UI thread).</summary>
    static readonly List<WindowFitter> LowerRight = [];

    void PlaceInCorner()
    {
        if (_corner == Corner.None || GetWindowRect(_hwnd, out var r) == 0) return;
        if (Monitors().FirstOrDefault(m => m.Primary) is not { Scale: > 0 } primary) return;
        double marginX = _marginX * primary.Scale, marginY = _marginY * primary.Scale;
        if (_corner == Corner.TopRight)
        {
            MoveTo(_hwnd, primary.Work.Right - (r.Right - r.Left) - marginX, primary.Work.Top + marginY);
            return;
        }
        // Several files can finish while the first box is still open: each new one goes above the others.
        var area = Box.FromEdges(primary.Work.Left, primary.Work.Top, primary.Work.Right - marginX, primary.Work.Bottom - marginY);
        var taken = new List<Box>();
        foreach (var other in LowerRight)
            if (GetWindowRect(other._hwnd, out var o) != 0) taken.Add(Box.FromEdges(o.Left, o.Top, o.Right, o.Bottom));
        var place = WindowPlacement.Stack(r.Right - r.Left, r.Bottom - r.Top, area, taken, 8 * primary.Scale);
        MoveTo(_hwnd, place.Left, place.Top);
        LowerRight.Add(this);
        _window.Closed += (_, _) => LowerRight.Remove(this);
    }

    // MARK: Used by the main window to remember its place

    /// <summary>Every monitor's work area and scaling.</summary>
    public static List<MonitorArea> Monitors()
    {
        var found = new List<MonitorArea>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, IntPtr _, IntPtr _) =>
        {
            if (Area(monitor) is { } area) found.Add(area);
            return 1;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>Moves a window (physical pixels) without changing its size or bringing it to the front.</summary>
    public static void MoveTo(IntPtr hwnd, double left, double top) =>
        SetWindowPos(hwnd, IntPtr.Zero, (int)Math.Round(left), (int)Math.Round(top), 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);

    static MonitorArea? Area(IntPtr monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || GetMonitorInfoW(monitor, ref info) == 0) return null;
        double scale = 1;
        try { if (GetDpiForMonitor(monitor, 0, out uint x, out _) == 0 && x > 0) scale = x / 96.0; } catch (Exception) { }
        return new MonitorArea(Box.FromEdges(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom), scale, (info.Flags & 1) != 0);
    }

    // MARK: Content that scrolls when the window is too low

    /// <summary>
    /// For a page with one list that should fill the free room: the list gets what the other controls leave, at least
    /// <paramref name="least"/>; below that the page scrolls instead of hiding what is under the list.
    /// (A list simply put in a ScrollViewer would make a row for each of 10,000 links.)
    /// </summary>
    public static void FillHeight(ScrollViewer scroll, FrameworkElement page, FrameworkElement list, double least)
    {
        list.Height = least;
        scroll.LayoutUpdated += (_, _) =>
        {
            if (scroll.ViewportHeight <= 0 || !list.IsVisible) return;
            double margins = list.Margin.Top + list.Margin.Bottom;
            double others = page.DesiredSize.Height - list.Height - margins;
            double height = Math.Max(least, Math.Floor(scroll.ViewportHeight - others - margins));
            if (Math.Abs(height - list.Height) >= 1) list.Height = height;
        };
    }

    // MARK: Windows

    const int MonitorDefaultToNearest = 2, DwmwaExtendedFrameBounds = 9;
    const uint SwpNoSize = 0x1, SwpNoZOrder = 0x4, SwpNoActivate = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    struct Rect32 { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { public int Size; public Rect32 Monitor, Work; public int Flags; }

    delegate int MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")] static extern int EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] static extern int GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] static extern int GetWindowRect(IntPtr hwnd, out Rect32 rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out Rect32 value, int size);
}
