using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Haul.Core.App;
using Microsoft.Win32;

namespace Haul.App;

/// <summary>A link in the batch preview, with its tick box.</summary>
public sealed class BatchPick(LinkEntry entry, string? text = null) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public LinkEntry Entry { get; } = entry;
    public override string ToString() => Label;   // for screen readers
    public string Label { get; } =
        (entry.FileName is { Length: > 0 } name ? $"{entry.Url}   →  {name}" : entry.Url) + (text is { Length: > 0 } t ? $"   ({t})" : "");
    public string Extension { get; } = Haul.Core.Grabber.FileTypes.ExtensionOf(
        entry.FileName is { Length: > 0 } fn ? fn : Uri.TryCreate(entry.Url, UriKind.Absolute, out var u) ? Uri.UnescapeDataString(u.AbsolutePath.Split('/')[^1]) : "");
    public string Detail { get; } = string.Join("\n", new[]
    {
        text is { Length: > 0 } tx ? tx : null,
        entry.Url,
        entry.FileName is { Length: > 0 } n ? "Save as: " + n : null,
        entry.Folder is { Length: > 0 } f ? "Folder: " + f : null,
        entry.Queue is { Length: > 0 } q ? "Queue: " + q : null,
        entry.Referrer is { Length: > 0 } r ? "Referrer: " + r : null,
    }.Where(s => s is not null));
    bool _selected = true;
    public bool Selected { get => _selected; set { _selected = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); } }
}

/// <summary>
/// IDM's "Add batch download" plus link lists: a pattern like file[001-100].zip (or IDM's * with from/to), or a list
/// of links (pasted text/HTML, a text file, a Haul .json list, an IDM .ef2 file). Shows every link before adding;
/// adds them to a queue, waiting or started.
/// </summary>
public partial class BatchWindow : Window
{
    readonly App _app = App.Current;
    readonly List<BatchPick> _picks = [];
    readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly bool _ready;
    /// <summary>Links read from a file (kept apart from the text box, which then only shows a summary).</summary>
    LinkImport? _fileImport;
    /// <summary>Where the list came from, for messages: a file name or a page title.</summary>
    string? _fileName;
    /// <summary>Link texts from a web page (PickLinks), by address.</summary>
    readonly Dictionary<string, string> _linkTexts = new(StringComparer.Ordinal);
    System.ComponentModel.ICollectionView? _view;

    /// <param name="importFile">Open on the list tab with this file already read.</param>
    /// <param name="listTab">Open on the list tab.</param>
    public BatchWindow(string? importFile = null, bool listTab = false)
    {
        InitializeComponent();
        Theme.Attach(this);
        var s = _app.Settings.Current;

        CategoryBox.Items.Add(new Choice("Automatic (by file type)", null));
        foreach (var c in s.Categories) CategoryBox.Items.Add(new Choice(c.Name, c.Name));
        CategoryBox.SelectedIndex = 0;
        QueueBox.ItemsSource = s.Queues;
        QueueBox.SelectedIndex = 0;
        PadBox.Items.Add(new Choice("None", 0));
        for (int n = 2; n <= 8; n++) PadBox.Items.Add(new Choice($"{n} digits", n));
        PadBox.SelectedIndex = 0;
        _view = System.Windows.Data.CollectionViewSource.GetDefaultView(_picks);
        _view.Filter = o => o is BatchPick p && Shown(p);
        PreviewList.ItemsSource = _view;
        foreach (var (label, list) in TypeFilters) TypeFilterBox.Items.Add(new Choice(label, list));
        TypeFilterBox.SelectedIndex = 0;

        WindowFitter.FillHeight(PageScroll, Page, PreviewList, 120);
        _debounce.Tick += (_, _) => { _debounce.Stop(); Refresh(); };
        _ready = true;

        if (importFile is not null || listTab) Tabs.SelectedIndex = 1;
        if (importFile is null && !listTab) PatternBox.Text = ClipboardLink() is { } link ? link : "";
        Loaded += (_, _) =>
        {
            if (Tabs.SelectedIndex == 0) { PatternBox.Focus(); PatternBox.CaretIndex = PatternBox.Text.Length; }
            else ListBoxText.Focus();
            if (importFile is not null) LoadFile(importFile);   // now, so a "couldn't read it" box belongs to this window
            Refresh();
        };
        Closed += (_, _) => _debounce.Stop();
    }

