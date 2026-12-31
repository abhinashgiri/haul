using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Haul.Core;
using Haul.Core.App;
using Microsoft.Win32;

namespace Haul.App;

/// <summary>
/// Settings (port of SettingsView.swift plus IDM's extras). Edits a copy; "Save" applies it all at once, so
/// running downloads pick up new limits straight away.
/// </summary>
public sealed class SettingsWindow : Window
{
    readonly App _app = App.Current;
    readonly AppSettings _s;
    /// <summary>The settings as they were when this window opened, to tell what was changed here.</summary>
    readonly AppSettings _opened;
    /// <summary>The pages, listed on the left: tabs above the page took two rows, which swapped places when clicked.</summary>
    readonly TabControl _tabs = new() { Margin = new Thickness(12, 12, 12, 0), TabStripPlacement = Dock.Left };
    readonly Dictionary<string, TabItem> _tabByKey = [];
    readonly List<Func<string?>> _validators = [];
    readonly List<Action> _afterSave = [];

    public SettingsWindow()
    {
        Theme.Attach(this);
        Title = "Haul settings";
        Width = 840;
        Height = 600;
        MinWidth = 700;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _opened = _app.Settings.Current.Clone();
        _s = _opened.Clone();

        AddTab("general", "General", General());
        AddTab("connections", "Connections", Connections());
        AddTab("video", "Video", Video());
        AddTab("browser", "Browser", Browser());
        AddTab("categories", "Categories", Categories());
        AddTab("queues", "Queues & Scheduler", Queues());
        AddTab("sync", "Synchronization", Synchronization());
        AddTab("notifications", "Notifications", Notifications());
        var context = new SettingsContext(_s, this, _validators, _afterSave);
        AddTab("network", "Network", Extensions.NetworkTab(context));
        AddTab("logins", "Site logins", Extensions.LoginsTab(context));

        var buttons = Shell.ButtonRow(Shell.Button("Save", Save, isDefault: true), Shell.Button("Cancel", Close, isCancel: true));
        buttons.Margin = new Thickness(12);
        Content = Shell.AboveButtons(_tabs, buttons);
    }

    public void SelectTab(string? key)
    {
        if (key is not null && _tabByKey.TryGetValue(key, out var tab)) _tabs.SelectedItem = tab;
    }

