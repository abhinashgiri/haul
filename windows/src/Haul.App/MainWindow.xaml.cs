using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Haul.Core;
using Haul.Core.App;

namespace Haul.App;

/// <summary>A sidebar entry: All, Active, Completed, Unfinished, a category or a queue.</summary>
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
}

public partial class MainWindow : Window
{
    public static readonly RoutedCommand AddCommand = new(), PasteCommand = new(), DeleteCommand = new();

    readonly App _app = App.Current;
    readonly ObservableCollection<DownloadRow> _rows = [];
    readonly Dictionary<Guid, DownloadRow> _byId = [];
    readonly ObservableCollection<SidebarEntry> _sidebar = [];
    readonly ICollectionView _view;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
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

        CommandBindings.Add(new CommandBinding(AddCommand, (_, _) => _app.ShowAdd()));
        CommandBindings.Add(new CommandBinding(PasteCommand, (_, e) =>
        {
            if (Keyboard.FocusedElement is TextBox) { e.Handled = false; return; }
            try { if (Clipboard.ContainsText()) _app.LinkDropped(Clipboard.GetText()); } catch (Exception) { }
        }));
        CommandBindings.Add(new CommandBinding(DeleteCommand, (_, _) => Delete_Click(this, new RoutedEventArgs())));

        foreach (var item in _app.Store.Items) AddRow(item);
        var store = _app.Store;
        store.ItemAdded += (_, item) => Dispatcher.BeginInvoke(() => { AddRow(item); Refresh(); });
        store.ItemChanged += (_, item) => Dispatcher.BeginInvoke(() =>
        {
            if (_byId.TryGetValue(item.Id, out var row)) { bool stateChanged = row.Item.State != item.State || row.Item.QueueId != item.QueueId; row.Update(item); if (stateChanged) Refresh(); }
        });
        store.ItemRemoved += (_, item) => Dispatcher.BeginInvoke(() =>
        {
            if (_byId.Remove(item.Id, out var row)) _rows.Remove(row);
            Refresh();
        });
        store.ListChanged += (_, _) => Dispatcher.BeginInvoke(Reload);
        _app.SettingsChanged += BuildSidebar;

