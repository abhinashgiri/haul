using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Haul.Core;
using Haul.Core.App;
using Microsoft.Win32;

namespace Haul.App;

/// <summary>An entry in a drop-down: what is shown and what it means.</summary>
public sealed record Choice(string Label, object? Value)
{
    public override string ToString() => Label;
}

/// <summary>A video of a playlist, with its tick box.</summary>
public sealed class PlaylistPick(MediaDownload.PlaylistEntry entry, int number) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public MediaDownload.PlaylistEntry Entry { get; } = entry;
    public string Label { get; } = $"{number}. {entry.Title}";
    public override string ToString() => Label;   // for screen readers
    bool _selected = true;
    public bool Selected { get => _selected; set { _selected = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); } }
}

/// <summary>
/// The Add dialog (port of AddDownloadSheet.swift): checks the link, then shows the file name and size, a video's
/// qualities (including MP3/M4A), or a playlist's videos; where to save, category, queue, connections and speed limit.
/// </summary>
public partial class AddDownloadWindow : Window
{
    enum Mode { None, File, Video, Playlist }

    readonly App _app = App.Current;
    readonly PendingAdd? _pending;
    CancellationTokenSource? _check;
    Mode _mode;
    RemoteInfo? _file;
    MediaInfo? _media;
    List<QualityOption> _options = [];
    readonly List<PlaylistPick> _playlist = [];
    bool _folderTouched, _settingFolder;
    string? _playlistTitle;

    public AddDownloadWindow(PendingAdd? pending)
    {
        InitializeComponent();
        Theme.Attach(this);
        _pending = pending;
        var s = _app.Settings.Current;

        CategoryBox.Items.Add(new Choice("Automatic (by file type)", null));
        foreach (var c in s.Categories) CategoryBox.Items.Add(new Choice(c.Name, c.Name));
        CategoryBox.SelectedIndex = 0;

        QueueBox.ItemsSource = s.Queues;
        QueueBox.SelectedIndex = 0;

        string conn(int n) => s.AdaptiveConnections ? $"up to {n}" : $"{n}";
        ConnectionsBox.Items.Add(new Choice($"Default ({conn(s.Connections)})", null));
        foreach (int n in new[] { 1, 2, 4, 8, 16, 32 }) ConnectionsBox.Items.Add(new Choice(conn(n), n));
        ConnectionsBox.SelectedIndex = 0;

        SpeedBox.Items.Add(new Choice($"Default ({(s.SpeedLimitKB > 0 ? Format.Speed(s.SpeedLimitKB * 1000.0) : "no limit")})", null));
        SpeedBox.Items.Add(new Choice("No limit", 0));
        foreach (int kb in AppSettings.SpeedLimitChoicesKB) SpeedBox.Items.Add(new Choice(Format.Speed(kb * 1000.0), kb));
        SpeedBox.SelectedIndex = 0;

        foreach (var (label, value) in PlaylistQualities) PlaylistQualityBox.Items.Add(new Choice(label, value));
        PlaylistQualityBox.SelectedItem = PlaylistQualityBox.Items.OfType<Choice>().FirstOrDefault(c => (string?)c.Value == s.DefaultQuality)
            ?? PlaylistQualityBox.Items[0];
        PlaylistList.ItemsSource = _playlist;

        SyncIntervalBox.Items.Add(new Choice(s.Sync.UseSchedule ? "At the times in Settings" : $"As in Settings", null));
        foreach (var (label, minutes) in SyncSettings.IntervalChoices) SyncIntervalBox.Items.Add(new Choice(label, minutes));
        SyncIntervalBox.SelectedIndex = 0;

        foreach (string recent in s.RecentFolders) FolderBox.Items.Add(recent);
        SetFolder(s.DownloadFolder);
        if (pending?.Folder is { Length: > 0 } given) { SetFolder(given); _folderTouched = true; }   // command line /p
        if (pending?.Reason is { Length: > 0 } reason) { ReasonText.Text = reason; ReasonText.Visibility = Visibility.Visible; }

        string? url = pending?.Url.AbsoluteUri;
        if (url is null)
        {
            try { if (Clipboard.ContainsText() && LinkDetection.AsWebLink(Clipboard.GetText()) is { } copied) url = copied.AbsoluteUri; }
            catch (Exception) { }
        }
        UrlBox.Text = url ?? "";
        StatusText.Text = "Paste a link to a file (http, https, ftp) or a video page and click Check. Haul splits files across several connections, and picks the best quality on video pages (YouTube and about 1,000 other sites).";
        Loaded += (_, _) =>
        {
            if (UrlBox.Text.Length > 0) Check();
            else UrlBox.Focus();
        };
        Closed += (_, _) => _check?.Cancel();
    }

