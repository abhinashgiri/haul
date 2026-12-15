using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace Haul.App;

/// <summary>Opening files and folders, and small helpers for windows built in code.</summary>
public static partial class Shell
{
    /// <summary>Windows' "Open with" box for a file (choose a program, optionally always use it).</summary>
    public static void OpenWith(string path, Window? owner)
    {
        if (!File.Exists(path)) { Open(path); return; }   // says it's gone
        var info = new OpenAsInfo { File = path, Class = null, Flags = OaifAllowRegistration | OaifRegisterExt | OaifExec };
        IntPtr hwnd = owner is null ? IntPtr.Zero : new WindowInteropHelper(owner).Handle;
        try
        {
            int hr = SHOpenWithDialog(hwnd, ref info);
            // 0x800704C7 = the user cancelled.
            if (hr < 0 && hr != unchecked((int)0x800704C7)) Process.Start(new ProcessStartInfo("rundll32.exe", $"shell32.dll,OpenAs_RunDLL {path}") { UseShellExecute = false })?.Dispose();
        }
        catch (Exception) { Open(path); }
    }

    const int OaifAllowRegistration = 0x1, OaifRegisterExt = 0x2, OaifExec = 0x4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct OpenAsInfo
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string File;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Class;
        public int Flags;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHOpenWithDialog(IntPtr hwnd, ref OpenAsInfo info);

    /// <summary>
    /// Lets the user drag a finished file out of Haul (into Explorer, a mail, a chat…): call from MouseMove of the
    /// element showing it. <paramref name="path"/> returns null when there is nothing to drag.
    /// </summary>
    public static void EnableFileDrag(UIElement element, Func<string?> path)
    {
        Point? start = null;
        element.PreviewMouseLeftButtonDown += (_, e) => start = e.GetPosition(element);
        element.PreviewMouseLeftButtonUp += (_, _) => start = null;
        element.MouseMove += (_, e) =>
        {
            if (start is not { } from || e.LeftButton != MouseButtonState.Pressed) return;
            var now = e.GetPosition(element);
            if (Math.Abs(now.X - from.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(now.Y - from.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            start = null;
            if (path() is not { } file || !File.Exists(file)) return;
            DragFiles(element, [file]);
        };
    }

    /// <summary>Starts dragging files (copy) from <paramref name="source"/>.</summary>
    public static void DragFiles(DependencyObject source, string[] files)
    {
        try
        {
            var data = new DataObject(DataFormats.FileDrop, files);
            DragDrop.DoDragDrop(source, data, DragDropEffects.Copy);
        }
        catch (Exception) { /* a drop target that fails must not break Haul */ }
    }

    public static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) { MessageBox.Show($"Couldn't open \"{Path.GetFileName(path)}\".\n\n{e.Message}", "Haul", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    /// <summary>Opens Explorer with the file selected (or the folder, if the file is gone).</summary>
    public static void ShowInFolder(string? file, string? folder = null)
    {
        try
        {
            if (file is not null && File.Exists(file))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = false })?.Dispose();
            else if ((folder ?? Path.GetDirectoryName(file)) is { } dir && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception) { }
    }

    public static Button Button(string text, Action click, bool isDefault = false, bool isCancel = false)
    {
        var b = new Button { Content = text, MinWidth = 90, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0), IsDefault = isDefault, IsCancel = isCancel };
        b.Click += (_, _) => click();
        return b;
    }

    public static TextBlock Text(string text, double size = 13, bool bold = false, bool subtle = false)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        if (subtle) t.SetResourceReference(TextBlock.ForegroundProperty, "SubtleFg");
        return t;
    }

    public static StackPanel ButtonRow(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }
}
