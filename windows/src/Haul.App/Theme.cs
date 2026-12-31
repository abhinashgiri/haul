using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Haul.App;

/// <summary>
/// Light/dark colours that follow Windows (Settings › Personalisation › Colours › "Choose your app mode"), or the
/// user's choice in Haul's Settings. Windows' own controls use WPF's built-in Fluent theme; Haul's own pieces
/// (sidebar, segment bar, status bar) use the brushes below via DynamicResource.
/// </summary>
public static partial class Theme
{
    public static bool IsDark { get; private set; }
    static ResourceDictionary? _colors;
    static string? _choice;
    static bool _watching;

    /// <summary>Reads Windows' "apps use light theme" switch (missing on old Windows 10 = light).</summary>
    public static bool WindowsPrefersDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch (Exception) { return false; }
    }

    /// <param name="choice">"system", "light" or "dark".</param>
    public static void Apply(string? choice)
    {
        _choice = choice;
        Watch();
        MenuLook.Attach();
        bool dark = choice switch { "dark" => true, "light" => false, _ => WindowsPrefersDark() };
        IsDark = dark;
#pragma warning disable WPF0001 // Fluent theme is marked experimental, but is what .NET ships for Windows 11 looks.
        try { Application.Current.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light; } catch (Exception) { }
#pragma warning restore WPF0001
        var d = new ResourceDictionary();
        void Brush(string key, string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            d[key] = b;
        }
        if (dark)
        {
            Brush("Bg", "#202020"); Brush("PanelBg", "#2B2B2B"); Brush("Fg", "#F2F2F2"); Brush("SubtleFg", "#A8A8A8");
            Brush("Line", "#3D3D3D"); Brush("Accent", "#4CC2FF"); Brush("AccentDim", "#2A7FAE"); Brush("Track", "#3A3A3A");
            Brush("Good", "#6CCB5F"); Brush("Bad", "#FF99A4"); Brush("DropBg", "#2B2B2B");
        }
        else
        {
            Brush("Bg", "#FAFAFA"); Brush("PanelBg", "#F0F0F0"); Brush("Fg", "#1B1B1B"); Brush("SubtleFg", "#5F5F5F");
            Brush("Line", "#DDDDDD"); Brush("Accent", "#0067C0"); Brush("AccentDim", "#6FA8DC"); Brush("Track", "#E3E3E3");
            Brush("Good", "#0F7B0F"); Brush("Bad", "#C42B1C"); Brush("DropBg", "#FFFFFF");
        }
        // Swap only our own colours. Setting ThemeMode adds WPF's Fluent styles to the same list; replacing
        // "slot 0" removed them, and every BasedOn="{StaticResource {x:Type ...}}" then failed to load.
        var merged = Application.Current.Resources.MergedDictionaries;
        if (_colors is not null) merged.Remove(_colors);
        merged.Add(d);
        _colors = d;
        foreach (Window w in Application.Current.Windows) SetTitleBar(w);
    }

    /// <summary>"Same as Windows" follows Windows' switch while Haul runs, not only at the next start.</summary>
    static void Watch()
    {
        if (_watching) return;
        _watching = true;
        var dispatcher = Application.Current.Dispatcher;
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category != UserPreferenceCategory.General) return;
            dispatcher.BeginInvoke(() =>
            {
                if (_choice is not ("light" or "dark") && WindowsPrefersDark() != IsDark) Apply(_choice);
            });
        };
    }

    /// <summary>Call from every window: dark title bar in dark mode (Windows 10 20H1+ / 11), and always inside the screen.</summary>
    public static void Attach(Window window, bool fit = true)
    {
        window.SetResourceReference(Window.BackgroundProperty, "Bg");
        window.SetResourceReference(Window.ForegroundProperty, "Fg");
        window.SourceInitialized += (_, _) => SetTitleBar(window);
        if (fit) WindowFitter.Attach(window);
    }

    static void SetTitleBar(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int on = IsDark ? 1 : 0;
        try { DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)); } catch (Exception) { }
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