    void AddTab(string key, string header, UIElement content)
    {
        var tab = new TabItem { Header = header, Padding = new Thickness(4, 0, 14, 0), Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(18, 8, 18, 12) } };
        System.Windows.Automation.AutomationProperties.SetAutomationId(tab, "SettingsTab_" + key);
        _tabByKey[key] = tab;
        _tabs.Items.Add(tab);
    }

    void Save()
    {
        foreach (var v in _validators)
            if (v() is { } problem) { MessageBox.Show(this, problem, "Haul", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        // A new download folder counts from now on: the Add dialog must not keep suggesting the folders used before it.
        if (_s.DownloadFolder != _opened.DownloadFolder || _s.SortIntoFolders != _opened.SortIntoFolders) _s.LastFolders.Clear();
        _app.Settings.Apply(_opened, _s);   // only what was changed here; Haul saves things of its own meanwhile
        foreach (var after in _afterSave)
        {
            try { after(); } catch (Exception e) { MessageBox.Show(this, e.Message, "Haul", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        Close();
    }

    // MARK: Building blocks

    static StackPanel Page() => new();

    static TextBlock Heading(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(0, 14, 0, 6) };

    static TextBlock Note(string text) => Shell.Text(text, 12, subtle: true);

    static CheckBox Check(string label, bool value, Action<bool> set, string? note = null)
    {
        var c = new CheckBox { Content = label, IsChecked = value, Margin = new Thickness(0, 4, 0, 4), ToolTip = note };
        c.Checked += (_, _) => set(true);
        c.Unchecked += (_, _) => set(false);
        return c;
    }

    static Grid Row(string label, UIElement control)
    {
        var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(212) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var t = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 0) };
        g.Children.Add(t);
        Shell.NameAfterLabel(control, label);
        Grid.SetColumn((FrameworkElement)control, 1);
        g.Children.Add(control);
        return g;
    }

    static ComboBox Combo<T>(IEnumerable<(string Label, T Value)> choices, T current, Action<T> set)
    {
        var box = new ComboBox { MinWidth = 180, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var (label, value) in choices) box.Items.Add(new Choice(label, value));
        box.SelectedItem = box.Items.OfType<Choice>().FirstOrDefault(c => Equals(c.Value, current)) ?? (box.Items.Count > 0 ? box.Items[0] : null);
        box.SelectionChanged += (_, _) => { if (box.SelectedItem is Choice { Value: T v }) set(v); };
        return box;
    }

    static IEnumerable<(string, int)> SpeedChoices() =>
        new[] { ("No limit", 0) }.Concat(AppSettings.SpeedLimitChoicesKB.Select(kb => (Format.Speed(kb * 1000.0), kb)));

    static List<string> SplitList(string text) =>
        text.Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.TrimStart('*').TrimStart('.').ToLowerInvariant()).Where(x => x.Length > 0).Distinct().ToList();

    // MARK: Tabs

    UIElement General()
    {
        var p = Page();
        p.Children.Add(Heading("Saving"));
        var folder = new TextBox { Text = _s.DownloadFolder, VerticalContentAlignment = VerticalAlignment.Center };
        folder.TextChanged += (_, _) => _s.DownloadFolder = folder.Text.Trim();
        var browse = Shell.Button("Browse…", () =>
        {
            var d = new OpenFolderDialog { Title = "Choose where downloads are saved", InitialDirectory = Directory.Exists(folder.Text) ? folder.Text : null };
            if (d.ShowDialog(this) == true) folder.Text = d.FolderName;
        });
        var folderRow = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        folderRow.Children.Add(browse);
        folderRow.Children.Add(folder);
        p.Children.Add(Row("Download folder", folderRow));
        _validators.Add(() =>
        {
            return Shell.UsableFolder(_s.DownloadFolder) ? null : "Haul can't save to the download folder you chose. Please pick another one.";
        });
        p.Children.Add(Check("Sort files into category folders (Video, Music, Programs…)", _s.SortIntoFolders, v => _s.SortIntoFolders = v));
        p.Children.Add(Note("Folders for each category can be changed on the Categories tab."));
        var temp = new TextBox { Text = _s.TempFolder ?? "", VerticalContentAlignment = VerticalAlignment.Center };
        temp.TextChanged += (_, _) => _s.TempFolder = string.IsNullOrWhiteSpace(temp.Text) ? null : temp.Text.Trim();
        var tempBrowse = Shell.Button("Browse…", () =>
        {
            var d = new OpenFolderDialog { Title = "Choose a folder for unfinished downloads", InitialDirectory = Directory.Exists(temp.Text) ? temp.Text : null };
            if (d.ShowDialog(this) == true) temp.Text = d.FolderName;
        });
        var tempOpen = Shell.Button("Open", () => Shell.ShowInFolder(null, string.IsNullOrWhiteSpace(temp.Text) ? _s.DownloadFolder : temp.Text.Trim()));
        var tempRow = new DockPanel();
        DockPanel.SetDock(tempOpen, Dock.Right);
        DockPanel.SetDock(tempBrowse, Dock.Right);
        tempRow.Children.Add(tempOpen);
        tempRow.Children.Add(tempBrowse);
        tempRow.Children.Add(temp);
        p.Children.Add(Row("Temporary folder (optional)", tempRow));
        p.Children.Add(Note("Unfinished files (name.haul, with name.haul-state for resuming) are kept here and moved to the download folder when complete. Empty = next to the final file. Videos always use a .haul-media folder next to the file."));
        _validators.Add(() =>
        {
            if (_s.TempFolder is null) return null;
            return Shell.UsableFolder(_s.TempFolder) ? null : "Haul can't use the temporary folder you chose. Pick another one, or leave it empty.";
        });

        p.Children.Add(Heading("Starting"));
        p.Children.Add(Check("Start Haul when Windows starts (in the tray, next to the clock)", _s.StartWithWindows, v => _s.StartWithWindows = v));
        p.Children.Add(Check("Start waiting downloads when Haul starts", _s.StartQueuedOnLaunch, v => _s.StartQueuedOnLaunch = v,
            "Off: downloads that were running or waiting when Haul closed stay paused until you resume them."));
        p.Children.Add(Check("Ask before exiting while downloads are running", _s.ConfirmExit, v => _s.ConfirmExit = v));
        p.Children.Add(Check("Offer to download links I copy", _s.WatchClipboard, v => _s.WatchClipboard = v));
        p.Children.Add(Check("Keep download helpers up to date (yt-dlp, daily)", _s.AutoUpdateTools, v => _s.AutoUpdateTools = v));
        var updates = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        var checkNow = Shell.Button("Check now", async () =>
        {
            try
            {
                var found = await _app.CheckForUpdatesAsync(manual: true);
                MessageBox.Show(this, found is null ? $"You have the newest Haul ({App.Version})." : $"Haul {found.Version.ToString(3)} is available. Click the notification, or open {found.PageUrl}",
                    "Haul", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception) { MessageBox.Show(this, "Haul couldn't reach GitHub to check. Try again later.", "Haul", MessageBoxButton.OK, MessageBoxImage.Warning); }
        });
        DockPanel.SetDock(checkNow, Dock.Right);
        updates.Children.Add(checkNow);
        updates.Children.Add(Check("Tell me when a new Haul is out (checks weekly; never installs by itself)", _s.CheckForUpdates, v => _s.CheckForUpdates = v));
        p.Children.Add(updates);

        p.Children.Add(Heading("Look"));
        p.Children.Add(Row("Colours", Combo(new[] { ("Same as Windows", "system"), ("Light", "light"), ("Dark", "dark") }, _s.Theme, v => _s.Theme = v)));
        return p;
    }

    UIElement Connections()
    {
        var p = Page();
        p.Children.Add(Heading("Connections"));
        p.Children.Add(Row("Files at a time", Combo(Enumerable.Range(1, 10).Select(n => (n.ToString(), n)), _s.MaxSimultaneous, v => _s.MaxSimultaneous = v)));
        p.Children.Add(Note("For the main queue and queues without their own limit (Queues & Scheduler)."));
        p.Children.Add(Row("Connections per download", Combo(new[] { 1, 2, 4, 8, 16, 24, 32 }.Select(n => (n.ToString(), n)), _s.Connections, v => _s.Connections = v)));
        p.Children.Add(Check("Adapt connections automatically", _s.AdaptiveConnections, v => _s.AdaptiveConnections = v));
        p.Children.Add(Note("Starts with a few connections and adds more only while that makes the download faster. Some servers slow down or block downloads that use many connections; this avoids that."));
        p.Children.Add(Row("Max connections per server", Combo(new[] { ("No limit", 0), ("1", 1), ("2", 2), ("4", 4), ("8", 8), ("16", 16) }, _s.MaxConnectionsPerServer, v => _s.MaxConnectionsPerServer = v)));

        p.Children.Add(Heading("Speed limits"));
        p.Children.Add(Row("Each download", Combo(SpeedChoices(), _s.SpeedLimitKB, v => _s.SpeedLimitKB = v)));
        p.Children.Add(Row("All downloads together", Combo(SpeedChoices(), _s.TotalSpeedLimitKB, v => _s.TotalSpeedLimitKB = v)));
        p.Children.Add(Note("Leave some speed for others on your internet. Changes apply to running downloads at once. Some streamed videos keep the limit they started with, and don't share the total limit with other downloads. A download can have its own limit in the Add dialog."));

        p.Children.Add(Heading("Download quota"));
        p.Children.Add(Check("Download at most a set amount, then wait", _s.Quota.Enabled, v => _s.Quota.Enabled = v));
        var mb = new TextBox { Width = 80, Text = _s.Quota.MegaBytes.ToString(CultureInfo.InvariantCulture) };
        var minutes = new TextBox { Width = 60, Text = _s.Quota.Minutes.ToString(CultureInfo.InvariantCulture) };
        System.Windows.Automation.AutomationProperties.SetName(minutes, "Minutes");
        var quotaRow = new StackPanel { Orientation = Orientation.Horizontal };
        quotaRow.Children.Add(mb);
        quotaRow.Children.Add(new TextBlock { Text = "MB every", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) });
        quotaRow.Children.Add(minutes);
        quotaRow.Children.Add(new TextBlock { Text = "minutes", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        p.Children.Add(Row("Amount", quotaRow));
        p.Children.Add(Note("For plans with a data cap per hour: when the amount is reached, downloads pause and continue by themselves when the time is up (the list says when)."));
        _validators.Add(() =>
        {
            if (!int.TryParse(mb.Text.Trim(), out int m) || m < 1) return "Download quota: the amount should be a whole number of MB (1 or more).";
            if (!int.TryParse(minutes.Text.Trim(), out int t) || t < 1) return "Download quota: the time should be a whole number of minutes (1 or more).";
            _s.Quota.MegaBytes = m;
            _s.Quota.Minutes = t;
            return null;
        });
        return p;
    }

    UIElement Video()
    {
        var p = Page();
        p.Children.Add(Heading("Videos"));
        p.Children.Add(Row("Preferred quality", Combo(new[]
        {
            ("Best available", "best"), ("Up to 4K", "2160"), ("Up to 1440p", "1440"), ("Up to 1080p", "1080"), ("Up to 720p", "720"),
            ("Up to 480p", "480"), ("Audio only (M4A)", "audio"), ("Audio only (MP3)", "mp3"),
        }, _s.DefaultQuality, v => _s.DefaultQuality = v)));
        p.Children.Add(Note("Preselected in the Add dialog. Up to 1080p, Haul picks files that play in Windows' own Media Player. Higher qualities may need Microsoft's free AV1/VP9 video extensions or VLC."));
        p.Children.Add(Note("Only public videos can be downloaded. Haul never gets around copy protection (DRM)."));
        p.Children.Add(Heading("Helper programs"));
        p.Children.Add(Note("Videos need these programs, which come with Haul. Normal file downloads don't use them."));
        p.Children.Add(new HelperStatusPanel());
        return p;
    }

    UIElement Browser()
    {
        var p = Page();
        p.Children.Add(Heading("Browser downloads"));
        p.Children.Add(Check("Let Haul catch downloads from my browser", _s.BrowserIntegration, v => _s.BrowserIntegration = v));
        p.Children.Add(Check("Ask before each download from the browser", _s.AskBeforeBrowserDownloads, v => _s.AskBeforeBrowserDownloads = v));
        p.Children.Add(Note("When asking is off, files start at once. Video pages always show the quality choice."));
        var setup = Shell.Button("Set up browser extension…", () => _app.ShowExtensionSetup());
        setup.HorizontalAlignment = HorizontalAlignment.Left;
        setup.Margin = new Thickness(0, 8, 0, 0);
        p.Children.Add(setup);

        p.Children.Add(Heading("Leave these to the browser"));
        var min = new TextBox { Text = _s.Skip.MinSizeKB > 0 ? _s.Skip.MinSizeKB.ToString(CultureInfo.InvariantCulture) : "", Width = 100, HorizontalAlignment = HorizontalAlignment.Left };
        p.Children.Add(Row("Files smaller than (KB)", min));
        _validators.Add(() =>
        {
            string t = min.Text.Trim();
            if (t.Length == 0) { _s.Skip.MinSizeKB = 0; return null; }
            if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int kb) && kb >= 0) { _s.Skip.MinSizeKB = kb; return null; }
            return "The minimum size should be a whole number of kilobytes (for example 500), or empty.";
        });
        var types = new TextBox { Text = string.Join(", ", _s.Skip.Extensions) };
        types.TextChanged += (_, _) => _s.Skip.Extensions = SplitList(types.Text);
        p.Children.Add(Row("File types (e.g. jpg, gif)", types));
        p.Children.Add(Heading("Sites Haul never catches from"));
        var sites = new TextBox { Text = string.Join("\n", _s.Skip.SiteExceptions), AcceptsReturn = true, MinHeight = 90, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        System.Windows.Automation.AutomationProperties.SetName(sites, "Sites Haul never catches from");
        sites.TextChanged += (_, _) => _s.Skip.SiteExceptions = SplitList(sites.Text);
        p.Children.Add(sites);
        p.Children.Add(Note("One site per line, like example.com (also covers its subdomains)."));
        return p;
    }

    public sealed class CategoryRow
    {
        public string Name { get; set; } = "";
        public string Folder { get; set; } = "";
        public string Extensions { get; set; } = "";
        public string Sites { get; set; } = "";
    }

    static List<string> SplitSites(string text) =>
        text.Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant()).Where(x => x.Length > 0).Distinct().ToList();

    UIElement Categories()
    {
        var p = Page();
        p.Children.Add(Note("Files are sorted by their type. Turn on “Sort files into category folders” on the General tab to save each category in its own folder. Leave the folder empty to use a folder with the category's name inside your download folder."));
        var rows = new ObservableCollection<CategoryRow>(_s.Categories.Select(c => new CategoryRow
            { Name = c.Name, Folder = c.Folder ?? "", Extensions = string.Join(", ", c.Extensions), Sites = string.Join(", ", c.Sites) }));
        var grid = new DataGrid
        {
            ItemsSource = rows, AutoGenerateColumns = false, CanUserAddRows = true, CanUserDeleteRows = true, HeadersVisibility = DataGridHeadersVisibility.Column,
            Margin = new Thickness(0, 10, 0, 0), MinHeight = 260,
        };
        grid.Columns.Add(new DataGridTextColumn { Header = "Category", Binding = new System.Windows.Data.Binding(nameof(CategoryRow.Name)), Width = new DataGridLength(110) });
        grid.Columns.Add(new DataGridTextColumn { Header = "File types", Binding = new System.Windows.Data.Binding(nameof(CategoryRow.Extensions)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Sites (optional)", Binding = new System.Windows.Data.Binding(nameof(CategoryRow.Sites)), Width = new DataGridLength(130) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Folder (optional)", Binding = new System.Windows.Data.Binding(nameof(CategoryRow.Folder)), Width = new DataGridLength(170) });
        p.Children.Add(grid);
        p.Children.Add(Note("Select a row and press Delete to remove a category. “Other” always exists, for everything else. Sites (like example.com, also its subdomains) put every file from there in the category, whatever its type."));
        _validators.Add(() =>
        {
            grid.CommitEdit(DataGridEditingUnit.Row, true);
            _s.Categories = rows.Where(r => !string.IsNullOrWhiteSpace(r.Name))
                .DistinctBy(r => r.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(r => new CategoryDefinition { Name = r.Name.Trim(), Folder = string.IsNullOrWhiteSpace(r.Folder) ? null : r.Folder.Trim(), Extensions = SplitList(r.Extensions), Sites = SplitSites(r.Sites) })
                .ToList();
            return null;
        });
        return p;
    }

    UIElement Queues()
    {
        var p = Page();
        var queues = new ObservableCollection<QueueSettings>(_s.Queues);
        var list = new ListBox { ItemsSource = queues, DisplayMemberPath = nameof(QueueSettings.Name), Height = 120 };
        System.Windows.Automation.AutomationProperties.SetAutomationId(list, "QueueList");
        System.Windows.Automation.AutomationProperties.SetName(list, "Queues");
        var name = new TextBox();
        var max = Combo(new[] { ("Share “files at a time”", 0) }.Concat(Enumerable.Range(1, 10).Select(n => (n.ToString(), n))), 0, _ => { });
        var enabled = new CheckBox { Content = "Start this queue by itself at a set time", Margin = new Thickness(0, 8, 0, 4) };
        var start = new TextBox { Width = 80, HorizontalAlignment = HorizontalAlignment.Left };
        var stop = new TextBox { Width = 80, HorizontalAlignment = HorizontalAlignment.Left };
        var days = new WrapPanel();
        var dayBoxes = new Dictionary<DayOfWeek, CheckBox>();
        foreach (var d in new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday })
        {
            var c = new CheckBox { Content = CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(d), Margin = new Thickness(0, 0, 10, 0) };
            dayBoxes[d] = c;
            days.Children.Add(c);
        }
        var details = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        details.Children.Add(Row("Name", name));
        details.Children.Add(Row("Downloads at a time", max));
        details.Children.Add(enabled);
        details.Children.Add(Row("Start at (e.g. 02:00)", start));
        details.Children.Add(Row("Stop at (empty = run until done)", stop));
        details.Children.Add(Row("On these days (none = every day)", days));
        var tries = Combo(new[] { ("Don't retry", 0), ("1", 1), ("2", 2), ("3", 3), ("5", 5), ("10", 10), ("20", 20) }, 5, _ => { });
        var delay = Combo(new[] { ("10 seconds", 10), ("30 seconds", 30), ("1 minute", 60), ("2 minutes", 120), ("5 minutes", 300), ("15 minutes", 900) }, 30, _ => { });
        details.Children.Add(Row("Retry failed downloads", tries));
        details.Children.Add(Row("Wait between tries", delay));
        details.Children.Add(Note("Only for errors that may go away (network trouble, busy servers), not for missing files or full disks."));
        var whenDone = Combo(new (string, WhenDoneAction)[]
        {
            ("Do nothing", WhenDoneAction.Nothing), ("Put the PC to sleep", WhenDoneAction.Sleep), ("Hibernate the PC", WhenDoneAction.Hibernate),
            ("Shut down the PC", WhenDoneAction.Shutdown), ("Close Haul", WhenDoneAction.Exit), ("Run a program", WhenDoneAction.RunProgram),
        }, WhenDoneAction.Nothing, _ => { });
        var program = new TextBox();
        var programArgs = new TextBox();
        var programRow = new DockPanel();
        var browseProgram = Shell.Button("Browse…", () =>
        {
            var d = new OpenFileDialog { Title = "Program to run", Filter = "Programs (*.exe;*.bat;*.cmd)|*.exe;*.bat;*.cmd|All files|*.*" };
            if (d.ShowDialog(this) == true) program.Text = d.FileName;
        });
        DockPanel.SetDock(browseProgram, Dock.Right);
        programRow.Children.Add(browseProgram);
        programRow.Children.Add(program);
        var programPanel = new StackPanel();
        programPanel.Children.Add(Row("Program", programRow));
        programPanel.Children.Add(Row("Arguments (optional)", programArgs));
        void ShowProgram() => programPanel.Visibility = whenDone.SelectedItem is Choice { Value: WhenDoneAction.RunProgram } ? Visibility.Visible : Visibility.Collapsed;
        whenDone.SelectionChanged += (_, _) => ShowProgram();
        details.Children.Add(Row("When this queue is done", whenDone));
        details.Children.Add(programPanel);
        details.Children.Add(Note("Not done when you stop the queue yourself. Sleep, hibernate and shut down show a 60-second countdown first, so you can cancel."));

        QueueSettings? current = null;
        string? Store()
        {
            if (current is null) return null;
            if (name.Text.Trim().Length > 0) current.Name = name.Text.Trim();
            current.MaxSimultaneous = max.SelectedItem is Choice { Value: int m } ? m : 0;
            current.Schedule.Enabled = enabled.IsChecked == true;
            if (!TimeOnly.TryParse(start.Text.Trim(), CultureInfo.InvariantCulture, out var st))
                return $"“{current.Name}”: the start time should look like 02:00 or 23:30.";
            current.Schedule.StartTime = st;
            if (stop.Text.Trim().Length == 0) current.Schedule.StopTime = null;
            else if (TimeOnly.TryParse(stop.Text.Trim(), CultureInfo.InvariantCulture, out var sp)) current.Schedule.StopTime = sp;
            else return $"“{current.Name}”: the stop time should look like 07:00, or be empty.";
            current.Schedule.Days = dayBoxes.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
            current.RetryCount = tries.SelectedItem is Choice { Value: int t } ? t : 5;
            current.RetryDelaySeconds = delay.SelectedItem is Choice { Value: int dl } ? dl : 30;
            var action = whenDone.SelectedItem is Choice { Value: WhenDoneAction a } ? a : WhenDoneAction.Nothing;
            if (action == WhenDoneAction.RunProgram && program.Text.Trim().Length == 0)
                return $"“{current.Name}”: choose the program to run when the queue is done.";
            current.WhenDone = action;
            if (current.Id == QueueSettings.MainId) _s.WhenDone = action is WhenDoneAction.RunProgram ? WhenDoneAction.Nothing : action;
            current.WhenDoneProgram = program.Text.Trim().Length > 0 ? program.Text.Trim() : null;
            current.WhenDoneArguments = programArgs.Text.Trim().Length > 0 ? programArgs.Text.Trim() : null;
            return null;
        }
        void Load(QueueSettings? q)
        {
            current = q;
            details.IsEnabled = q is not null;
            if (q is null) return;
            name.Text = q.Name;
            max.SelectedItem = max.Items.OfType<Choice>().FirstOrDefault(c => Equals(c.Value, q.MaxSimultaneous)) ?? max.Items[0];
            enabled.IsChecked = q.Schedule.Enabled;
            start.Text = q.Schedule.StartTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            stop.Text = q.Schedule.StopTime?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
            foreach (var (d, c) in dayBoxes) c.IsChecked = q.Schedule.Days.Contains(d);
            static void Pick(ComboBox box, object value) =>
                box.SelectedItem = box.Items.OfType<Choice>().FirstOrDefault(c => Equals(c.Value, value)) ?? box.Items[0];
            if (!tries.Items.OfType<Choice>().Any(c => Equals(c.Value, q.RetryCount))) tries.Items.Add(new Choice(q.RetryCount.ToString(CultureInfo.InvariantCulture), q.RetryCount));
            if (!delay.Items.OfType<Choice>().Any(c => Equals(c.Value, q.RetryDelaySeconds))) delay.Items.Add(new Choice($"{q.RetryDelaySeconds} seconds", q.RetryDelaySeconds));
            Pick(tries, q.RetryCount);
            Pick(delay, q.RetryDelaySeconds);
            Pick(whenDone, _s.WhenDoneFor(q));
            program.Text = q.WhenDoneProgram ?? "";
            programArgs.Text = q.WhenDoneArguments ?? "";
            ShowProgram();
        }
        bool reverting = false;
        list.SelectionChanged += (_, e) =>
        {
            if (reverting) return;   // going back to the queue with the problem: don't check (and complain) twice
            if (Store() is { } problem)
            {
                MessageBox.Show(this, problem, "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
                reverting = true;
                try { list.SelectedItem = current; } finally { reverting = false; }
                return;
            }
            list.Items.Refresh();
            Load(list.SelectedItem as QueueSettings);
        };

        p.Children.Add(Heading("Queues"));
        p.Children.Add(Note("Downloads wait in a queue. The main queue starts downloads by itself; add more queues for things to download later, for example at night."));
        var listRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var side = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
        side.Children.Add(Shell.Button("Add queue", () =>
        {
            var q = new QueueSettings { Id = "q-" + Guid.NewGuid().ToString("N")[..8], Name = $"Queue {queues.Count + 1}" };
            q.Schedule.Enabled = false;
            queues.Add(q);
            list.SelectedItem = q;
        }));
        var remove = Shell.Button("Remove", () =>
        {
            if (list.SelectedItem is QueueSettings { Id: not QueueSettings.MainId } q)
            {
                current = null;
                queues.Remove(q);
                list.SelectedIndex = 0;
            }
        });
        remove.Margin = new Thickness(6, 6, 0, 0);
        side.Children.Add(remove);
        side.Children.Add(Note("Downloads in a removed queue move to the main queue."));
        ((FrameworkElement)side.Children[2]).Margin = new Thickness(6, 6, 0, 0);
        ((FrameworkElement)side.Children[2]).Width = 150;
        DockPanel.SetDock(side, Dock.Right);
        listRow.Children.Add(side);
        listRow.Children.Add(list);
        p.Children.Add(listRow);
        p.Children.Add(details);


        list.SelectedIndex = 0;
        Load(queues.FirstOrDefault());
        _validators.Add(() =>
        {
            if (Store() is { } problem) return problem;
            _s.Queues = queues.ToList();
            return null;
        });
        return p;
    }

    /// <summary>A sound choice: None / Windows sound / a .wav file (with Browse and Play).</summary>
    Grid SoundRow(string label, string current, Action<string> set, System.Media.SystemSound fallback)
    {
        var box = new ComboBox { MinWidth = 220 };
        box.Items.Add(new Choice("No sound", ""));
        box.Items.Add(new Choice("Windows sound", "default"));
        if (current is { Length: > 0 } && current != "default") box.Items.Add(new Choice(Path.GetFileName(current), current));
        box.Items.Add(new Choice("Choose a .wav file…", "?"));
        box.SelectedItem = box.Items.OfType<Choice>().FirstOrDefault(c => (string?)c.Value == current) ?? box.Items[0];
        object? last = box.SelectedItem;
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is not Choice { Value: string v }) return;
            if (v == "?")
            {
                var d = new OpenFileDialog { Title = "Choose a sound", Filter = "Sounds (*.wav)|*.wav" };
                if (d.ShowDialog(this) == true)
                {
                    var c = new Choice(Path.GetFileName(d.FileName), d.FileName);
                    box.Items.Insert(box.Items.Count - 1, c);
                    box.SelectedItem = c;
                }
                else box.SelectedItem = last;
                return;
            }
            last = box.SelectedItem;
            set(v);
        };
        var play = Shell.Button("▶", () =>
        {
            if (box.SelectedItem is Choice { Value: string v } && v.Length > 0)
                Sounds.Play(new AppSettings { PlaySound = true }, v, fallback);
        });
        play.MinWidth = 36;
        System.Windows.Automation.AutomationProperties.SetName(play, "Play: " + label);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(box);
        row.Children.Add(play);
        return Row(label, row);
    }

    UIElement Synchronization()
    {
        var p = Page();
        p.Children.Add(Heading("Keeping files up to date"));
        p.Children.Add(Note("Right-click a finished file and choose “Keep this file up to date” (or tick it in the Add dialog). Haul asks the server whether the file changed, using a tiny request, and downloads the new version when it did. The old file is replaced only when the new one is complete."));
        p.Children.Add(Check("Check files kept up to date", _s.Sync.Enabled, v => _s.Sync.Enabled = v));

        var useInterval = new RadioButton { Content = "Every", GroupName = "synchow", IsChecked = !_s.Sync.UseSchedule, VerticalAlignment = VerticalAlignment.Center };
        var interval = SyncIntervals.Combo(_s.Sync.IntervalMinutes, withDefault: false);
        interval.SelectionChanged += (_, _) => { if (SyncIntervals.Selected(interval) is int m) _s.Sync.IntervalMinutes = m; };
        System.Windows.Automation.AutomationProperties.SetName(interval, "Check every");
        var intervalRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        intervalRow.Children.Add(useInterval);
        intervalRow.Children.Add(new Border { Width = 8 });
        intervalRow.Children.Add(interval);
        p.Children.Add(intervalRow);

        var useSchedule = new RadioButton { Content = "At a set time", GroupName = "synchow", IsChecked = _s.Sync.UseSchedule, Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(useSchedule);
        useInterval.Checked += (_, _) => _s.Sync.UseSchedule = false;
        useSchedule.Checked += (_, _) => _s.Sync.UseSchedule = true;
        var time = new TextBox { Width = 80, HorizontalAlignment = HorizontalAlignment.Left, Text = _s.Sync.Schedule.StartTime.ToString("HH:mm", CultureInfo.InvariantCulture) };
        var days = new WrapPanel();
        var dayBoxes = new Dictionary<DayOfWeek, CheckBox>();
        foreach (var d in new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday })
        {
            var c = new CheckBox { Content = CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(d), Margin = new Thickness(0, 0, 10, 0), IsChecked = _s.Sync.Schedule.Days.Contains(d) };
            dayBoxes[d] = c;
            days.Children.Add(c);
        }
        var schedule = new StackPanel { Margin = new Thickness(24, 4, 0, 0) };
        schedule.Children.Add(Row("Time (e.g. 03:00)", time));
        schedule.Children.Add(Row("On these days (none = every day)", days));
        p.Children.Add(schedule);
        _validators.Add(() =>
        {
            if (!TimeOnly.TryParse(time.Text.Trim(), CultureInfo.InvariantCulture, out var t))
                return "Synchronization: the time should look like 03:00 or 23:30.";
            _s.Sync.Schedule.Enabled = true;
            _s.Sync.Schedule.StartTime = t;
            _s.Sync.Schedule.Days = dayBoxes.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
            return null;
        });
        p.Children.Add(Note("A file can have its own interval (Properties). Times missed while the PC was off are caught up once when Haul runs again."));

        p.Children.Add(Heading("When a file changed"));
        p.Children.Add(Check("Keep the previous version as “name (previous).ext”", _s.Sync.KeepBackup, v => _s.Sync.KeepBackup = v));
        p.Children.Add(Note("New versions download through the main queue's limits like any other download, and Haul tells you when a file was updated."));

        p.Children.Add(Heading("How a change is noticed"));
        p.Children.Add(Note("Haul compares the server's version tag (ETag), else its “last modified” date, else the file size. A few servers send none of these; their files can't be checked this way (Haul then says so instead of guessing). Haul never downloads the whole file just to compare it."));
        return p;
    }

    UIElement Notifications()
    {
        var p = Page();
        p.Children.Add(Heading("When a download finishes"));
        p.Children.Add(Check("Show the “Download complete” box (Open / Open folder)", _s.ShowCompleteDialog, v => _s.ShowCompleteDialog = v));
        p.Children.Add(Check("Show a Windows notification (when the box is off)", _s.NotifyOnComplete, v => _s.NotifyOnComplete = v));
        p.Children.Add(Check("Play sounds", _s.PlaySound, v => _s.PlaySound = v));
        p.Children.Add(Heading("Sounds"));
        p.Children.Add(SoundRow("Download complete", _s.Sounds.Complete, v => _s.Sounds.Complete = v, System.Media.SystemSounds.Asterisk));
        p.Children.Add(SoundRow("Download failed", _s.Sounds.Failed, v => _s.Sounds.Failed = v, System.Media.SystemSounds.Hand));
        p.Children.Add(SoundRow("Download added", _s.Sounds.Added, v => _s.Sounds.Added = v, System.Media.SystemSounds.Asterisk));
        p.Children.Add(SoundRow("All downloads finished", _s.Sounds.AllDone, v => _s.Sounds.AllDone = v, System.Media.SystemSounds.Exclamation));
        p.Children.Add(Note("Choose a Windows sound, no sound, or your own .wav file."));
        p.Children.Add(Heading("Safety"));
        p.Children.Add(Check("Ask Windows' antivirus to check each finished file", _s.ScanAfterDownload, v => _s.ScanAfterDownload = v));
        p.Children.Add(Note("Uses the antivirus already on your PC (usually Microsoft Defender). Downloaded programs are also marked as coming from the internet, so Windows warns before running them."));
        var av = new TextBox { Text = _s.AntivirusProgram ?? "" };
        var avArgs = new TextBox { Text = _s.AntivirusArguments };
        var avRow = new DockPanel();
        var avBrowse = Shell.Button("Browse…", () =>
        {
            var d = new OpenFileDialog { Title = "Antivirus program", Filter = "Programs (*.exe;*.com)|*.exe;*.com" };
            if (d.ShowDialog(this) == true) av.Text = d.FileName;
        });
        DockPanel.SetDock(avBrowse, Dock.Right);
        avRow.Children.Add(avBrowse);
        avRow.Children.Add(av);
        p.Children.Add(Row("Use this program instead (optional)", avRow));
        p.Children.Add(Row("Its arguments", avArgs));
        p.Children.Add(Note("[File] is replaced by the downloaded file (quoted for you). Example for Defender: C:\\Program Files\\Windows Defender\\MpCmdRun.exe with -Scan -ScanType 3 -File [File]. Haul tells you when the program reports a problem. Only .exe/.com programs (no batch files or scripts)."));
        _validators.Add(() =>
        {
            string path = av.Text.Trim().Trim('"');
            _s.AntivirusProgram = path.Length > 0 ? path : null;
            _s.AntivirusArguments = avArgs.Text.Trim().Length > 0 ? avArgs.Text.Trim() : "[File]";
            if (path.Length > 0 && !Antivirus.IsAllowedProgram(path)) return Antivirus.NotAllowedMessage;
            if (path.Length > 0 && !File.Exists(path)) return "The antivirus program you chose isn't there. Choose it again, or leave the box empty.";
            return null;
        });
        return p;
    }
}
