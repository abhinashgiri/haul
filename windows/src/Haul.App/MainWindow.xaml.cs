using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Haul.Core;
using Haul.Core.App;

namespace Haul.App;

/// <summary>A sidebar entry: All, Active, Completed, Unfinished, Synchronization, a category or a queue.</summary>
public sealed class SidebarEntry : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required Func<DownloadItem, bool> Filter { get; init; }
    public string? QueueId { get; init; }
    public bool IsHeader { get; init; }
    public FontWeight Weight => IsHeader ? FontWeights.SemiBold : FontWeights.Normal;
    int _count;
    public int Count { get => _count; set { if (_count != value) { _count = value; PropertyChanged?.Invoke(this, new(nameof(CountText))); } } }
    public string CountText => Count > 0 ? Count.ToString() : "";
    /// <summary>What screen readers say for the row (without it: the type's name).</summary>
    public override string ToString() => Label.Trim();
}

public partial class MainWindow : Window
{
    public static readonly RoutedCommand AddCommand = new(), PasteCommand = new(), DeleteCommand = new(), DeleteFileCommand = new(),
        SelectAllCommand = new(), PropertiesCommand = new(), OpenCommand = new();

    const string SyncKey = "sync";

    readonly App _app = App.Current;
    readonly ObservableCollection<DownloadRow> _rows = [];
    readonly Dictionary<Guid, DownloadRow> _byId = [];
    readonly ObservableCollection<SidebarEntry> _sidebar = [];
    readonly ICollectionView _view;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly Dictionary<string, (GridViewColumn Column, string Label, string SortBy)> _columns;
    SidebarEntry? _current;
    bool _toldAboutTray;

    public MainWindow()
    {
        InitializeComponent();
        Theme.Attach(this);
        List.ItemsSource = _rows;
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => o is DownloadRow r && (_current?.Filter(r.Item) ?? true);
        Sidebar.ItemsSource = _sidebar;
        _columns = new()
        {
            ["name"] = (ColName, "Name", nameof(DownloadRow.Name)),
            ["size"] = (ColSize, "Size", nameof(DownloadRow.SortSize)),
            ["progress"] = (ColProgress, "Progress", nameof(DownloadRow.SortProgress)),
            ["speed"] = (ColSpeed, "Speed", nameof(DownloadRow.SortSpeed)),
            ["eta"] = (ColEta, "Time left", nameof(DownloadRow.SortEta)),
            ["status"] = (ColStatus, "Status", nameof(DownloadRow.SortStatus)),
            ["group"] = (ColGroup, "Playlist", nameof(DownloadRow.GroupText)),
            ["sync"] = (ColSync, "Last checked", nameof(DownloadRow.SyncText)),
            ["added"] = (ColAdded, "Added", nameof(DownloadRow.SortAdded)),
        };

        CommandBindings.Add(new CommandBinding(AddCommand, (_, _) => _app.ShowAdd()));
        CommandBindings.Add(new CommandBinding(PasteCommand, (_, e) =>
        {
            if (Keyboard.FocusedElement is TextBox) { e.Handled = false; return; }
            try { if (Clipboard.ContainsText()) _app.LinkDropped(Clipboard.GetText()); } catch (Exception) { }
        }));
        CommandBindings.Add(new CommandBinding(DeleteCommand, (_, _) => RemoveSelected(deleteFile: false)));
        CommandBindings.Add(new CommandBinding(DeleteFileCommand, (_, _) => RemoveSelected(deleteFile: true)));
        CommandBindings.Add(new CommandBinding(SelectAllCommand, (_, e) =>
        {
            if (Keyboard.FocusedElement is TextBox) { e.Handled = false; return; }
            List.SelectAll();
            List.Focus();
        }));
        CommandBindings.Add(new CommandBinding(PropertiesCommand, (_, _) => Properties_Click(this, new RoutedEventArgs())));
        CommandBindings.Add(new CommandBinding(OpenCommand, (_, _) => OpenOrResume()));

        foreach (var item in _app.Store.Items) AddRow(item);
        var store = _app.Store;
        store.ItemAdded += (_, item) => Dispatcher.BeginInvoke(() => { AddRow(item); Refresh(); });
        store.ItemChanged += (_, item) => Dispatcher.BeginInvoke(() =>
        {
            if (!_byId.TryGetValue(item.Id, out var row)) return;
            var before = row.Item;
            bool reshape = before.State != item.State || before.QueueId != item.QueueId || before.KeepsInSync != item.KeepsInSync || before.GroupId != item.GroupId;
            row.Update(item);
            if (reshape) Refresh();
        });
        store.ItemRemoved += (_, item) => Dispatcher.BeginInvoke(() =>
        {
            if (_byId.Remove(item.Id, out var row)) _rows.Remove(row);
            Refresh();
        });
        store.ListChanged += (_, _) => Dispatcher.BeginInvoke(Reload);
        _app.SettingsChanged += OnSettingsChanged;

        // The order the user dragged the columns to, if any.
        var usual = Columns.Columns.Select(c => KeyOf(c)!).ToList();
        _columnOrder = WindowPlacement.RestoreOrder(usual, _app.Settings.Current.ColumnOrder).Select(k => _columns[k].Column).ToList();
        RestoreLayout();
        Columns.Columns.CollectionChanged += (_, e) =>
        {
            // Dragging a header is a Move; showing and hiding (ApplyHiddenColumns) clears and adds.
            if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Move) return;
            var order = WindowPlacement.MergeOrder(_columnOrder.Select(c => KeyOf(c)!).ToList(), Columns.Columns.Select(c => KeyOf(c)!).ToList());
            _columnOrder = order.Select(k => _columns[k].Column).ToList();
            Dispatcher.BeginInvoke(() => _app.Settings.Update(s => s.ColumnOrder = order));
        };
        List.SizeChanged += (_, _) => FitNameColumn();
        SetUpColumnMenu();
        SetUpFileDrag();
        BuildSidebar();
        Refresh();
        _timer.Tick += (_, _) =>
        {
            UpdateStatus();
            // "Retrying in 25 s (2/5)" counts down.
            foreach (var row in _rows) if (row.Item.WaitingToRetry) row.Update(row.Item);
        };
        _timer.Start();
        // Submenus need an entry to open; their real items are built each time they open.
        MenuQueues.Items.Add(new MenuItem { Header = "…" });
        MenuSpeedLimiter.Items.Add(new MenuItem { Header = "…" });