        BuildSidebar();
        Refresh();
        _timer.Tick += (_, _) => UpdateStatus();
        _timer.Start();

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
        _view.Refresh();
        foreach (var entry in _sidebar) entry.Count = entry.IsHeader ? 0 : _rows.Count(r => entry.Filter(r.Item));
        EmptyHint.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatus();
    }

    void UpdateStatus()
    {
        int running = _rows.Count(r => r.Item.State == DownloadState.Running);
        int waiting = _rows.Count(r => r.Item.State is DownloadState.Queued or DownloadState.Scheduled);
        StatusText.Text = $"{_rows.Count} downloads  ·  {running} downloading  ·  {waiting} waiting";
        double speed = _app.Store.TotalSpeed;
        SpeedText.Text = speed > 0 ? "Total speed: " + Format.Speed(speed) : "";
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
        string queueName = _app.Settings.Current.Queue(SelectedQueueId)?.Name ?? "Main queue";
        StartQueueButton.Content = $"Start {queueName}";
        StopQueueButton.Content = $"Stop {queueName}";
        Refresh();
    }

    string SelectedQueueId => _current?.QueueId ?? QueueSettings.MainId;

    // MARK: Selection helpers

    IEnumerable<Guid> SelectedIds() => List.SelectedItems.OfType<DownloadRow>().Select(r => r.Id).ToList();
    DownloadRow? SelectedRow => List.SelectedItem as DownloadRow;

    // MARK: Toolbar

    void Add_Click(object sender, RoutedEventArgs e) => _app.ShowAdd();
    void Resume_Click(object sender, RoutedEventArgs e) { foreach (var id in SelectedIds()) _app.Store.Resume(id); }
    void Pause_Click(object sender, RoutedEventArgs e) { foreach (var id in SelectedIds()) _app.Store.Pause(id); }
    void StopAll_Click(object sender, RoutedEventArgs e) => _app.Store.PauseAll();
    void StartNow_Click(object sender, RoutedEventArgs e) { foreach (var id in SelectedIds()) _app.Store.StartNow(id); }
    void StartQueue_Click(object sender, RoutedEventArgs e) => _app.Store.StartQueue(SelectedQueueId);
    void StopQueue_Click(object sender, RoutedEventArgs e) => _app.Store.StopQueue(SelectedQueueId);
    void Scheduler_Click(object sender, RoutedEventArgs e) => _app.ShowSettings("queues");
    void Settings_Click(object sender, RoutedEventArgs e) => _app.ShowSettings();

    void Delete_Click(object sender, RoutedEventArgs e) => RemoveSelected(deleteFile: false);
    void DeleteWithFile_Click(object sender, RoutedEventArgs e) => RemoveSelected(deleteFile: true);

    void RemoveSelected(bool deleteFile)
    {
        var ids = SelectedIds().ToList();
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
        var state = row.Item.State;
        MenuOpen.IsEnabled = state == DownloadState.Done;
        MenuResume.IsEnabled = state is DownloadState.Paused or DownloadState.Failed or DownloadState.Scheduled;
        MenuPause.IsEnabled = state is DownloadState.Running or DownloadState.Queued;
        MenuStartNow.IsEnabled = state != DownloadState.Done && state != DownloadState.Running;
        MenuRefresh.IsEnabled = state != DownloadState.Done && row.Item.Kind == DownloadKind.File;
        MenuQueue.Items.Clear();
        foreach (var q in _app.Settings.Current.Queues)
        {
            var mi = new MenuItem { Header = q.Name, IsCheckable = true, IsChecked = row.Item.QueueId == q.Id };
            string id = q.Id;
            mi.Click += (_, _) => { foreach (var sel in SelectedIds()) _app.Store.MoveToQueue(sel, id); };
            MenuQueue.Items.Add(mi);
        }
        foreach (MenuItem mi in MenuPriority.Items) mi.IsChecked = (string)mi.Tag == row.Item.Priority.ToString();
    }

    void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedRow is not { } row) return;
        if (row.Item.State == DownloadState.Done) Open_Click(sender, e);
        else if (row.Item.State is DownloadState.Paused or DownloadState.Failed) _app.Store.Resume(row.Id);
    }

    void Open_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow?.Item is not { } item) return;
        string path = item.SavedPath ?? Path.Combine(item.Folder, item.DisplayName);
        if (File.Exists(path)) Shell.Open(path);
        else MessageBox.Show(this, "The file is no longer there. It may have been moved or deleted.", "Haul", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow?.Item is not { } item) return;
        Shell.ShowInFolder(item.SavedPath ?? Path.Combine(item.Folder, item.DisplayName), item.Folder);
    }

    void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow?.Item is not { } item) return;
        var prompt = new PromptWindow("Refresh download address",
            "The link for this download stopped working (links from some sites expire). Start the same download again in your browser, copy its new link and paste it here. Haul will continue where it stopped.",
            item.Url) { Owner = this };
        if (prompt.ShowDialog() != true || string.IsNullOrWhiteSpace(prompt.Answer)) return;
        try { _app.Store.RefreshAddress(item.Id, prompt.Answer); }
        catch (ArgumentException) { MessageBox.Show(this, "That isn't a web link (it should start with http:// or https://).", "Haul", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow?.Item is { } item) try { _app.IgnoreNextClipboardChange(); Clipboard.SetText(item.Url); } catch (Exception) { }
    }

    void MoveUp_Click(object sender, RoutedEventArgs e) { foreach (var id in SelectedIds()) _app.Store.MoveUp(id); }
    void MoveDown_Click(object sender, RoutedEventArgs e) { foreach (var id in SelectedIds().Reverse()) _app.Store.MoveDown(id); }

    void Priority_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse<DownloadPriority>(tag, out var p))
            foreach (var id in SelectedIds()) _app.Store.SetPriority(id, p);
    }
}