    static readonly (string, string)[] PlaylistQualities =
    [
        ("Best available", "best"), ("Up to 4K", "2160"), ("Up to 1440p", "1440"), ("Up to 1080p", "1080"),
        ("Up to 720p", "720"), ("Up to 480p", "480"), ("Audio only (M4A)", "audio"), ("Audio only (MP3)", "mp3"),
    ];

    // MARK: Checking the link

    void UrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _mode == Mode.None) { Check(); e.Handled = true; }
    }

    void Check_Click(object sender, RoutedEventArgs e) => Check();

    string? _checkedUrl;

    void UrlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_mode == Mode.None || UrlBox.Text.Trim() == _checkedUrl) return;
        _check?.Cancel();
        LookupBar.Visibility = Visibility.Collapsed;
        ShowMode(Mode.None);
        StatusText.Text = "Click Check to look at the new link.";
    }

    async void Check()
    {
        _check?.Cancel();
        var cts = _check = new CancellationTokenSource();
        ShowMode(Mode.None);
        _checkedUrl = UrlBox.Text.Trim();
        NameBox.Text = "";
        if (LinkDetection.AsWebLink(UrlBox.Text) is not { } url)
        {
            StatusText.Text = "That doesn't look like a link Haul can download. " + LinkDetection.UnsupportedMessage;
            return;
        }
        StatusText.Text = "Checking the link…";
        LookupBar.Visibility = Visibility.Visible;
        try
        {
            if (VideoSites.IsPlaylist(url))
            {
                StatusText.Text = "Reading the playlist…";
                var (title, entries) = await Task.Run(() => MediaDownload.FetchPlaylistAsync(url, cts.Token));   // starting a program can take a moment: not on this thread
                if (cts.IsCancellationRequested) return;
                _playlist.Clear();
                for (int i = 0; i < entries.Count; i++) _playlist.Add(new PlaylistPick(entries[i], i + 1));
                PlaylistList.Items.Refresh();
                PlaylistTitle.Text = $"{title} — {Shell.Count(entries.Count, "video")}";
                _playlistTitle = title;
                ShowMode(entries.Count > 0 ? Mode.Playlist : Mode.None);
                PlaylistQuality_Changed(this, null!);
                if (entries.Count == 0) StatusText.Text = "This playlist has no videos Haul can download.";
                return;
            }
            if (VideoSites.IsVideoPage(url)) { await LoadMedia(url, cts.Token); return; }

            var info = _pending?.Probed is { } probed && probed.OriginalUrl == url
                ? probed
                : await Prober.ProbeAsync(LinkCredentials.Strip(url, out var login), Headers(), null, login, cts.Token);
            if (cts.IsCancellationRequested) return;
            if (string.Equals(info.MimeType, "text/html", StringComparison.OrdinalIgnoreCase))
            {
                // A web page: look for a video on it, otherwise offer to save the page itself.
                StatusText.Text = "This is a web page. Looking for a video on it…";
                try { await LoadMedia(url, cts.Token); return; }
                catch (Exception e) when (!cts.IsCancellationRequested)
                {
                    // No video found is normal here; a helper that can't run is not, so say it.
                    if (HelperProblem.In(e) is { } problem) { ReasonText.Text = "Couldn't look for a video: " + problem.Message; ReasonText.Visibility = Visibility.Visible; }
                }
            }
            ShowFile(info);
        }
        catch (Exception) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            StatusText.Text = "Couldn't use this link: " + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_check, cts)) LookupBar.Visibility = Visibility.Collapsed;   // not if a newer check runs
        }
    }

    async Task LoadMedia(Uri url, CancellationToken token)
    {
        string what = _pending is { PageTitle: { Length: > 0 } title } && _pending.Url == url ? $"“{title}”" : "the video";
        StatusText.Text = $"Looking up {what}. This can take a few seconds; you can already choose the folder and queue below.";
        // Kept for a few minutes: the download that starts from here uses this result instead of looking the page up again.
        // Closing the window cancels it, and yt-dlp stops with everything it started.
        var info = await MediaLookups.Shared.GetAsync(url, cancellationToken: token);
        if (token.IsCancellationRequested) return;
        var options = QualityPicker.Options(info);
        if (options.Count == 0) throw HaulException.Tool("No downloadable video on this page.");
        _media = info;
        _options = options;
        QualityBox.Items.Clear();
        foreach (var o in options) QualityBox.Items.Add(new Choice($"{o.Label}   {o.Detail}", o));
        var preferred = QualityPicker.Match(_app.Settings.Current.DefaultQuality, options) ?? QualityPicker.DefaultOption(options);
        QualityBox.SelectedIndex = Math.Max(0, options.IndexOf(preferred!));
        QualityBox.SelectionChanged -= QualityChanged;
        QualityBox.SelectionChanged += QualityChanged;
        QualityChanged(null, null);
        VideoTitle.Text = info.DisplayTitle + (info.Duration is { } d ? $"  ({Format.Duration(d)})" : "");
        ShowMode(Mode.Video);
    }

    void QualityChanged(object? sender, SelectionChangedEventArgs? e)
    {
        if (QualityBox.SelectedItem is not Choice { Value: QualityOption o }) return;
        QualityHint.Text = o.Kind == QualityKind.Video && !o.PlaysInBuiltInPlayer
            ? "Best played in VLC: Windows' own player may need Microsoft's free AV1/VP9 video extensions for this quality."
            : o.EstimatedSize is { } size ? $"About {Format.Bytes(size)}." : "";
        if (!_folderTouched) SetFolder(_app.Settings.Current.SuggestedFolder(o.Kind == QualityKind.Video ? "Video" : "Music"));
    }

    void ShowFile(RemoteInfo info)
    {
        _file = info;
        if (NameBox.Text.Length == 0)
            NameBox.Text = FileNames.Sanitize(_pending?.SuggestedName is { Length: > 0 } n ? n : info.SuggestedFilename);
        string size = info.Size is { } s ? Format.Bytes(s) : "Size unknown";
        FileInfoText.Text = info.AcceptsRanges && info.Size is not null
            ? $"{size}  ·  can be split across several connections and resumed"
            : $"{size}  ·  this server sends the file in one piece (can't be split or resumed)";
        if (!_folderTouched) SetFolder(_app.Settings.Current.SuggestedFolder(_app.Settings.Current.CategoryFor(NameBox.Text, info.FinalUrl.Host).Name));
        ZipPreviewButton.Visibility = NameBox.Text.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        ShowMode(Mode.File);
    }

    void ShowMode(Mode mode)
    {
        _mode = mode;
        FilePanel.Visibility = mode == Mode.File ? Visibility.Visible : Visibility.Collapsed;
        VideoPanel.Visibility = mode == Mode.Video ? Visibility.Visible : Visibility.Collapsed;
        PlaylistHeader.Visibility = PlaylistList.Visibility = mode == Mode.Playlist ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Visibility = mode == Mode.None ? Visibility.Visible : Visibility.Collapsed;
        StartButton.IsEnabled = LaterButton.IsEnabled = mode != Mode.None;
        if (mode == Mode.None) { _file = null; _media = null; }
    }

    Dictionary<string, string> Headers()
    {
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_pending?.Referrer is { Length: > 0 } r) h["Referer"] = r;
        if (_pending?.Cookies is { Length: > 0 } c) h["Cookie"] = c;
        if (_pending?.UserAgent is { Length: > 0 } ua) h["User-Agent"] = ua;
        return h;
    }

    // MARK: Folder and category

    /// <summary>Where a playlist goes: shown before it is added, and following the quality (music or video).</summary>
    void PlaylistQuality_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_mode == Mode.Playlist && !_folderTouched) SetFolder(_app.Settings.Current.SuggestedFolder(PlaylistCategory));
    }

    string PlaylistCategory => (PlaylistQualityBox.SelectedItem as Choice)?.Value is "audio" or "mp3" ? "Music" : "Video";

    void SetFolder(string folder)
    {
        _settingFolder = true;
        FolderBox.Text = folder;
        _settingFolder = false;
    }

    void FolderBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_settingFolder) _folderTouched = true;
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose where to save", InitialDirectory = Directory.Exists(FolderBox.Text) ? FolderBox.Text : null };
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    string? ChosenCategory => (CategoryBox.SelectedItem as Choice)?.Value as string;

    void CategoryBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CategoryBox.SelectedItem is Choice { Value: string name })
        {
            SetFolder(_app.Settings.Current.SuggestedFolder(name));
            _folderTouched = true; // the chosen category's folder is used as is
        }
    }

    void ZipPreview_Click(object sender, RoutedEventArgs e)
    {
        if (LinkDetection.AsWebLink(UrlBox.Text) is { } url) Extensions.PreviewZip(this, url, Headers(), fileName: NameBox.Text.Trim());
    }

    void SelectAll_Click(object sender, RoutedEventArgs e) { foreach (var p in _playlist) p.Selected = true; }
    void SelectNone_Click(object sender, RoutedEventArgs e) { foreach (var p in _playlist) p.Selected = false; }

    // MARK: Adding

    void Start_Click(object sender, RoutedEventArgs e) => Add(start: true);
    void Later_Click(object sender, RoutedEventArgs e) => Add(start: false);
    void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    void Add(bool start)
    {
        if (LinkDetection.AsWebLink(UrlBox.Text) is not { } url) return;
        // Always the folder the dialog shows. (It suggests the folder last used for the category; that used to be shown
        // but ignored unless the user touched the box, so files landed in the download folder instead.)
        string folder = FolderBox.Text.Trim();
        if (!Shell.UsableFolder(folder))
        {
            MessageBox.Show(this, "Haul can't save to that folder. Please choose another one.", "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        int? connections = (ConnectionsBox.SelectedItem as Choice)?.Value as int?;
        int? speed = (SpeedBox.SelectedItem as Choice)?.Value as int?;
        string queue = (QueueBox.SelectedItem as QueueSettings)?.Id ?? QueueSettings.MainId;
        var p = _pending;
        var s = _app.Settings.Current;
        try
        {
            switch (_mode)
            {
                case Mode.File:
                    string name = NameBox.Text.Trim();
                    if (name.Length == 0) { NameBox.Focus(); return; }
                    // Already in the list, or a file with this name already there: overwrite, new name, or skip.
                    var dup = _app.Store.FindDuplicates(url.AbsoluteUri, folder, name);
                    bool overwrite = false;
                    if (dup.Any)
                    {
                        var ask = new FileExistsWindow(dup) { Owner = this };
                        ask.ShowDialog();
                        if (ask.Choice == DuplicateChoice.Skip) { Close(); return; }
                        overwrite = ask.Choice == DuplicateChoice.Overwrite;
                    }
                    _app.Store.Add(new AddRequest
                    {
                        Url = url.AbsoluteUri, FileName = name, Folder = folder, Category = ChosenCategory, Size = _file?.Size, QueueId = queue, Start = start,
                        ConnectionLimit = connections, SpeedLimitKB = speed, Referrer = p?.Referrer, Cookies = p?.Cookies, UserAgent = p?.UserAgent,
                        Resumable = _file is { } f ? f.AcceptsRanges && f.Size is not null : null, Description = DescriptionBox.Text, Overwrite = overwrite,
                        Sync = SyncBox.IsChecked == true ? new SyncInfo { IntervalMinutes = (SyncIntervalBox.SelectedItem as Choice)?.Value as int? } : null,
                    });
                    break;
                case Mode.Video when _media is { } info && QualityBox.SelectedItem is Choice { Value: QualityOption o }:
                    string pageUrl = Uri.TryCreate(info.WebpageUrl, UriKind.Absolute, out var page) ? page.AbsoluteUri : url.AbsoluteUri;
                    if (_app.Store.FindDuplicates(pageUrl, folder, null).SameLink is { } same)
                    {
                        var ask = new FileExistsWindow(new DuplicateCheck(same, false, "")) { Owner = this };
                        ask.ShowDialog();
                        if (ask.Choice == DuplicateChoice.Skip) { Close(); return; }
                    }
                    _app.Store.Add(new AddRequest
                    {
                        Url = pageUrl,
                        Kind = DownloadKind.Video, Title = info.DisplayTitle, Size = o.EstimatedSize, QualityId = o.Id, QualityLabel = o.Label,
                        VideoId = info.Id, Thumbnail = info.Thumbnail, Folder = folder, Category = ChosenCategory, QueueId = queue, Start = start,
                        ConnectionLimit = connections, SpeedLimitKB = speed, Referrer = p?.Referrer, Cookies = p?.Cookies, UserAgent = p?.UserAgent,
                    });
                    break;
                case Mode.Playlist:
                    var picks = _playlist.Where(x => x.Selected).ToList();
                    if (picks.Count == 0) return;
                    var quality = PlaylistQualityBox.SelectedItem as Choice;
                    string qualityId = (string?)quality?.Value ?? "1080";
                    // The store files "audio…" ids under Music; "mp3" is matched by the engine either way.
                    string id = qualityId switch { "audio" => "audio-m4a", "mp3" => "audio-mp3", _ => qualityId };
                    // One group per added playlist: shown together in the list, paused/resumed together.
                    string group = "pl-" + Guid.NewGuid().ToString("N")[..12];
                    foreach (var pick in picks)
                        _app.Store.Add(new AddRequest
                        {
                            Url = pick.Entry.Url, Kind = DownloadKind.Video, Title = pick.Entry.Title, QualityId = id, QualityLabel = quality?.Label,
                            VideoId = pick.Entry.Id, Folder = folder, Category = ChosenCategory, QueueId = queue, Start = start, ConnectionLimit = connections, SpeedLimitKB = speed,
                            GroupId = group, GroupTitle = string.IsNullOrWhiteSpace(_playlistTitle) ? "Playlist" : _playlistTitle,
                        });
                    break;
                default:
                    return;
            }
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, ex.Message, "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // Remember a folder the user chose: offered first next time (recent folders, and per category).
        if (_folderTouched)
        {
            string category = ChosenCategory ?? (_mode switch
            {
                Mode.File => s.CategoryFor(NameBox.Text.Trim(), url.Host).Name,
                Mode.Playlist => PlaylistCategory,
                _ => (QualityBox.SelectedItem as Choice)?.Value is QualityOption { Kind: not QualityKind.Video } ? "Music" : "Video",
            });
            _app.Settings.Update(x => x.RememberFolder(category, folder));
        }
        Close();
    }
}
