using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Haul.Core;
using Haul.Core.App;

namespace Haul.App;

/// <summary>"Download complete" box: Open, Open folder, Close.</summary>
public sealed class CompleteWindow : Window
{
    public CompleteWindow(DownloadItem item)
    {
        Theme.Attach(this);
        Title = "Download complete";
        SizeToContent = SizeToContent.Height;
        Width = 440;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        var area = SystemParameters.WorkArea;
        Loaded += (_, _) => { Left = area.Right - ActualWidth - 16; Top = area.Bottom - ActualHeight - 16; };

        string path = item.SavedPath ?? Path.Combine(item.Folder, item.DisplayName);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(Shell.Text("Download complete", 16, bold: true));
        panel.Children.Add(new TextBlock { Text = item.DisplayName, Margin = new Thickness(0, 8, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = path });
        string details = (item.Size ?? item.Received) is > 0 and var size ? Format.Bytes(size) + "  ·  " : "";
        panel.Children.Add(Shell.Text(details + Path.GetDirectoryName(path), 12, subtle: true));
        panel.Children.Add(Shell.ButtonRow(
            Shell.Button("Open", () => { Shell.Open(path); Close(); }, isDefault: true),
            Shell.Button("Open folder", () => { Shell.ShowInFolder(path, item.Folder); Close(); }),
            Shell.Button("Close", Close, isCancel: true)));
        Content = panel;
    }
}

/// <summary>"All downloads finished — sleeping in 60 seconds" with Cancel.</summary>
public sealed class WhenDoneWindow : Window
{
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    int _left = 60;

    public WhenDoneWindow(WhenDoneAction action)
    {
        Theme.Attach(this);
        Title = "Haul";
        SizeToContent = SizeToContent.Height;
        Width = 420;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        string what = action switch
        {
            WhenDoneAction.Sleep => "put the PC to sleep",
            WhenDoneAction.Hibernate => "hibernate the PC",
            WhenDoneAction.Shutdown => "shut down the PC",
            _ => "close Haul",
        };
        var countdown = Shell.Text("", 13);
        void Refresh() => countdown.Text = $"Haul will {what} in {_left} seconds.";
        Refresh();
        void Go()
        {
            _timer.Stop();
            Close();
            SystemActions.Execute(action, App.Current.ExitHaul);
        }
        _timer.Tick += (_, _) => { if (--_left <= 0) Go(); else Refresh(); };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(Shell.Text("All downloads are finished", 16, bold: true));
        panel.Children.Add(new Border { Height = 8 });
        panel.Children.Add(countdown);
        panel.Children.Add(Shell.ButtonRow(Shell.Button("Do it now", Go), Shell.Button("Cancel", Close, isDefault: true, isCancel: true)));
        Content = panel;
        Closed += (_, _) => _timer.Stop();
        _timer.Start();
    }
}

/// <summary>A one-line question ("Refresh download address").</summary>
public sealed class PromptWindow : Window
{
    readonly TextBox _box;
    public string? Answer { get; private set; }

    public PromptWindow(string title, string message, string initial = "")
    {
        Theme.Attach(this);
        Title = title;
        SizeToContent = SizeToContent.Height;
        Width = 520;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _box = new TextBox { Text = initial, Margin = new Thickness(0, 10, 0, 0) };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(Shell.Text(message));
        panel.Children.Add(_box);
        panel.Children.Add(Shell.ButtonRow(
            Shell.Button("OK", () => { Answer = _box.Text.Trim(); DialogResult = true; }, isDefault: true),
            Shell.Button("Cancel", () => DialogResult = false, isCancel: true)));
        Content = panel;
        Loaded += (_, _) => { _box.Focus(); _box.SelectAll(); };
    }
}

/// <summary>A small always-on-top box: drag a link from any browser onto it to download.</summary>
public sealed class DropTargetWindow : Window
{
    public DropTargetWindow()
    {
        Title = "Haul drop box";
        Width = 72;
        Height = 72;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        AllowDrop = true;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 24;
        Top = area.Top + 120;

        var border = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(2),
            ToolTip = "Drag a link here to download it with Haul.\nDrag this box to move it. Right-click for options.",
            Child = new TextBlock { Text = "↓", FontSize = 36, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        border.SetResourceReference(Border.BackgroundProperty, "DropBg");
        border.SetResourceReference(Border.BorderBrushProperty, "Accent");
        ((TextBlock)border.Child).SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        Content = border;

        MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) App.Current.ShowMain(); else try { DragMove(); } catch (InvalidOperationException) { } };
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Open Haul" }; open.Click += (_, _) => App.Current.ShowMain();
        var hide = new MenuItem { Header = "Hide drop box" }; hide.Click += (_, _) => Close();
        menu.Items.Add(open); menu.Items.Add(hide);
        ContextMenu = menu;

        DragEnter += (_, e) => { e.Effects = DropLinks.Has(e.Data) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        DragOver += (_, e) => { e.Effects = DropLinks.Has(e.Data) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Drop += (_, e) => { foreach (var link in DropLinks.Get(e.Data)) App.Current.LinkDropped(link); e.Handled = true; };
    }
}

/// <summary>Reads links dragged from browsers (text, URL formats, .url shortcut files).</summary>
public static class DropLinks
{
    public static bool Has(IDataObject data) =>
        data.GetDataPresent("UniformResourceLocatorW") || data.GetDataPresent("UniformResourceLocator") ||
        data.GetDataPresent(DataFormats.UnicodeText) || data.GetDataPresent(DataFormats.Text) || data.GetDataPresent(DataFormats.FileDrop);

    public static List<string> Get(IDataObject data)
    {
        var links = new List<string>();
        try
        {
            string? text = null;
            if (data.GetDataPresent("UniformResourceLocatorW") && data.GetData("UniformResourceLocatorW") is MemoryStream w)
                text = System.Text.Encoding.Unicode.GetString(w.ToArray()).TrimEnd('\0');
            else if (data.GetDataPresent(DataFormats.UnicodeText)) text = data.GetData(DataFormats.UnicodeText) as string;
            else if (data.GetDataPresent(DataFormats.Text)) text = data.GetData(DataFormats.Text) as string;
            if (!string.IsNullOrWhiteSpace(text))
                links.AddRange(text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(l => l.StartsWith("http", StringComparison.OrdinalIgnoreCase)).Take(1));
            if (links.Count == 0 && data.GetData(DataFormats.FileDrop) is string[] files)
                foreach (var f in files.Where(f => f.EndsWith(".url", StringComparison.OrdinalIgnoreCase)))
                    if (File.ReadLines(f).FirstOrDefault(l => l.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)) is { } line)
                        links.Add(line[4..].Trim());
            if (links.Count == 0 && !string.IsNullOrWhiteSpace(text)) links.Add(text.Trim());
        }
        catch (Exception) { }
        return links;
    }
}