    static string? ClipboardLink()
    {
        try { return Clipboard.ContainsText() && LinkDetection.AsWebLink(Clipboard.GetText()) is { } u ? u.AbsoluteUri : null; }
        catch (Exception) { return null; }
    }

    // MARK: Building the preview

    void Input_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (ReferenceEquals(sender, ListBoxText) && _fileImport is not null && ListBoxText.Text != FileSummary())
        {
            _fileImport = null;   // the user typed over the file's summary: use the text instead
            _fileName = null;
        }
        _debounce.Stop();
        _debounce.Start();
    }

    void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        bool wildcard = WildcardMode.IsChecked == true;
        WildcardPanel.Visibility = wildcard ? Visibility.Visible : Visibility.Collapsed;
        PatternHint.Text = wildcard
            ? "Put a * where the number or letter goes, e.g. https://example.com/photos/img*.jpg — every * gets the same value."
            : "Examples: file[001-100].zip  ·  photo[a-z].jpg  ·  every 5th: img[0-100:5].png  ·  every combination: s[1-3]e[01-10].mp4  ·  choices: logo.{png,svg}";
        Refresh();
    }

    void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || !ReferenceEquals(e.OriginalSource, Tabs)) return;   // ignore drop-downs inside the tabs
        Refresh();
    }

    static string Links(long n) => n == 1 ? "1 link" : $"{Count(n)} links";

    string _message = "";
    bool _bad;

    /// <summary>Reads the pattern or list again and shows its links, all ticked.</summary>
    void Refresh()
    {
        _picks.Clear();
        string message;
        bool bad = false;
        if (Tabs.SelectedIndex == 0)
        {
            BatchExpansion result;
            if (WildcardMode.IsChecked == true)
            {
                int pad = (PadBox.SelectedItem as Choice)?.Value as int? ?? 0;
                if (!int.TryParse(StepBox.Text.Trim(), out int step)) step = 0;
                result = string.IsNullOrWhiteSpace(PatternBox.Text)
                    ? new BatchExpansion { Error = "Type a link with a * in it." }
                    : Batch.ExpandWildcard(PatternBox.Text, FromBox.Text, ToBox.Text, pad, step);
            }
            else result = Batch.Expand(PatternBox.Text);
            foreach (var u in result.Urls) _picks.Add(new BatchPick(new LinkEntry { Url = u }));
            if (result.Error is { } error) { message = error; bad = true; }
            else if (result.TooMany)
            {
                message = $"This makes {Count(result.Total)} links. Haul adds at most {Batch.DefaultLimit:N0} at a time — make the range smaller, or add it in parts. The first {Batch.DefaultLimit:N0} are shown.";
                bad = true;
            }
            else message = $"{Links(result.Total)}. Untick any you don't want.";
            if (bad && result.Error is not null) _picks.Clear();
        }
        else
        {
            LinkImport import = _fileImport ?? LinkLists.ParseText(ListBoxText.Text);
            foreach (var l in import.Links) _picks.Add(new BatchPick(l, _linkTexts.GetValueOrDefault(l.Url)));
            message = import.Links.Count == 0
                ? (ListBoxText.Text.Trim().Length == 0 ? "Paste links above or open a list file." : "No links found. Links must start with http://, https://, ftp:// or ftps://.")
                : $"{Links(import.Links.Count)}{(_fileName is not null ? " from " + _fileName : "")}.";
            if (import.Warnings.Count > 0)
                message += "\n" + string.Join("\n", import.Warnings.Take(4)) + (import.Warnings.Count > 4 ? $"\n…and {import.Warnings.Count - 4} more notes." : "");
        }
        (_message, _bad) = (message, bad);
        ShowFiltered();
    }

    /// <summary>Applies the filter to the links as they are: ticks the user removed stay removed.</summary>
    void ShowFiltered()
    {
        (string message, bool bad) = (_message, _bad);
        _view?.Refresh();
        int shown = _picks.Count(Shown);
        if (shown < _picks.Count) message += $" {shown:N0} shown by the filter; only those are added.";
        PreviewText.Text = message;
        if (bad) PreviewText.SetResourceReference(TextBlock.ForegroundProperty, "Bad");
        else PreviewText.ClearValue(TextBlock.ForegroundProperty);
        AddButton.IsEnabled = StartButton.IsEnabled = !bad && _picks.Count > 0;
    }

    static string Count(long n) => n == long.MaxValue ? "more than 9 quintillion" : n.ToString("N0");

    // MARK: List tab

    void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open a list of links",
            Filter = "Link lists (*.txt;*.json;*.ef2)|*.txt;*.json;*.ef2|Text files (*.txt)|*.txt|Haul lists (*.json)|*.json|IDM export files (*.ef2)|*.ef2|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) == true) LoadFile(dialog.FileName);
    }

    void LoadFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length > 50_000_000)
            {
                MessageBox.Show(this, "That file is too big to be a list of links (over 50 MB).", "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _fileImport = LinkLists.ReadFile(path);
            _fileName = System.IO.Path.GetFileName(path);
            ListBoxText.Text = FileSummary();
            Refresh();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Haul couldn't read \"{System.IO.Path.GetFileName(path)}\".\n\n{ex.Message}", "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    string FileSummary() => _fileImport is null || _fileName is null ? "" :
        $"# {_fileName}: {Shell.Count(_fileImport.Links.Count, "link")} (edit this text to type your own links instead)\r\n" +
        string.Join("\r\n", _fileImport.Links.Take(200).Select(l => l.Url)) + (_fileImport.Links.Count > 200 ? "\r\n# …" : "");

    void Paste_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? text = Clipboard.ContainsText(TextDataFormat.Html) ? HtmlFromClipboard(Clipboard.GetText(TextDataFormat.Html)) : null;
            text ??= Clipboard.ContainsText() ? Clipboard.GetText() : null;
            if (text is null) return;
            _fileImport = null;
            _fileName = null;
            ListBoxText.Text = text;
        }
        catch (Exception) { }
    }

    /// <summary>The HTML part of Windows' "HTML Format" clipboard data (after its header lines).</summary>
    static string HtmlFromClipboard(string data)
    {
        int start = data.IndexOf("<html", StringComparison.OrdinalIgnoreCase);
        if (start < 0) start = data.IndexOf("<!--StartFragment", StringComparison.OrdinalIgnoreCase);
        string html = start >= 0 ? data[start..] : data;
        // Relative links resolve against the page the HTML was copied from.
        int src = data.IndexOf("SourceURL:", StringComparison.OrdinalIgnoreCase);
        if (src >= 0)
        {
            int end = data.IndexOfAny(['\r', '\n'], src);
            string url = data[(src + 10)..(end < 0 ? data.Length : end)].Trim();
            if (LinkDetection.AsWebLink(url) is { } page && !html.Contains("<base", StringComparison.OrdinalIgnoreCase))
                html = $"<base href=\"{System.Net.WebUtility.HtmlEncode(page.AbsoluteUri)}\">" + html;
        }
        return html;
    }

    void Clear_Click(object sender, RoutedEventArgs e)
    {
        _fileImport = null;
        _fileName = null;
        ListBoxText.Text = "";
    }

    // MARK: Selecting, folder

    void SelectAll_Click(object sender, RoutedEventArgs e) { foreach (var p in _picks.Where(Shown)) p.Selected = true; }
    void SelectNone_Click(object sender, RoutedEventArgs e) { foreach (var p in _picks.Where(Shown)) p.Selected = false; }

    // MARK: Filter

    static readonly (string, string[]?)[] TypeFilters =
    [
        ("All types", null), ("Pictures", Haul.Core.Grabber.FileTypes.Images), ("Music and audio", Haul.Core.Grabber.FileTypes.Audio),
        ("Video", Haul.Core.Grabber.FileTypes.Video), ("Documents", Haul.Core.Grabber.FileTypes.Documents),
        ("Archives", Haul.Core.Grabber.FileTypes.Archives), ("Programs", Haul.Core.Grabber.FileTypes.Programs),
    ];

    /// <summary>Passes the type drop-down and the text box (any of its words, e.g. "zip, pdf" or "/files/").</summary>
    bool Shown(BatchPick p)
    {
        if ((TypeFilterBox.SelectedItem as Choice)?.Value is string[] types && !types.Contains(p.Extension, StringComparer.OrdinalIgnoreCase)) return false;
        var words = FilterTextBox.Text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 || words.Any(w =>
            p.Label.Contains(w, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Extension, w.TrimStart('*').TrimStart('.'), StringComparison.OrdinalIgnoreCase));
    }

    void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        ShowFiltered();
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose where to save", InitialDirectory = Directory.Exists(FolderBox.Text) ? FolderBox.Text : _app.Settings.Current.DownloadFolder };
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    // MARK: Adding

    void Add_Click(object sender, RoutedEventArgs e) => Add(start: false);
    void Start_Click(object sender, RoutedEventArgs e) => Add(start: true);
    // IsCancel only closes windows shown with ShowDialog; this one is shown with Show, so Cancel (and Esc) close it here.
    void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    void Add(bool start)
    {
        var chosen = _picks.Where(p => p.Selected && Shown(p)).Select(p => p.Entry).ToList();
        if (chosen.Count == 0)
        {
            MessageBox.Show(this, "Tick at least one link.", "Haul", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string? folder = FolderBox.Text.Trim() is { Length: > 0 } f ? f : null;
        if (folder is not null)
        {
            if (!Shell.UsableFolder(folder))
            {
                MessageBox.Show(this, "Haul can't save to that folder. Please choose another one.", "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        bool useSaved = Tabs.SelectedIndex == 1 && UseSavedBox.IsChecked == true;
        IReadOnlyCollection<string> confirmed = [];
        if (useSaved && folder is null && LinkLists.FoldersNeedingConfirmation(chosen, _app.Settings.Current) is { Count: > 0 } outside)
        {
            string list = string.Join("\n", outside.Take(10).Select(f => "  • " + f)) + (outside.Count > 10 ? $"\n  …and {outside.Count - 10} more" : "");
            var answer = MessageBox.Show(this,
                $"This list wants to save files in folders outside your download folders:\n\n{list}\n\n" +
                "Only say Yes if you trust where this list came from. No saves those files in your download folder instead.",
                "Haul", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer == MessageBoxResult.Cancel) return;
            if (answer == MessageBoxResult.Yes) confirmed = outside;
        }
        var options = new LinkAddOptions
        {
            ConfirmedFolders = confirmed,
            Folder = folder,
            QueueId = (QueueBox.SelectedItem as QueueSettings)?.Id ?? QueueSettings.MainId,
            Category = (CategoryBox.SelectedItem as Choice)?.Value as string,
            UseSavedFolders = useSaved && folder is null,   // a folder chosen here wins
            UseSavedQueues = useSaved,
            SkipExisting = SkipExistingBox.IsChecked == true,
            Start = start,
        };
        LinkAddResult result;
        Mouse.OverrideCursor = Cursors.Wait;
        try { result = LinkLists.AddToStore(_app.Store, chosen, options); }
        finally { Mouse.OverrideCursor = null; }

        if (result.SkippedExisting > 0 || result.Invalid > 0)
        {
            var lines = new List<string> { $"Added {result.Added:N0} download{(result.Added == 1 ? "" : "s")}." };
            if (result.SkippedExisting > 0) lines.Add($"{result.SkippedExisting:N0} were already in the list and were left out.");
            if (result.Invalid > 0) lines.Add($"{result.Invalid:N0} couldn't be used (not http, https, ftp or ftps links).");
            if (!start && result.Added > 0) lines.Add("They wait in the queue until you start it.");
            MessageBox.Show(this, string.Join("\n", lines), "Haul", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        Close();
    }
}
