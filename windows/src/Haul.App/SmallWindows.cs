using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Haul.Core;
using Haul.Core.App;

namespace Haul.App;

/// <summary>"Download complete" box: Open, Open folder, Close, and "Don't show this again".</summary>
public sealed class CompleteWindow : Window
{
    public CompleteWindow(DownloadItem item)
    {
        Theme.Attach(this, fit: false);
        WindowFitter.AttachAt(this, WindowFitter.Corner.BottomRight, 16, 16);
        Title = "Download complete";
        SizeToContent = SizeToContent.Height;
        Width = 520;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;

        string path = item.SavedPath ?? Path.Combine(item.Folder, item.DisplayName);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(Shell.Text("Download complete", 16, bold: true));
        var name = new TextBlock { Text = "📄 " + item.DisplayName, Margin = new Thickness(0, 8, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = path + "\nDrag it to a folder, a mail or a chat.", Cursor = Cursors.Hand };
        Shell.EnableFileDrag(name, () => path);
        panel.Children.Add(name);
        string details = (item.Size ?? item.Received) is > 0 and var size ? Format.Bytes(size) + "  ·  " : "";
        panel.Children.Add(Shell.Text(details + Path.GetDirectoryName(path), 12, subtle: true));
        var never = new CheckBox { Content = "Don't show this box again (Settings › Notifications turns it back on)", Margin = new Thickness(0, 12, 0, 0), FontSize = 12 };
        panel.Children.Add(never);
        void Done()
        {
            if (never.IsChecked == true) App.Current.Settings.Update(s => s.ShowCompleteDialog = false);
            Close();
        }
        panel.Children.Add(Shell.ButtonRow(
            Shell.Button("Open", () => { Shell.Open(path); Done(); }, isDefault: true),
            Shell.Button("Open with…", () => { Shell.OpenWith(path, this); Done(); }),
            Shell.Button("Open folder", () => { Shell.ShowInFolder(path, item.Folder); Done(); }),
            Shell.Button("Close", Done, isCancel: true)));
        Content = panel;
    }
}

/// <summary>What to do when a link being added is already in the list or its file name is taken.</summary>
public enum DuplicateChoice { Skip, Rename, Overwrite }

/// <summary>"This file already exists": Overwrite / Save with a new name / Skip (IDM's duplicate-link box).</summary>
public sealed class FileExistsWindow : Window
{
    public DuplicateChoice Choice { get; private set; } = DuplicateChoice.Skip;

    public FileExistsWindow(DuplicateCheck check)
    {
        Theme.Attach(this);
        Title = "Haul";
        SizeToContent = SizeToContent.Height;
        Width = 500;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        bool onDisk = File.Exists(check.Path);
        string name = Path.GetFileName(check.Path);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(Shell.Text(onDisk ? "This file already exists" : check.FileExists ? "Another download uses this name" : "This link is already in your list", 16, bold: true));
        var lines = new List<string>();
        if (check.FileExists) lines.Add(onDisk ? $"“{name}” is already in {Path.GetDirectoryName(check.Path)}." : $"“{name}” is being downloaded into the same folder.");
        if (check.SameLink is { } same)
            lines.Add($"The same link was added on {same.Added.LocalDateTime:d MMM, HH:mm} ({StateText(same.State)}).");
        lines.Add(onDisk ? "Overwrite replaces the old file once the new one is complete." : "Haul can download it again under a new name.");
        panel.Children.Add(new Border { Height = 6 });
        panel.Children.Add(Shell.Text(string.Join("\n", lines)));
        var buttons = new List<Button>();
        if (onDisk) buttons.Add(Shell.Button("Overwrite", () => Pick(DuplicateChoice.Overwrite)));
        buttons.Add(Shell.Button(check.FileExists ? "Save with a new name" : "Download again", () => Pick(DuplicateChoice.Rename), isDefault: true));
        buttons.Add(Shell.Button("Skip", () => Pick(DuplicateChoice.Skip), isCancel: true));
        panel.Children.Add(Shell.ButtonRow([.. buttons]));
        Content = panel;
    }

    void Pick(DuplicateChoice choice)
    {
        Choice = choice;
        DialogResult = choice != DuplicateChoice.Skip;
    }

