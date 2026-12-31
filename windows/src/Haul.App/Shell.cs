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

    /// <summary>Makes sure a folder the user typed exists and Haul can save in it.</summary>
    public static bool UsableFolder(string? folder) => Haul.Core.App.FolderCheck.CanSaveIn(folder);

    /// <summary>The first column takes the room the others leave, so the list needs no horizontal scroll bar.</summary>
    public static void FillWithFirstColumn(ListView list, GridView view, double least) => list.SizeChanged += (_, _) =>
        view.Columns[0].Width = Math.Max(least, Math.Floor(list.ActualWidth) - 24 - view.Columns.Skip(1).Sum(c => c.Width));

    /// <summary>"1 file", "2 files".</summary>
    public static string Count(long n, string one) => n == 1 ? "1 " + one : $"{n:N0} {one}s";

    /// <summary>Room on the right of a scrolling page: the Fluent theme draws the scroll bar over the page.</summary>
    public const double ScrollBarRoom = 16;

    /// <summary>A name for a menu item or button: "_" would otherwise be taken as the access key and disappear.</summary>
    public static string MenuText(string name) => name.Replace("_", "__");

    /// <summary>
    /// Names a control after the label next to it, for screen readers (and UI tests). For a row of controls, its first
    /// text box or drop-down gets the name.
    /// </summary>
    public static void NameAfterLabel(UIElement control, string label)
    {
        var target = control;
        if (control is Panel panel)
        {
            target = panel.Children.OfType<UIElement>().FirstOrDefault(c => c is TextBox or ComboBox or PasswordBox);
            // "Amount: [500] MB every [60] minutes": the second box needs a name of its own (set by the caller).
        }
        if (target is not null && string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(target)))
            System.Windows.Automation.AutomationProperties.SetName(target, label);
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

    /// <summary>
    /// A window's content with its buttons below, which always show: when the screen is too low, the content gets less
    /// room (put it in a ScrollViewer). The buttons come last so Tab goes through the fields first.
    /// </summary>
    public static Grid AboveButtons(UIElement content, UIElement buttons)
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(buttons, 1);
        grid.Children.Add(content);
        grid.Children.Add(buttons);
        return grid;
    }

    /// <summary>
    /// The dialogs built as one column with a <see cref="ButtonRow"/> at the end: makes everything above the buttons
    /// scroll when the window can't be as high as its content. Looks the same otherwise.
    /// </summary>
    public static void ScrollAboveButtons(Window window)
    {
        if (window.SizeToContent == SizeToContent.Manual || window.Content is not StackPanel { Children.Count: > 1 } panel) return;
        if (panel.Children[^1] is not StackPanel { Orientation: Orientation.Horizontal } buttons || !buttons.Children.OfType<Button>().Any()) return;
        window.Content = null;
        panel.Children.Remove(buttons);
        var m = panel.Margin;
        panel.Margin = new Thickness(m.Left, m.Top, m.Right, 0);
        buttons.Margin = new Thickness(m.Left, buttons.Margin.Top, m.Right, m.Bottom);
        window.Content = AboveButtons(new ScrollViewer
        {
            Content = panel, Focusable = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        }, buttons);
    }

    public static StackPanel ButtonRow(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }
}
