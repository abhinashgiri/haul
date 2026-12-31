using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Haul.Core;
using Haul.Core.App;
using Haul.Core.Grabber;
using Microsoft.Win32;

namespace Haul.App;

/// <summary>A file in the grabber's results, with its tick box.</summary>
public sealed class GrabberPick(GrabbedFile file) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public GrabbedFile File { get; } = file;
    public override string ToString() => Name;   // for screen readers
    public string Name => File.FileName;
    public string Url => File.Url.AbsoluteUri;
    public string Type => File.Extension.ToUpperInvariant();
    public string SizeText => File.Size is { } s ? Format.Bytes(s) : "";
    public string FoundOn => File.FoundOn.AbsoluteUri;
    bool _selected = true;
    public bool Selected { get => _selected; set { _selected = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); } }
}

/// <summary>
/// IDM's Grabber as a short wizard: 1) start page and how far to look, 2) which files, 3) searching (can be
/// stopped; what was found is kept), 4) tick the files and add them to a queue.
/// </summary>
public partial class GrabberWindow : Window
{
    readonly App _app = App.Current;
    readonly List<GrabberPick> _results = [];
    ICollectionView? _view;
    CancellationTokenSource? _run;
    GrabberOptions? _options;
    int _step = 1;

    GrabberResult? _lastResult;

    /// <param name="startUrl">Start page to fill in (default: a link on the clipboard).</param>
    /// <param name="projectId">Open this saved project.</param>
    public GrabberWindow(string? startUrl = null, string? projectId = null)
    {
        InitializeComponent();
        Theme.Attach(this);
        var s = _app.Settings.Current;

        DepthBox.Items.Add(new Choice("Only the start page", 0));
        DepthBox.Items.Add(new Choice("The start page and the pages it links to", 1));
        for (int d = 2; d <= 5; d++) DepthBox.Items.Add(new Choice($"{d} links away from the start page", d));
        DepthBox.SelectedIndex = 1;
        for (int n = 1; n <= 4; n++) ParallelBox.Items.Add(new Choice(n.ToString(), n));
        ParallelBox.SelectedIndex = 2;
        foreach (var (label, ms) in new[] { ("none", 0), ("0.25 s", 250), ("0.5 s", 500), ("1 s", 1000), ("2 s", 2000) })
            DelayBox.Items.Add(new Choice(label, ms));
        DelayBox.SelectedIndex = 1;

        CategoryBox.Items.Add(new Choice("Automatic (by file type)", null));
        foreach (var c in s.Categories) CategoryBox.Items.Add(new Choice(c.Name, c.Name));
        CategoryBox.SelectedIndex = 0;
        QueueBox.ItemsSource = s.Queues;
        QueueBox.SelectedIndex = 0;

        string? url = startUrl;
        if (url is null)
        {
            try { if (Clipboard.ContainsText() && LinkDetection.AsWebLink(Clipboard.GetText()) is { } copied) url = copied.AbsoluteUri; }
            catch (Exception) { }
        }
        UrlBox.Text = url ?? "";
        InitProjects(projectId);
        ShowStep(1);
        Loaded += (_, _) => { UrlBox.Focus(); UrlBox.SelectAll(); };
        Closing += (_, _) => _run?.Cancel();
    }

    void ShowStep(int step)
    {
        _step = step;
        Step1.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step2.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        Step3.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        Step4.Visibility = step == 4 ? Visibility.Visible : Visibility.Collapsed;
        BackButton.IsEnabled = step is 2 or 4;
        NextButton.Visibility = step == 3 ? Visibility.Collapsed : Visibility.Visible;
        LaterButton.Visibility = step == 4 ? Visibility.Visible : Visibility.Collapsed;
        // Undo what an earlier search left: Next off after finding nothing, Cancel off after Stop.
        NextButton.IsEnabled = CloseButton.IsEnabled = true;
        NextButton.Content = step switch { 1 => "Next ›", 2 => "Search", _ => "Add and start" };
        CloseButton.Content = step switch { 3 => "Stop", 4 => "Close", _ => "Cancel" };
        (StepTitle.Text, StepHint.Text) = step switch
        {
            1 => ("Where to look", "Haul reads the start page, follows its links as far as you choose, and lists the files it finds. Nothing is downloaded until you pick the files."),
            2 => ("Which files", "Choose the kinds of files you want. Haul is polite to the site: a few pages at a time, with a short pause between requests."),
            3 => ("Searching…", "You can stop at any time; the files found so far are kept."),
            _ => ("Pick the files", ""),
        };
    }