    static string StateText(DownloadState state) => state switch
    {
        DownloadState.Done => "finished",
        DownloadState.Running => "downloading now",
        DownloadState.Failed => "failed",
        DownloadState.Paused => "paused",
        _ => "waiting",
    };
}

/// <summary>
/// Properties of a download (IDM's "Properties"): address, referrer, file, size, resume support, where unfinished
/// data is, the user's description, and "keep this file up to date" with what the last check found.
/// </summary>
public sealed class PropertiesWindow : Window
{
    public PropertiesWindow(DownloadItem item)
    {
        var app = App.Current;
        Theme.Attach(this);
        Title = "Properties — " + item.DisplayName;
        Width = 600;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void AddRow(string label, UIElement value)
        {
            int r = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var t = Shell.Text(label, 13, subtle: true);
            t.Margin = new Thickness(0, 5, 8, 5);
            Grid.SetRow(t, r);
            grid.Children.Add(t);
            if (value is FrameworkElement fe) fe.Margin = new Thickness(0, 3, 0, 3);
            Grid.SetRow(value, r);
            Grid.SetColumn(value, 1);
            grid.Children.Add(value);
            Shell.NameAfterLabel(value, label);
        }
        TextBox ReadOnly(string text) => new() { Text = text, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, TextWrapping = TextWrapping.Wrap };

        bool editableUrl = item.State != DownloadState.Done && item.Kind == DownloadKind.File;
        var url = new TextBox { Text = item.Url, IsReadOnly = !editableUrl, TextWrapping = TextWrapping.Wrap,
            ToolTip = editableUrl ? "Change the address to continue from a new link (\"Refresh download address\")." : null };
        AddRow("Address", url);
        if (item.Referrer is { Length: > 0 } referrer) AddRow("Referrer", ReadOnly(referrer));
        string path = item.TargetPath;
        var fileRow = new DockPanel();
        var folderButton = Shell.Button("Open folder", () => Shell.ShowInFolder(path, item.Folder));
        DockPanel.SetDock(folderButton, Dock.Right);
        fileRow.Children.Add(folderButton);
        fileRow.Children.Add(ReadOnly(path));
        AddRow("File", fileRow);
        if (item.State != DownloadState.Done && item.Kind == DownloadKind.File && item.FileName is { } name)
        {
            string partial = Path.Combine(item.PartialFolder ?? item.Folder, item.Replace is null ? name : name + DownloadStore.UpdateSuffix) + ".haul";
            AddRow("Unfinished data", ReadOnly(partial + (File.Exists(partial) ? "" : " (not started yet)")));
        }
        string size = item.Size is > 0 ? $"{Format.Bytes(item.Size.Value)} ({item.Size.Value:N0} bytes)" : "Unknown";
        if (item.State != DownloadState.Done && item.Received > 0) size += $", {Format.Bytes(item.Received)} downloaded";
        AddRow("Size", ReadOnly(size));
        AddRow("Can resume", ReadOnly(item.Kind == DownloadKind.Video ? "Yes (videos resume per stream)" : item.Resumable switch
        {
            true => "Yes: the server accepts split and resumed downloads",
            false => "No: this server sends the file in one piece; a stopped download starts over",
            _ => "Not known yet",
        }));
        AddRow("Status", ReadOnly(new DownloadRow(item).StatusText));
        string queue = app.Settings.Current.Queue(item.QueueId)?.Name ?? "Main queue";
        AddRow("Category · queue", ReadOnly($"{item.Category} · {queue}" + (item.GroupTitle is { } g ? $" · playlist “{g}”" : "")));
        AddRow("Added", ReadOnly(item.Added.LocalDateTime.ToString("f") + (item.Finished is { } fin ? $"   ·   finished {fin.LocalDateTime:f}" : "")));
        if (item.QualityLabel is { } q) AddRow("Quality", ReadOnly(q));
        var description = new TextBox { Text = item.Description ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 54 };
        AddRow("Description", description);

        // Keep up to date (files only).
        CheckBox? keep = null;
        ComboBox? interval = null;
        CheckBox? backup = null;
        if (item.Kind == DownloadKind.File)
        {
            var sync = new StackPanel();
            const string keepText = "Keep this file up to date (download it again when it changes on the server)";
            keep = new CheckBox { Content = new TextBlock { Text = keepText, TextWrapping = TextWrapping.Wrap }, IsChecked = item.KeepsInSync };
            System.Windows.Automation.AutomationProperties.SetName(keep, keepText);
            sync.Children.Add(keep);
            var options = new StackPanel { Margin = new Thickness(28, 6, 0, 0) };
            var how = new StackPanel { Orientation = Orientation.Horizontal };
            how.Children.Add(new TextBlock { Text = "Check", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            interval = SyncIntervals.Combo(item.Sync?.IntervalMinutes);
            System.Windows.Automation.AutomationProperties.SetName(interval, "Check");
            how.Children.Add(interval);
            options.Children.Add(how);
            backup = new CheckBox { Content = "Keep the previous version", IsChecked = item.Sync?.KeepBackup ?? app.Settings.Current.Sync.KeepBackup, Margin = new Thickness(0, 4, 0, 0) };
            options.Children.Add(backup);
            sync.Children.Add(options);
            if (item.Sync is { } info)
            {
                var lines = new List<string>();
                if (info.LastChecked is { } at) lines.Add($"Last checked {at.LocalDateTime:g}: {info.LastResult}");
                if (info.LastChanged is { } ch) lines.Add($"Last new version {ch.LocalDateTime:g}");
                if (SyncManager.NextCheck(item, app.Settings.Current.Sync, DateTimeOffset.Now) is { } next) lines.Add($"Next check {next.LocalDateTime:g}");
                else if (!app.Settings.Current.Sync.Enabled) lines.Add("Checks are switched off in Settings › Synchronization.");
                if (lines.Count > 0)
                {
                    var t = Shell.Text(string.Join("\n", lines), 12, subtle: true);
                    t.Margin = new Thickness(28, 6, 0, 0);
                    sync.Children.Add(t);
                }
            }
            if (SyncManager.IsEligible(item))
            {
                var now = Shell.Button("Check now", async () =>
                {
                    var verdict = await app.Sync.CheckNowAsync(item.Id);
                    var after = app.Store.Get(item.Id);
                    MessageBox.Show(this, after?.Sync?.LastResult ?? (verdict is null ? "It can't be checked right now." : verdict.ToString()), "Haul",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                });
                now.HorizontalAlignment = HorizontalAlignment.Left;
                now.Margin = new Thickness(28, 8, 0, 0);
                sync.Children.Add(now);
            }
            void Toggle() => options.IsEnabled = keep.IsChecked == true;
            keep.Checked += (_, _) => Toggle();
            keep.Unchecked += (_, _) => Toggle();
            Toggle();
            AddRow("Synchronization", sync);
        }

        var buttons = Shell.ButtonRow(
            Shell.Button("OK", () =>
            {
                string newUrl = url.Text.Trim();
                if (editableUrl && newUrl != item.Url)
                {
                    try { app.Store.RefreshAddress(item.Id, newUrl); }
                    catch (ArgumentException)
                    {
                        MessageBox.Show(this, "That isn't a link Haul can download. " + LinkDetection.UnsupportedMessage, "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                }
                if ((description.Text.Trim()) != (item.Description ?? "")) app.Store.SetDescription(item.Id, description.Text);
                if (keep is not null)
                {
                    bool on = keep.IsChecked == true;
                    int? minutes = SyncIntervals.Selected(interval!);
                    bool? keepBackup = backup!.IsChecked == app.Settings.Current.Sync.KeepBackup ? null : backup.IsChecked == true;
                    if (on != item.KeepsInSync || (on && (minutes != item.Sync?.IntervalMinutes || keepBackup != item.Sync?.KeepBackup)))
                        app.Store.SetSync(item.Id, on, minutes, keepBackup);
                }
                Close();
            }, isDefault: true),
            Shell.Button("Cancel", Close, isCancel: true));
        grid.Margin = new Thickness(0, 0, Shell.ScrollBarRoom, 0);
        var panel = Shell.AboveButtons(new ScrollViewer { Content = grid, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, buttons);
        panel.Margin = new Thickness(20);
        Content = panel;
    }
}

/// <summary>The "how often" drop-down for synchronization.</summary>
public static class SyncIntervals
{
    /// <summary>"Default (Settings)" first, then the choices; <paramref name="minutes"/> null selects the default.</summary>
    public static ComboBox Combo(int? minutes, bool withDefault = true)
    {
        var box = new ComboBox { MinWidth = 170 };
        if (withDefault) box.Items.Add(new Choice("As in Settings", null));
        foreach (var (label, m) in SyncSettings.IntervalChoices) box.Items.Add(new Choice(label, m));
        if (minutes is int custom && !SyncSettings.IntervalChoices.Any(c => c.Minutes == custom))
            box.Items.Add(new Choice($"Every {Format.Duration(custom * 60.0)}", custom));
        box.SelectedItem = box.Items.OfType<Choice>().FirstOrDefault(c => Equals(c.Value, minutes)) ?? box.Items[0];
        return box;
    }

    public static int? Selected(ComboBox box) => (box.SelectedItem as Choice)?.Value as int?;
}

/// <summary>"All downloads finished — sleeping in 60 seconds" with Cancel.</summary>
public sealed class WhenDoneWindow : Window
{
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    int _left = 60;

    public WhenDoneWindow(WhenDoneRequest request)
    {
        var action = request.Action;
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
            _ => "close",
        };
        var countdown = Shell.Text("", 13);
        void Refresh() => countdown.Text = $"Haul will {what} in {_left} seconds.";
        Refresh();
        void Go()
        {
            _timer.Stop();
            Close();
            SystemActions.Execute(action, () => App.Current.ExitHaul(confirm: false));
        }
        _timer.Tick += (_, _) => { if (--_left <= 0) Go(); else Refresh(); };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(Shell.Text(request.QueueId == QueueSettings.MainId ? "All downloads are finished" : $"{request.QueueName} is finished", 16, bold: true));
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
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowFitter.AttachAt(this, WindowFitter.Corner.TopRight, 24, 120);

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
                    .Where(l => LinkDetection.AsWebLink(l) is not null).Take(1));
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

/// <summary>"Preview contents": the files inside a ZIP on the server, read without downloading it (ZipPreview).</summary>
public sealed class ZipPreviewWindow : Window
{
    public sealed record Row(string Name, string Size, string Modified, string Note)
    {
        public override string ToString() => Name;   // for screen readers
    }

    readonly CancellationTokenSource _cts = new();

    public ZipPreviewWindow(Uri url, IReadOnlyDictionary<string, string>? headers, System.Net.NetworkCredential? credential, string? fileName = null)
    {
        Theme.Attach(this);
        Title = "Inside " + (fileName ?? Uri.UnescapeDataString(url.Segments.LastOrDefault() ?? "the ZIP file"));
        Width = 640;
        Height = 480;
        MinWidth = 420;
        MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var status = Shell.Text("Reading the list of files from the server…", subtle: true);
        var list = new ListView { Margin = new Thickness(0, 10, 0, 0) };
        var view = new GridView();
        GridViewColumn Col(string header, string path, double width) => new() { Header = header, Width = width, DisplayMemberBinding = new System.Windows.Data.Binding(path) };
        view.Columns.Add(Col("Name", nameof(Row.Name), 330));
        view.Columns.Add(Col("Size", nameof(Row.Size), 90));
        view.Columns.Add(Col("Date", nameof(Row.Modified), 165));
        view.Columns.Add(Col("", nameof(Row.Note), 100));
        list.View = view;
        Shell.FillWithFirstColumn(list, view, 140);
        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(status, Dock.Top);
        root.Children.Add(status);
        var buttons = Shell.ButtonRow(Shell.Button("Close", Close, isDefault: true, isCancel: true));
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(list);
        Content = root;
        Closed += (_, _) => _cts.Cancel();
        Loaded += async (_, _) =>
        {
            try
            {
                var listing = await ZipPreview.ListAsync(url, headers, _cts.Token, credential);
                if (!listing.CanPreview)
                {
                    status.Text = listing.Problem ?? "Haul can't look inside this file before downloading it.";
                    return;
                }
                int files = listing.Entries.Count(e => !e.IsFolder);
                long total = ZipSummary.UnpackedSize(listing.Entries);   // saturating: sizes come from the server
                bool encrypted = listing.Entries.Any(e => e.IsEncrypted);
                status.Text = $"{Shell.Count(files, "file")}, {Format.Bytes(total)} when unpacked"
                    + (listing.FileSize is { } z ? $" · {ZipSummary.Size(z)} to download" : "")
                    + (encrypted ? " · 🔒 some files need a password to unpack" : "")
                    + (string.IsNullOrWhiteSpace(listing.Comment) ? "" : "\nComment: " + listing.Comment.Trim());
                list.ItemsSource = listing.Entries
                    .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(e => new Row(
                        (e.IsFolder ? "📁 " : "") + e.Name,
                        e.IsFolder ? "" : ZipSummary.Size(e.Size),
                        e.Modified is { } m ? m.ToString("g", System.Globalization.CultureInfo.CurrentCulture) : "",
                        e.IsEncrypted ? "🔒 password" : ""))
                    .ToList();
            }
            catch (OperationCanceledException) { }
            catch (HaulException ex) { status.Text = "Haul couldn't read the file list: " + LinkCredentials.Redact(ex.Message, credential?.Password); }
            catch (Exception ex) { status.Text = "Haul couldn't read the file list: " + LinkCredentials.Redact(ex.Message, credential?.Password); }
        };
    }
}