        DragEnter += OnDragOver;
        DragOver += OnDragOver;
        Drop += (_, e) => { foreach (var link in DropLinks.Get(e.Data)) _app.LinkDropped(link); e.Handled = true; };
        Closing += OnClosing;
    }

    void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = DropLinks.Has(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void OnClosing(object? sender, CancelEventArgs e)
    {
        SaveLayout();
        if (_app.IsExiting) return;
        // Closing the window keeps Haul running in the tray, like IDM.
        e.Cancel = true;
        Hide();
        if (!_toldAboutTray)
        {
            _toldAboutTray = true;
            _app.Tray.Notify("Haul is still running", "Downloads continue in the background. Click the Haul icon near the clock to open it, or right-click it to exit.");
        }
    }

    // Settings are saved often in the background (the extension's check-in, update checks), and rebuilding the
    // sidebar re-filters the list, which would drop all but one selected row: keep the selection.
    void OnSettingsChanged() => KeepSelection(() =>
    {
        BuildSidebar();
        ApplyGrouping();
        ApplyHiddenColumns(_app.Settings.Current.HiddenColumns);
    });

    /// <summary>Runs something that resets the list's view (re-filter, sort, grouping) and puts a multi-row selection back.</summary>
    void KeepSelection(Action action)
    {
        var selected = List.SelectedItems.Count > 1 ? List.SelectedItems.OfType<DownloadRow>().ToList() : null;
        action();
        if (selected is null) return;
        foreach (var row in selected)
            if (!List.SelectedItems.Contains(row) && _view.Contains(row)) List.SelectedItems.Add(row);
    }

    // MARK: Layout (window size, columns, sorting, grouping): remembered between runs

    void RestoreLayout()
    {
        var s = _app.Settings.Current;
        // Older Haul didn't save the scaling; its values were in units of the primary screen's.
        var monitors = WindowFitter.Monitors();
        double systemScale = monitors.FirstOrDefault(m => m.Primary) is { Scale: > 0 } primary ? primary.Scale : 1;
        if (WindowPlacement.Restore(s.MainWindowBounds, s.MainWindowBounds?.Scale is > 0 and var saved ? saved : systemScale, monitors) is { } place)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = place.Pixels.Left / systemScale;
            Top = place.Pixels.Top / systemScale;
            Width = place.Pixels.Width / place.Monitor.Scale;
            Height = place.Pixels.Height / place.Monitor.Scale;
            if (s.MainWindowBounds!.Maximized) WindowState = WindowState.Maximized;
            // Exactly there, also on a monitor with another scaling than the primary one (then WPF may have resized it).
            else SourceInitialized += (_, _) =>
            {
                WindowFitter.MoveTo(new System.Windows.Interop.WindowInteropHelper(this).Handle, place.Pixels.Left, place.Pixels.Top);
                Width = place.Pixels.Width / place.Monitor.Scale;
                Height = place.Pixels.Height / place.Monitor.Scale;
            };
        }
        foreach (var (key, (column, _, _)) in _columns)
            if (s.ColumnWidths.TryGetValue(key, out double w) && w is >= 20 and <= 2000) column.Width = w;
        ApplyHiddenColumns(s.HiddenColumns);
        ApplySort(s.SortColumn, s.SortDescending);
        ApplyGrouping();
    }

    /// <summary>Remembers window size and column widths (when the window hides and when Haul exits).</summary>
    public void SaveLayout()
    {
        if (!IsLoaded) return;
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (r.IsEmpty || r.Width < 100) return;
        var bounds = new WindowBounds { Left = r.Left, Top = r.Top, Width = r.Width, Height = r.Height, Maximized = WindowState == WindowState.Maximized,
            Scale = VisualTreeHelper.GetDpi(this).DpiScaleX };
        var widths = _columns.ToDictionary(c => c.Key, c => Math.Round(double.IsNaN(c.Value.Column.Width) ? c.Value.Column.ActualWidth : c.Value.Column.Width));
        var s = _app.Settings.Current;
        bool same = s.MainWindowBounds is { } old && old.Left == bounds.Left && old.Top == bounds.Top && old.Width == bounds.Width
            && old.Height == bounds.Height && old.Maximized == bounds.Maximized && old.Scale == bounds.Scale
            && widths.All(w => s.ColumnWidths.TryGetValue(w.Key, out var v) && v == w.Value);
        if (same) return;
        try { _app.Settings.Update(st => { st.MainWindowBounds = bounds; st.ColumnWidths = widths; }); } catch (Exception) { }
    }

    void Header_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } column } || column == null) return;
        var key = _columns.FirstOrDefault(c => c.Value.Column == column).Key;
        if (key is null) return;
        var s = _app.Settings.Current;
        // Click: ascending → descending → back to queue order.
        (string? newKey, bool desc) = s.SortColumn != key ? (key, false) : !s.SortDescending ? (key, true) : (null, false);
        ApplySort(newKey, desc);
        _app.Settings.Update(st => { st.SortColumn = newKey; st.SortDescending = desc; });
    }

    void SortReset_Click(object sender, RoutedEventArgs e)
    {
        ApplySort(null, false);
        _app.Settings.Update(st => { st.SortColumn = null; st.SortDescending = false; });
    }

    void ApplySort(string? key, bool descending) => KeepSelection(() => ApplySortNow(key, descending));

    void ApplySortNow(string? key, bool descending)
    {
        using (_view.DeferRefresh())
        {
            _view.SortDescriptions.Clear();
            foreach (var (k, (column, label, _)) in _columns) column.Header = label;
            var live = _view as ICollectionViewLiveShaping;
            if (live is { CanChangeLiveSorting: true }) live.LiveSortingProperties.Clear();
            if (key is not null && _columns.TryGetValue(key, out var c))
            {
                _view.SortDescriptions.Add(new SortDescription(c.SortBy, descending ? ListSortDirection.Descending : ListSortDirection.Ascending));
                c.Column.Header = c.Label + (descending ? " ▼" : " ▲");
                if (live is { CanChangeLiveSorting: true })
                {
                    live.LiveSortingProperties.Add(c.SortBy);
                    live.IsLiveSorting = true;   // re-sorts as speeds and progress change
                }
            }
            else if (live is { CanChangeLiveSorting: true }) live.IsLiveSorting = false;
        }
    }

    void ApplyGrouping()
    {
        bool want = _app.Settings.Current.GroupPlaylists;
        MenuGroup.IsChecked = want;
        bool has = _view.GroupDescriptions.Count > 0;
        if (want == has) return;
        KeepSelection(() =>
        {
            if (want) _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(DownloadRow.GroupKey)));
            else _view.GroupDescriptions.Clear();
        });
    }

    void GroupPlaylists_Click(object sender, RoutedEventArgs e) => _app.Settings.Update(s => s.GroupPlaylists = MenuGroup.IsChecked);

    // MARK: Columns shown (right-click a column header)

    List<GridViewColumn> _columnOrder = [];

    /// <summary>Shows every column except the hidden ones, in their usual order. The name column always shows.</summary>
    void ApplyHiddenColumns(IEnumerable<string> hidden)
    {
        var hide = hidden.Where(k => k != "name").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wanted = _columnOrder.Where(c => !hide.Contains(KeyOf(c) ?? "")).ToList();
        if (Columns.Columns.SequenceEqual(wanted)) return;
        double othersBefore = OtherColumns();
        Columns.Columns.Clear();
        foreach (var c in wanted) Columns.Columns.Add(c);
        if (_listRoom <= 0) return;
        // A column came or went: the name gives or takes the room, if everything fitted before.
        ColName.Width = WindowPlacement.FillColumn(ColName.Width, othersBefore, _listRoom, OtherColumns(), _listRoom, MinNameWidth);
    }

    const double MinNameWidth = 160;
    /// <summary>What the columns could use when last looked at.</summary>
    double _listRoom;

    double OtherColumns() => Columns.Columns.Where(c => c != ColName).Sum(c => double.IsNaN(c.Width) ? c.ActualWidth : c.Width);

    /// <summary>The name column follows the window's width, so the columns fill the list without a horizontal scroll bar.</summary>
    void FitNameColumn()
    {
        double room = Math.Floor(List.ActualWidth) - 24;   // the row's padding and the vertical scroll bar
        double others = OtherColumns();
        if (room <= 0 || room == _listRoom) return;
        // At the start the remembered widths count; without any, the name takes what is left.
        if (_listRoom > 0) ColName.Width = WindowPlacement.FillColumn(ColName.Width, others, _listRoom, others, room, MinNameWidth);
        else if (!_app.Settings.Current.ColumnWidths.ContainsKey("name")) ColName.Width = Math.Max(MinNameWidth, room - others);
        _listRoom = room;
    }

    string? KeyOf(GridViewColumn column) => _columns.FirstOrDefault(c => c.Value.Column == column).Key;

    void SetUpColumnMenu()
    {
        List.PreviewMouseRightButtonUp += (_, e) =>
        {
            if (FindParent<GridViewColumnHeader>(e.OriginalSource as DependencyObject) is null) return;
            e.Handled = true;
            var menu = new ContextMenu { PlacementTarget = List };
            var hidden = _app.Settings.Current.HiddenColumns.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var column in _columnOrder)
            {
                if (KeyOf(column) is not { } key) continue;
                var item = new MenuItem { Header = _columns[key].Label, IsCheckable = true, IsChecked = !hidden.Contains(key), IsEnabled = key != "name" };
                item.Click += (_, _) => _app.Settings.Update(s =>
                {
                    s.HiddenColumns.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
                    if (!item.IsChecked) s.HiddenColumns.Add(key);
                });
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
            var all = new MenuItem { Header = "Show all columns" };
            all.Click += (_, _) => _app.Settings.Update(s => s.HiddenColumns.Clear());
            menu.Items.Add(all);
            menu.IsOpen = true;
        };
    }

    static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null && d is not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    // MARK: Dragging finished files out of the list

    /// <summary>Drag finished downloads from the list into Explorer, a mail or a chat (starts on a selected finished row).</summary>
    void SetUpFileDrag()
    {
        Point? start = null;
        List.PreviewMouseLeftButtonDown += (_, e) =>
        {
            start = null;
            if (FindParent<ListViewItem>(e.OriginalSource as DependencyObject) is { IsSelected: true, DataContext: DownloadRow { Item.State: DownloadState.Done } })
                start = e.GetPosition(List);
        };
        List.PreviewMouseLeftButtonUp += (_, _) => start = null;
        List.PreviewMouseMove += (_, e) =>
        {
            if (start is not { } from || e.LeftButton != MouseButtonState.Pressed) return;
            var now = e.GetPosition(List);
            if (Math.Abs(now.X - from.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(now.Y - from.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            start = null;
            var files = SelectedItems().Where(i => i.State == DownloadState.Done && i.SavedPath is { } p && File.Exists(p))
                .Select(i => i.SavedPath!).ToArray();
            if (files.Length > 0) Shell.DragFiles(List, files);
        };
    }

    // MARK: Rows

    void AddRow(DownloadItem item)
    {
        if (_byId.ContainsKey(item.Id)) return;
        var row = new DownloadRow(item);
        _byId[item.Id] = row;
        _rows.Add(row);
    }

    /// <summary>Order changed: rebuild the list in the store's order, keeping the selection.</summary>
    void Reload()
    {
        var selected = SelectedIds().ToHashSet();
        _rows.Clear();
        _byId.Clear();
        foreach (var item in _app.Store.Items) AddRow(item);
        foreach (var row in _rows.Where(r => selected.Contains(r.Id))) List.SelectedItems.Add(row);
        Refresh();
    }

    void Refresh()
    {
        // CollectionView.Refresh resets the list, and a reset keeps only one selected row: put the whole
        // selection back (Ctrl+A, Shift-click) so Pause/Delete/Export act on every selected download.
        KeepSelection(_view.Refresh);
        foreach (var entry in _sidebar) entry.Count = entry.IsHeader ? 0 : _rows.Count(r => entry.Filter(r.Item));
        EmptyHint.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        EmptyHintText.Text = _current?.Key == SyncKey
            ? "Right-click a finished file and choose “Keep this file up to date”: Haul checks the server and downloads new versions."
            : "Click “Add link”, paste a link with Ctrl+V, or drag a link onto this window.";
        UpdateStatus();
    }

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateStatus();

    void UpdateStatus()
    {
        int running = _rows.Count(r => r.Item.State == DownloadState.Running);
        int waiting = _rows.Count(r => r.Item.State is DownloadState.Queued or DownloadState.Scheduled);
        int selected = List.SelectedItems.Count;
        StatusText.Text = $"{_rows.Count} download{(_rows.Count == 1 ? "" : "s")}  ·  {running} downloading  ·  {waiting} waiting"
            + (selected > 1 ? $"  ·  {selected} selected" : "");
        double speed = _app.Store.TotalSpeed;
        SpeedText.Text = speed > 0 ? "Total speed: " + Format.Speed(speed) : "";
        int limit = _app.Settings.Current.TotalSpeedLimitKB;
        LimitText.Text = limit > 0 ? "Speed limiter: " + Format.Speed(limit * 1000.0) : "";
    }

    // MARK: Sidebar

    void BuildSidebar()
    {
        string? key = _current?.Key;
        var s = _app.Settings.Current;
        _sidebar.Clear();
        _sidebar.Add(new SidebarEntry { Key = "all", Label = "All downloads", Filter = _ => true });
        _sidebar.Add(new SidebarEntry { Key = "active", Label = "Downloading", Filter = i => i.State is DownloadState.Running or DownloadState.Queued });
        _sidebar.Add(new SidebarEntry { Key = "done", Label = "Finished", Filter = i => i.State == DownloadState.Done });
        _sidebar.Add(new SidebarEntry { Key = "unfinished", Label = "Unfinished", Filter = i => i.State != DownloadState.Done });
        _sidebar.Add(new SidebarEntry { Key = SyncKey, Label = "Synchronization", Filter = i => i.KeepsInSync });
        _sidebar.Add(new SidebarEntry { Key = "h-cat", Label = "Categories", Filter = _ => false, IsHeader = true });
        foreach (var c in s.Categories)
        {
            string name = c.Name;
            _sidebar.Add(new SidebarEntry { Key = "cat:" + name, Label = "   " + name, Filter = i => string.Equals(i.Category, name, StringComparison.OrdinalIgnoreCase) });
        }
        _sidebar.Add(new SidebarEntry { Key = "h-q", Label = "Queues", Filter = _ => false, IsHeader = true });
        foreach (var q in s.Queues)
        {
            string id = q.Id;
            _sidebar.Add(new SidebarEntry { Key = "q:" + id, Label = "   " + q.Name, QueueId = id, Filter = i => i.QueueId == id });
        }
        Sidebar.SelectedItem = _sidebar.FirstOrDefault(e => e.Key == key) ?? _sidebar[0];
        Refresh();
    }

    void Sidebar_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Sidebar.SelectedItem is SidebarEntry { IsHeader: true })
        {
            Sidebar.SelectedItem = e.RemovedItems.Count > 0 ? e.RemovedItems[0] : _sidebar[0];
            return;
        }
        _current = Sidebar.SelectedItem as SidebarEntry;
        UpdateQueueButtons();
        Refresh();
    }

    /// <summary>
    /// On a queue: Start/Stop act on that queue. On Synchronization: check all now / pause checks. Anywhere else the
    /// buttons open a list of queues to choose from (so the main queue is never started by accident).
    /// </summary>
    void UpdateQueueButtons()
    {
        if (_current?.Key == SyncKey)
        {
            StartQueueButton.Content = "↻ Check all now";
            StopQueueButton.Content = _app.Settings.Current.Sync.Enabled ? "Pause checking" : "Resume checking";
            StartQueueButton.ToolTip = "Ask the server about every file kept up to date, now";
            StopQueueButton.ToolTip = "Switch the scheduled checks off or on (Settings › Synchronization)";
        }
        else if (_current?.QueueId is { } id)
        {
            string name = Shell.MenuText(_app.Settings.Current.Queue(id)?.Name ?? "queue");
            StartQueueButton.Content = $"Start {name}";
            StopQueueButton.Content = $"Stop {name}";
            StartQueueButton.ToolTip = "Start this queue's waiting, paused and failed downloads";
            StopQueueButton.ToolTip = "Stop this queue; its downloads wait until it starts again";
        }
        else
        {
            StartQueueButton.Content = "Start queue ▾";
            StopQueueButton.Content = "Stop queue ▾";
            StartQueueButton.ToolTip = "Choose a queue to start";
            StopQueueButton.ToolTip = "Choose a queue to stop";
        }
    }

    // MARK: Selection helpers

    List<Guid> SelectedIds() => List.SelectedItems.OfType<DownloadRow>().Select(r => r.Id).ToList();
    /// <summary>In queue order (not the order they were clicked), so moving several together keeps them together.</summary>
    List<Guid> SelectedInListOrder()
    {
        var selected = SelectedIds().ToHashSet();
        return _app.Store.Items.Where(i => selected.Contains(i.Id)).Select(i => i.Id).ToList();
    }
    List<DownloadItem> SelectedItems() => List.SelectedItems.OfType<DownloadRow>().Select(r => r.Item).ToList();

    /// <summary>What "Export list…" saves: the selection, else the open queue's downloads, else all of them.</summary>
    public IReadOnlyList<DownloadItem> ExportCandidates()
    {
        var selected = SelectedItems();
        if (selected.Count > 0) return selected;
        var all = _app.Store.Items;
        return _current?.QueueId is { } queue ? all.Where(i => i.QueueId == queue).ToList() : all;
    }
    DownloadRow? SelectedRow => List.SelectedItem as DownloadRow;

    // MARK: Menu and toolbar

    void Add_Click(object sender, RoutedEventArgs e) => _app.ShowAdd();
    void Batch_Click(object sender, RoutedEventArgs e) => Extensions.OpenBatch(this);
    void ImportList_Click(object sender, RoutedEventArgs e) => Extensions.ImportList(this);
    void ExportList_Click(object sender, RoutedEventArgs e) => Extensions.ExportList(this);
    void Grabber_Click(object sender, RoutedEventArgs e) => Extensions.OpenGrabber(this);

    /// <summary>Tasks › Grabber projects: the saved projects (open one to run or edit it).</summary>
    void GrabberProjects_Opened(object sender, RoutedEventArgs e)
    {
        GrabberProjectsMenu.Items.Clear();
        IReadOnlyList<Haul.Core.Grabber.GrabberProject> projects;
        try { projects = Haul.Core.Grabber.GrabberProjects.Default.List(); }
        catch (Exception) { projects = []; }
        foreach (var p in projects)
        {
            var item = new MenuItem { Header = p.Name.Replace("_", "__"), ToolTip = p.StartUrl };
            string id = p.Id;
            item.Click += (_, _) => Extensions.OpenGrabberProject(this, id);
            GrabberProjectsMenu.Items.Add(item);
        }
        if (projects.Count == 0) GrabberProjectsMenu.Items.Add(new MenuItem { Header = "(none yet — save one in the Site grabber)", IsEnabled = false });
        GrabberProjectsMenu.Items.Add(new Separator());
        var add = new MenuItem { Header = "New project…" };
        add.Click += (_, _) => Extensions.OpenGrabber(this);
        GrabberProjectsMenu.Items.Add(add);
    }
    void DropBox_Click(object sender, RoutedEventArgs e) => _app.ToggleDropTarget();
    void Extension_Click(object sender, RoutedEventArgs e) => _app.ShowExtensionSetup();
    void Exit_Click(object sender, RoutedEventArgs e) => _app.ExitHaul();
    void Resume_Click(object sender, RoutedEventArgs e) { foreach (var id in SelectedIds()) _app.Store.Resume(id); }
    void Pause_Click(object sender, RoutedEventArgs e) { foreach (var id in SelectedIds()) _app.Store.Pause(id); }
    void StopAll_Click(object sender, RoutedEventArgs e) => _app.Store.PauseAll();
    void ResumeAll_Click(object sender, RoutedEventArgs e) => _app.Store.ResumeAll();
    void StartNow_Click(object sender, RoutedEventArgs e)
    {
        foreach (var id in SelectedIds()) _app.Store.StartNow(id);
        if (_app.Store.QuotaResumesAt is { } at)
            MessageBox.Show(this, $"The download quota is used up, so downloads wait until {at.ToLocalTime():HH:mm} and then start by themselves.\n\n" +
                "To download now, raise or turn off the quota in Settings › Connections.", "Haul", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    void Scheduler_Click(object sender, RoutedEventArgs e) => _app.ShowSettings("queues");
    void Settings_Click(object sender, RoutedEventArgs e) => _app.ShowSettings();
    void SelectAll_Click(object sender, RoutedEventArgs e) { List.SelectAll(); List.Focus(); }
    void ClearCompleted_Click(object sender, RoutedEventArgs e) => _app.Store.ClearCompleted();

    void StartQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_current?.Key == SyncKey) { _ = _app.CheckAllSyncNow(); return; }
        if (_current?.QueueId is { } id) _app.Store.StartQueue(id);
        else ChooseQueue(StartQueueButton, start: true);
    }

    void StopQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_current?.Key == SyncKey)
        {
            _app.Settings.Update(s => s.Sync.Enabled = !s.Sync.Enabled);
            UpdateQueueButtons();
            return;
        }
        if (_current?.QueueId is { } id) _app.Store.StopQueue(id);
        else ChooseQueue(StopQueueButton, start: false);
    }

    void ChooseQueue(Button anchor, bool start)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var q in _app.Settings.Current.Queues)
        {
            string id = q.Id;
            int count = _rows.Count(r => r.Item.QueueId == id && (start
                ? r.Item.State is DownloadState.Scheduled or DownloadState.Paused or DownloadState.Failed
                : r.Item.State is DownloadState.Running or DownloadState.Queued));
            var mi = new MenuItem { Header = $"{(start ? "Start" : "Stop")} {Shell.MenuText(q.Name)}" + (count > 0 ? $"  ({count})" : ""), IsEnabled = count > 0 };
            mi.Click += (_, _) => { if (start) _app.Store.StartQueue(id); else _app.Store.StopQueue(id); };
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    void QueuesMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != MenuQueues) return;
        MenuQueues.Items.Clear();
        foreach (var q in _app.Settings.Current.Queues)
        {
            string id = q.Id;
            var sub = new MenuItem { Header = Shell.MenuText(q.Name) };
            var startItem = new MenuItem { Header = "Start" };
            startItem.Click += (_, _) => _app.Store.StartQueue(id);
            var stopItem = new MenuItem { Header = "Stop" };
            stopItem.Click += (_, _) => _app.Store.StopQueue(id);
            var show = new MenuItem { Header = "Show its downloads" };
            show.Click += (_, _) => Sidebar.SelectedItem = _sidebar.FirstOrDefault(x => x.QueueId == id);
            sub.Items.Add(startItem);
            sub.Items.Add(stopItem);
            sub.Items.Add(show);
            MenuQueues.Items.Add(sub);
        }
        MenuQueues.Items.Add(new Separator());
        var checkAll = new MenuItem { Header = "Check files kept up to date now" };
        checkAll.Click += (_, _) => _ = _app.CheckAllSyncNow();
        MenuQueues.Items.Add(checkAll);
        var schedule = new MenuItem { Header = "Queues and scheduler…" };
        System.Windows.Automation.AutomationProperties.SetAutomationId(schedule, "MenuQueuesScheduler");
        schedule.Click += (_, _) => _app.ShowSettings("queues");
        MenuQueues.Items.Add(schedule);
        var syncSettings = new MenuItem { Header = "Synchronization settings…" };
        syncSettings.Click += (_, _) => _app.ShowSettings("sync");
        MenuQueues.Items.Add(syncSettings);
    }

    void DownloadsMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is MenuItem m && m == MenuSpeedLimiter) return;
        MenuSpeedLimiter.Items.Clear();
        foreach (var (label, kb, isChecked) in _app.SpeedLimiterChoices())
        {
            int value = kb;
            var mi = new MenuItem { Header = label, IsCheckable = true, IsChecked = isChecked };
            mi.Click += (_, _) => _app.SetSpeedLimiter(value);
            MenuSpeedLimiter.Items.Add(mi);
        }
    }

    void Delete_Click(object sender, RoutedEventArgs e) => RemoveSelected(deleteFile: false);
    void DeleteWithFile_Click(object sender, RoutedEventArgs e) => RemoveSelected(deleteFile: true);

    void RemoveSelected(bool deleteFile)
    {
        var ids = SelectedIds();
        if (ids.Count == 0) return;
        string what = ids.Count == 1 ? $"\"{SelectedRow?.Name}\"" : $"{ids.Count} downloads";
        string question = deleteFile
            ? $"Remove {what} from the list and move the file to the Recycle Bin?"
            : $"Remove {what} from the list? Finished files stay on your PC; unfinished parts are deleted.";
        if (MessageBox.Show(this, question, "Haul", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        foreach (var id in ids) _app.Store.Remove(id, deleteFile);
    }

    // MARK: Context menu

    void List_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var row = SelectedRow;
        if (row is null) { e.Handled = true; return; }
        var item = row.Item;
        var state = item.State;
        var files = SelectedItems().Where(i => i.Kind == DownloadKind.File).ToList();
        MenuOpen.IsEnabled = state == DownloadState.Done || item.SavedPath is not null;
        MenuOpenWith.IsEnabled = MenuOpen.IsEnabled;
        MenuZipPreview.Visibility = item.Kind == DownloadKind.File && (item.FileName ?? "").EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;
        // Resume/Pause/Start now act on every selected download: enable them when any of those can take it.
        var selectedItems = SelectedItems();
        MenuResume.IsEnabled = selectedItems.Any(i => i.State is DownloadState.Paused or DownloadState.Failed or DownloadState.Scheduled);
        MenuPause.IsEnabled = selectedItems.Any(i => i.State is DownloadState.Running or DownloadState.Queued || i.WaitingToRetry);
        MenuStartNow.IsEnabled = selectedItems.Any(i => i.State != DownloadState.Done && i.State != DownloadState.Running);
        MenuRefresh.IsEnabled = state != DownloadState.Done && item.Kind == DownloadKind.File;
        MenuSync.IsEnabled = files.Count > 0;
        MenuSync.IsChecked = files.Count > 0 && files.All(i => i.KeepsInSync);
        MenuSync.ToolTip = files.Count > 0 ? "Haul checks the server from time to time and downloads the file again when it changed." : "Only files (not videos) can be kept up to date.";
        MenuSyncNow.IsEnabled = SelectedItems().Any(SyncManager.IsEligible);
        bool grouped = item.GroupId is not null;
        MenuPauseGroup.Visibility = MenuResumeGroup.Visibility = grouped ? Visibility.Visible : Visibility.Collapsed;
        MenuQueue.Items.Clear();
        foreach (var q in _app.Settings.Current.Queues)
        {
            var mi = new MenuItem { Header = Shell.MenuText(q.Name), IsCheckable = true, IsChecked = item.QueueId == q.Id };
            string id = q.Id;
            mi.Click += (_, _) => { foreach (var sel in SelectedIds()) _app.Store.MoveToQueue(sel, id); };
            MenuQueue.Items.Add(mi);
        }
        MenuQueue.Items.Add(new Separator());
        var newQueue = new MenuItem { Header = "New queue…" };
        newQueue.Click += (_, _) => _app.ShowSettings("queues");
        MenuQueue.Items.Add(newQueue);
        foreach (MenuItem mi in MenuPriority.Items) mi.IsChecked = (string)mi.Tag == item.Priority.ToString();
    }

    void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Only rows: double-clicks on the header or a group header don't open anything.
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(List, d) is ListViewItem) OpenOrResume();
    }

    void OpenOrResume()
    {
        if (SelectedRow is not { } row) return;
        if (row.Item.State == DownloadState.Done) Open_Click(this, new RoutedEventArgs());
        else if (row.Item.State is DownloadState.Paused or DownloadState.Failed or DownloadState.Scheduled) _app.Store.Resume(row.Id);
        else Properties_Click(this, new RoutedEventArgs());
    }

    void Open_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow?.Item is not { } item) return;
        string path = item.TargetPath;
        if (File.Exists(path)) Shell.Open(path);
        else MessageBox.Show(this, "The file is no longer there. It may have been moved or deleted.", "Haul", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void ZipPreview_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow?.Item is { } item) Extensions.PreviewZip(this, item);
    }

    void OpenWith_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow?.Item is not { } item) return;
        Shell.OpenWith(item.TargetPath, this);
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow?.Item is not { } item) return;
        Shell.ShowInFolder(item.TargetPath, item.Folder);
    }

    void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow?.Item is not { } item) return;
        var prompt = new PromptWindow("Refresh download address",
            "The link for this download stopped working (links from some sites expire). Start the same download again in your browser, copy its new link and paste it here. Haul will continue where it stopped.",
            item.Url) { Owner = this };
        if (prompt.ShowDialog() != true || string.IsNullOrWhiteSpace(prompt.Answer)) return;
        try { _app.Store.RefreshAddress(item.Id, prompt.Answer); }
        catch (ArgumentException) { MessageBox.Show(this, "That isn't a link Haul can download. " + LinkDetection.UnsupportedMessage, "Haul", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    void Redownload_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0) return;
        string what = items.Count == 1 ? $"\"{items[0].DisplayName}\"" : $"{items.Count} downloads";
        string note = items.Any(i => i.State == DownloadState.Done)
            ? "Finished files stay until the new copy is complete, then they are replaced."
            : "What was downloaded so far is dropped.";
        if (MessageBox.Show(this, $"Download {what} again from the start?\n\n{note}", "Haul", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        foreach (var i in items) _app.Store.Redownload(i.Id);
    }

    void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        var links = SelectedItems().Select(i => i.Url).ToList();
        if (links.Count == 0) return;
        try { _app.IgnoreNextClipboardChange(); Clipboard.SetText(string.Join(Environment.NewLine, links)); } catch (Exception) { }
    }

    void KeepInSync_Click(object sender, RoutedEventArgs e)
    {
        bool on = MenuSync.IsChecked;
        foreach (var i in SelectedItems().Where(i => i.Kind == DownloadKind.File)) _app.Store.SetSync(i.Id, on, i.Sync?.IntervalMinutes, i.Sync?.KeepBackup);
        if (on && !_app.Settings.Current.Sync.Enabled)
            MessageBox.Show(this, "Checks are switched off in Settings › Synchronization, so nothing will be checked until you switch them on.",
                "Haul", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void CheckNow_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in SelectedItems().Where(SyncManager.IsEligible)) _ = _app.Sync.CheckNowAsync(i.Id);
    }

    void Properties_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow?.Item is not { } item) return;
        new PropertiesWindow(_app.Store.Get(item.Id) ?? item) { Owner = this }.ShowDialog();
    }

    void PauseGroup_Click(object sender, RoutedEventArgs e) { if (SelectedRow?.Item.GroupId is { } g) _app.Store.PauseGroup(g); }
    void ResumeGroup_Click(object sender, RoutedEventArgs e) { if (SelectedRow?.Item.GroupId is { } g) _app.Store.ResumeGroup(g); }

    static string? GroupOf(object sender) =>
        (sender as FrameworkElement)?.DataContext is CollectionViewGroup g ? g.Items.OfType<DownloadRow>().FirstOrDefault()?.Item.GroupId : null;

    void PauseGroupHeader_Click(object sender, RoutedEventArgs e) { if (GroupOf(sender) is { } g) _app.Store.PauseGroup(g); e.Handled = true; }
    void ResumeGroupHeader_Click(object sender, RoutedEventArgs e) { if (GroupOf(sender) is { } g) _app.Store.ResumeGroup(g); e.Handled = true; }

    void MoveUp_Click(object sender, RoutedEventArgs e) { foreach (var id in SelectedInListOrder()) _app.Store.MoveUp(id); }
    void MoveDown_Click(object sender, RoutedEventArgs e) { foreach (var id in Enumerable.Reverse(SelectedInListOrder())) _app.Store.MoveDown(id); }

    void Priority_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse<DownloadPriority>(tag, out var p))
            foreach (var id in SelectedIds()) _app.Store.SetPriority(id, p);
    }
}