    void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_step == 2) ShowStep(1);
        else if (_step == 4) ShowStep(2);
    }

    void Next_Click(object sender, RoutedEventArgs e)
    {
        switch (_step)
        {
            case 1:
                if (LinkDetection.AsWebLink(UrlBox.Text) is null)
                {
                    MessageBox.Show(this, "Type the address of a web page, starting with http:// or https://.", "Haul", MessageBoxButton.OK, MessageBoxImage.Information);
                    UrlBox.Focus();
                    return;
                }
                ShowStep(2);
                break;
            case 2:
                if (BuildOptions() is { } options) Search(options);
                break;
            case 4:
                Add(start: true);
                break;
        }
    }

    void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_step == 3) { _run?.Cancel(); CloseButton.IsEnabled = false; }
        else Close();
    }

    // MARK: Options

    GrabberOptions? BuildOptions()
    {
        if (LinkDetection.AsWebLink(UrlBox.Text) is not { } start)
        {
            ShowStep(1);   // also from "Save" with an empty start page: say why nothing was saved
            return Invalid(UrlBox, "Type the address of a web page, starting with http:// or https://.");
        }
        var extensions = FileTypes.ParseList(CustomExtBox.Text);
        void Preset(CheckBox box, string[] list) { if (box.IsChecked == true) extensions.UnionWith(list); }
        Preset(ImagesBox, FileTypes.Images);
        Preset(AudioBox, FileTypes.Audio);
        Preset(VideoBox, FileTypes.Video);
        Preset(DocsBox, FileTypes.Documents);
        Preset(ArchivesBox, FileTypes.Archives);
        Preset(ProgramsBox, FileTypes.Programs);

        long? min = null, max = null;
        if (MinSizeBox.Text.Trim().Length > 0 && (min = Format.ParseSize(MinSizeBox.Text)) is null) return Invalid(MinSizeBox, "Write the smallest size like 100K, 2M or 1G (or leave it empty).");
        if (MaxSizeBox.Text.Trim().Length > 0 && (max = Format.ParseSize(MaxSizeBox.Text)) is null) return Invalid(MaxSizeBox, "Write the largest size like 500M or 2G (or leave it empty).");
        if (min is not null && max is not null && min > max) return Invalid(MaxSizeBox, "The largest size is smaller than the smallest size.");
        if (!int.TryParse(MaxPagesBox.Text.Trim(), out int maxPages) || maxPages < 1 || maxPages > 100_000) return Invalid(MaxPagesBox, "Pages at most: a number from 1 to 100,000.");
        if (!int.TryParse(MaxFilesBox.Text.Trim(), out int maxFiles) || maxFiles < 1 || maxFiles > 100_000) return Invalid(MaxFilesBox, "Files at most: a number from 1 to 100,000.");

        return new GrabberOptions
        {
            StartUrl = start,
            Depth = (DepthBox.SelectedItem as Choice)?.Value as int? ?? 1,
            Scope = SameFolderBox.IsChecked == true ? GrabberScope.SameFolder : GrabberScope.SameSite,
            ExternalPagesOneLevel = ExternalBox.IsChecked == true,
            FilesFromOtherSites = OtherSiteFilesBox.IsChecked == true,
            RespectRobots = RobotsBox.IsChecked == true,
            Extensions = extensions,
            MinSize = min,
            MaxSize = max,
            LookUpSizes = SizesBox.IsChecked == true,
            Include = UrlPatterns.ParseList(IncludeBox.Text),
            Exclude = UrlPatterns.ParseList(ExcludeBox.Text),
            MaxPages = maxPages,
            MaxFiles = maxFiles,
            Parallel = (ParallelBox.SelectedItem as Choice)?.Value as int? ?? 3,
            PerHostDelay = TimeSpan.FromMilliseconds((DelayBox.SelectedItem as Choice)?.Value as int? ?? 250),
            Cookies = CookiesBox.Text.Trim() is { Length: > 0 } c ? c : null,
        };
    }

    GrabberOptions? Invalid(TextBox box, string message)
    {
        MessageBox.Show(this, message, "Haul", MessageBoxButton.OK, MessageBoxImage.Information);
        box.Focus();
        box.SelectAll();
        return null;
    }

    // MARK: Searching

    async void Search(GrabberOptions options)
    {
        _options = options;
        _run?.Cancel();
        var cts = _run = new CancellationTokenSource();
        ShowStep(3);
        CloseButton.IsEnabled = true;
        ProgressText.Text = "Reading the start page…";
        CurrentText.Text = options.StartUrl.AbsoluteUri;
        var progress = new Progress<GrabberProgress>(p =>
        {
            if (_step != 3) return;
            ProgressText.Text = p.Phase switch
            {
                GrabberPhase.CheckingSizes => $"Checking file sizes… {p.FilesFound - p.PagesWaiting:N0} of {p.FilesFound:N0}",
                _ => $"{p.PagesRead:N0} page{(p.PagesRead == 1 ? "" : "s")} read  ·  {p.FilesFound:N0} file{(p.FilesFound == 1 ? "" : "s")} found",
            };
            if (p.Current is not null) CurrentText.Text = p.Current;
        });

        GrabberResult result;
        try
        {
            result = await Task.Run(() => new SiteGrabber(options).RunAsync(progress, cts.Token));
        }
        catch (Exception ex)
        {
            if (!IsLoaded) return;
            MessageBox.Show(this, "The search stopped: " + ex.Message, "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
            ShowStep(2);
            return;
        }
        if (!IsLoaded || !ReferenceEquals(cts, _run)) return;   // window closed, or a newer search started
        ShowResults(result);
    }

    void ShowResults(GrabberResult result)
    {
        _lastResult = result;
        _results.Clear();
        _results.AddRange(result.Files.Select(f => new GrabberPick(f)));
        ResultList.ItemsSource = null;
        _view = CollectionViewSource.GetDefaultView(_results);
        _view.Filter = Matches;
        ResultList.ItemsSource = _view;
        FilterBox.Text = "";
        ShowStep(4);

        var lines = new List<string>
        {
            (result.Cancelled ? "Stopped. " : "") +
            $"{result.Files.Count:N0} file{(result.Files.Count == 1 ? "" : "s")} found on {result.PagesRead:N0} page{(result.PagesRead == 1 ? "" : "s")}." +
            (result.FilteredBySize > 0 ? $" {result.FilteredBySize:N0} left out by size." : ""),
        };
        lines.AddRange(result.Notes.Take(5));
        if (result.Notes.Count > 5) lines.Add($"…and {result.Notes.Count - 5} more notes.");
        if (result.Files.Count == 0) lines.Add("Try going deeper, choosing more file types, or turning off a filter (Back).");
        StepHint.Text = string.Join("\n", lines);
        NextButton.IsEnabled = LaterButton.IsEnabled = result.Files.Count > 0;
    }

    bool Matches(object o)
    {
        string f = FilterBox.Text.Trim();
        return f.Length == 0 || o is GrabberPick p && (p.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || p.Url.Contains(f, StringComparison.OrdinalIgnoreCase));
    }

    void FilterBox_TextChanged(object sender, TextChangedEventArgs e) => _view?.Refresh();

    IEnumerable<GrabberPick> Visible() => _view?.Cast<GrabberPick>() ?? _results;
    void SelectAll_Click(object sender, RoutedEventArgs e) { foreach (var p in Visible()) p.Selected = true; }
    void SelectNone_Click(object sender, RoutedEventArgs e) { foreach (var p in Visible()) p.Selected = false; }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose where to save", InitialDirectory = Directory.Exists(FolderBox.Text) ? FolderBox.Text : _app.Settings.Current.DownloadFolder };
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    // MARK: Adding

    void AddLater_Click(object sender, RoutedEventArgs e) => Add(start: false);

    void Add(bool start)
    {
        var chosen = _results.Where(p => p.Selected).Select(p => p.File).ToList();
        if (chosen.Count == 0)
        {
            MessageBox.Show(this, "Tick at least one file.", "Haul", MessageBoxButton.OK, MessageBoxImage.Information);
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
        string? cookies = _options?.Cookies;
        string? startOrigin = _options is null ? null : SiteGrabber.Origin(_options.StartUrl);
        var entries = chosen.Select(file => new LinkEntry
        {
            Url = file.Url.AbsoluteUri,
            FileName = file.FileName,
            Size = file.Size,
            Referrer = file.FoundOn.AbsoluteUri,
            // Cookies only go back to the exact origin they are for (scheme, host and port).
            Cookies = cookies is not null && SiteGrabber.Origin(file.Url) == startOrigin ? cookies : null,
        }).ToList();
        var options = new LinkAddOptions
        {
            Folder = folder,
            QueueId = (QueueBox.SelectedItem as QueueSettings)?.Id ?? QueueSettings.MainId,
            Category = (CategoryBox.SelectedItem as Choice)?.Value as string,
            UseSavedFolders = false,
            UseSavedQueues = false,
            SkipExisting = true,
            Start = start,
        };
        LinkAddResult result;
        Mouse.OverrideCursor = Cursors.Wait;
        try { result = LinkLists.AddToStore(_app.Store, entries, options); }
        finally { Mouse.OverrideCursor = null; }
        RecordRunInProject(_lastResult, result.Added);
        if (result.SkippedExisting > 0)
            MessageBox.Show(this, $"Added {result.Added:N0} download{(result.Added == 1 ? "" : "s")}. {result.SkippedExisting:N0} were already in the list and were left out.",
                "Haul", MessageBoxButton.OK, MessageBoxImage.Information);
        Close();
    }
}
