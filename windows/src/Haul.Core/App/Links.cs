namespace Haul.Core.App;

/// <summary>Sites whose pages are videos (yt-dlp), not files. Same list as the Mac app.</summary>
public static class VideoSites
{
    public static readonly string[] Hosts =
    [
        "youtube.com", "youtu.be", "vimeo.com", "dailymotion.com", "twitch.tv", "x.com", "twitter.com",
        "instagram.com", "facebook.com", "fb.watch", "tiktok.com", "reddit.com", "soundcloud.com",
        "bilibili.com", "bandcamp.com", "ted.com", "streamable.com", "rumble.com",
    ];

    /// <summary>Only http(s) pages on the listed sites; ftp:// links are always files.</summary>
    public static bool IsVideoPage(Uri url) =>
        Http.IsHttp(url) && HostMatches(url.Host, Hosts);

    /// <summary>Playlists and whole channels (the Add dialog lists their videos).</summary>
    public static bool IsPlaylist(Uri url)
    {
        if (!IsVideoPage(url)) return false;
        string query = url.Query, path = url.AbsolutePath.ToLowerInvariant();
        if (path.StartsWith("/playlist", StringComparison.Ordinal)) return true;
        if (query.Contains("list=") && !query.Contains("v=")) return true;
        return path.StartsWith("/@", StringComparison.Ordinal) || path.StartsWith("/channel/", StringComparison.Ordinal) || path.StartsWith("/c/", StringComparison.Ordinal);
    }

    /// <summary>"example.com" matches example.com and any subdomain of it.</summary>
    public static bool HostMatches(string host, IEnumerable<string> sites)
    {
        host = host.ToLowerInvariant().TrimEnd('.');
        foreach (var raw in sites)
        {
            string site = raw.Trim().ToLowerInvariant().TrimStart('*').TrimStart('.').TrimEnd('.');
            if (site.Length == 0) continue;
            if (host == site || host.EndsWith("." + site, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}

/// <summary>Which copied links Haul offers to download (same rules as the Mac's ClipboardWatcher).</summary>
public static class LinkDetection
{
    /// <summary>File extensions worth offering when a link to them is copied.</summary>
    public static readonly HashSet<string> DownloadableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "mkv", "webm", "mov", "avi", "m4v", "mp3", "m4a", "flac", "wav", "ogg", "opus",
        "pdf", "epub", "zip", "rar", "7z", "tar", "gz", "tgz", "bz2", "xz", "zst", "iso",
        "dmg", "pkg", "exe", "msi", "deb", "rpm", "apk", "ipa", "bin", "img", "torrent",
    };

    /// <summary>What to tell people when a link has a scheme Haul can't download.</summary>
    public const string UnsupportedMessage = "Haul can download http://, https://, ftp:// and ftps:// links.";

    /// <summary>
    /// The text as a link Haul can download — http, https, ftp or ftps — when it is exactly one link (surrounding
    /// spaces allowed), else null.
    /// </summary>
    public static Uri? AsWebLink(string? text) => AsWebLink(text, allowSpaces: false);

    /// <param name="allowSpaces">true for links that arrive already separated (haul:// parameters), where "a b.zip" means "a%20b.zip".</param>
    public static Uri? AsWebLink(string? text, bool allowSpaces)
    {
        string? t = text?.Trim();
        if (string.IsNullOrEmpty(t) || (!allowSpaces && t.Any(char.IsWhiteSpace))) return null;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var url)) return null;
        if (!Http.IsSupported(url)) return null;
        return string.IsNullOrEmpty(url.Host) ? null : url;
    }

    /// <summary>True for ftp:// and ftps:// links.</summary>
    public static bool IsFtp(Uri url) => Http.IsFtp(url);

    /// <summary>An ftp(s) link that names a file (not a folder listing ending in "/").</summary>
    static bool IsFtpFile(Uri url)
    {
        if (!Http.IsFtp(url)) return false;
        string last = url.AbsolutePath.Split('/').LastOrDefault() ?? "";
        return last.Length > 0;
    }

    /// <summary>Extension of the link's last path part, lower case without the dot ("" if none).</summary>
    public static string Extension(Uri url)
    {
        string last = url.AbsolutePath.Split('/').LastOrDefault() ?? "";
        int dot = last.LastIndexOf('.');
        return dot < 0 || dot == last.Length - 1 ? "" : Uri.UnescapeDataString(last[(dot + 1)..]).ToLowerInvariant();
    }

    /// <summary>
    /// The copied text as a link worth offering — it points at a downloadable file type or a video page — or null.
    /// Skip rules (extensions, sites) are applied when given.
    /// </summary>
    public static Uri? DownloadableLink(string? text, SkipRules? skip = null)
    {
        if (AsWebLink(text) is not { } url) return null;
        if (skip is not null && IsSkipped(url, skip)) return null;
        // A copied ftp link to a file is a download whatever its type.
        return DownloadableExtensions.Contains(Extension(url)) || VideoSites.IsVideoPage(url) || IsFtpFile(url) ? url : null;
    }

    /// <summary>True when the skip rules say to leave this link alone (site exception or skipped extension).</summary>
    public static bool IsSkipped(Uri url, SkipRules skip, string? fileName = null)
    {
        if (VideoSites.HostMatches(url.Host, skip.SiteExceptions)) return true;
        string ext = fileName is not null ? Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant() : Extension(url);
        return ext.Length > 0 && skip.Extensions.Any(e => string.Equals(e.Trim().TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when a known size is under the minimum.</summary>
    public static bool IsTooSmall(long? size, SkipRules skip) => skip.MinSizeKB > 0 && size is { } s && s >= 0 && s < skip.MinSizeKB * 1000L;
}

/// <summary>Remembers the last offered link so the same copy isn't offered twice. The UI feeds it clipboard text.</summary>
public sealed class ClipboardWatcher(SettingsStore settings)
{
    string? _lastOffered;

    /// <summary>Call when the clipboard changes (WM_CLIPBOARDUPDATE). Returns the link to offer, or null.</summary>
    public Uri? Check(string? clipboardText)
    {
        var s = settings.Current;
        if (!s.WatchClipboard) return null;
        if (LinkDetection.DownloadableLink(clipboardText, s.Skip) is not { } url) return null;
        if (url.AbsoluteUri == _lastOffered) return null;
        _lastOffered = url.AbsoluteUri;
        return url;
    }
}

/// <summary>A link handed to Haul from outside: the browser extension (bridge /add), a haul:// link, the command line.</summary>
public sealed record IncomingLink(
    string Url,
    string? Filename = null,
    string? Referrer = null,
    string? Cookies = null,
    string? UserAgent = null,
    string? PageTitle = null,
    bool Direct = false);

/// <summary>A link waiting for the user in the Add dialog.</summary>
public sealed record PendingAdd
{
    public required Uri Url { get; init; }
    public string? SuggestedName { get; init; }
    public string? Referrer { get; init; }
    public string? Cookies { get; init; }
    public string? UserAgent { get; init; }
    public string? PageTitle { get; init; }
    public bool FromBrowser { get; init; }
    /// <summary>Show the quality picker (look up with yt-dlp) instead of probing a file.</summary>
    public bool IsVideoPage { get; init; }
    public bool IsPlaylist { get; init; }
    /// <summary>Why the dialog is shown instead of starting at once (e.g. a skip rule matched), for a hint line.</summary>
    public string? Reason { get; init; }
    /// <summary>What the probe found, if the link was already checked.</summary>
    public RemoteInfo? Probed { get; init; }
    /// <summary>Folder to save in (command line /p); null = the usual one.</summary>
    public string? Folder { get; init; }

    public static PendingAdd From(Uri url, IncomingLink? link = null, bool fromBrowser = false, string? reason = null, RemoteInfo? probed = null) => new()
    {
        Url = url,
        SuggestedName = string.IsNullOrWhiteSpace(link?.Filename) ? null : link!.Filename,
        Referrer = link?.Referrer,
        Cookies = link?.Cookies,
        UserAgent = link?.UserAgent,
        PageTitle = link?.PageTitle,
        FromBrowser = fromBrowser,
        IsVideoPage = VideoSites.IsVideoPage(url),
        IsPlaylist = VideoSites.IsPlaylist(url),
        Reason = reason,
        Probed = probed,
    };
}

public enum IncomingAction
{
    /// <summary>Nothing to do (not a web link).</summary>
    Ignored,
    /// <summary>Open the Add dialog with <see cref="IncomingResult.Pending"/>.</summary>
    ShowAddDialog,
    /// <summary>Added and queued; <see cref="IncomingResult.Item"/> is the new download.</summary>
    Started,
}

public sealed record IncomingResult(IncomingAction Action, PendingAdd? Pending = null, DownloadItem? Item = null, string? Reason = null);

/// <summary>haul://add?url=… links (bookmarklets, other apps, a second Haul launch).</summary>
public static class HaulUrl
{
    /// <summary>
    /// Reads <c>haul://add?url=&lt;link&gt;[&amp;filename=…&amp;referrer=…]</c> (also <c>haul:add?url=…</c> and
    /// <c>haul://add/?url=…</c>). Returns null unless it holds an http(s) link.
    /// </summary>
    public static IncomingLink? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string t = text.Trim();
        if (!t.StartsWith("haul:", StringComparison.OrdinalIgnoreCase)) return null;
        string rest = t[5..].TrimStart('/');
        int q = rest.IndexOf('?');
        string action = (q < 0 ? rest : rest[..q]).TrimEnd('/');
        if (!action.Equals("add", StringComparison.OrdinalIgnoreCase) || q < 0) return null;
        var query = ParseQuery(rest[(q + 1)..]);
        if (!query.TryGetValue("url", out var link) || LinkDetection.AsWebLink(link, allowSpaces: true) is not { } url) return null;
        return new IncomingLink(url.AbsoluteUri,
            Filename: query.GetValueOrDefault("filename"),
            Referrer: query.GetValueOrDefault("referrer"),
            PageTitle: query.GetValueOrDefault("title"));
    }

    static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string key = Decode(eq < 0 ? part : part[..eq]);
            string value = eq < 0 ? "" : Decode(part[(eq + 1)..]);
            result.TryAdd(key, value);
        }
        return result;
    }

    static string Decode(string s)
    {
        try { return Uri.UnescapeDataString(s.Replace('+', ' ')); } catch (Exception) { return s; }
    }

    /// <summary>Builds a haul://add link (for tests and "copy as haul link").</summary>
    public static string Build(string url) => "haul://add?url=" + Uri.EscapeDataString(url);
}

/// <summary>
/// What happens with links from outside the window (port of the Mac's AppActions). Decides between opening the
/// Add dialog and starting at once; the UI shows the dialog.
/// </summary>
public sealed class AppActions(DownloadStore store, SettingsStore settings,
    Func<Uri, IReadOnlyDictionary<string, string>, CancellationToken, Task<RemoteInfo>>? probe = null)
{
    readonly Func<Uri, IReadOnlyDictionary<string, string>, CancellationToken, Task<RemoteInfo>> _probe =
        probe ?? ((url, headers, ct) =>
        {
            var clean = LinkCredentials.Strip(url, out var login);   // a password in the link goes as a credential
            return Prober.ProbeAsync(clean, headers, null, login, ct);
        });

    /// <summary>
    /// A download caught by the browser extension. If "ask before" is off (or the link is <c>Direct</c>) and it isn't a
    /// video page, the server is asked for the file's name and it starts at once; otherwise the Add dialog opens.
    /// The browser has already cancelled its own download, so a link matching a skip rule is never dropped: it goes
    /// to the Add dialog instead of starting by itself.
    /// </summary>
    public async Task<IncomingResult> ReceivedFromBrowserAsync(IncomingLink link, CancellationToken cancellationToken = default)
    {
        if (LinkDetection.AsWebLink(link.Url) is not { } url) return new IncomingResult(IncomingAction.Ignored, Reason: "Not a web link.");
        var s = settings.Current;
        bool video = VideoSites.IsVideoPage(url);
        bool direct = link.Direct || !s.AskBeforeBrowserDownloads;
        if (video || !direct) return Dialog(url, link, video ? "Video page: choose a quality." : null);
        if (LinkDetection.IsSkipped(url, s.Skip, link.Filename))
            return Dialog(url, link, "This site or file type is on the skip list.");

        var headers = Headers(link);
        RemoteInfo info;
        try { info = await _probe(url, headers, cancellationToken).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Dialog(url, link, null);   // the dialog shows the server's answer and lets the user retry
        }
        if (string.Equals(info.MimeType, "text/html", StringComparison.OrdinalIgnoreCase)) return Dialog(url, link, null, info);
        string name = FileNames.Sanitize(string.IsNullOrWhiteSpace(link.Filename) ? info.SuggestedFilename : link.Filename);
        if (LinkDetection.IsSkipped(url, s.Skip, name)) return Dialog(url, link, "This file type is on the skip list.", info);
        if (LinkDetection.IsTooSmall(info.Size, s.Skip)) return Dialog(url, link, "The file is smaller than the minimum size to catch.", info);

        var item = store.Add(new AddRequest
        {
            Url = url.AbsoluteUri,
            FileName = name,
            Size = info.Size,
            Referrer = link.Referrer,
            Cookies = link.Cookies,
            UserAgent = link.UserAgent,
        });
        return new IncomingResult(IncomingAction.Started, Item: item);
    }

    /// <summary>
    /// <c>Haul.exe /d URL [/p folder] [/f name] [/a] [/n]</c>. Without /n or /a the Add dialog opens (with the folder and
    /// name filled in). With them the download is added without questions: /a adds it to the main queue without
    /// starting (it waits for the queue), /n starts it. Video pages get the default quality; files get the server's
    /// name unless /f gives one.
    /// </summary>
    public async Task<IncomingResult> FromCommandLineAsync(AppCommand command, CancellationToken cancellationToken = default)
    {
        if (command.Url is null) return new IncomingResult(IncomingAction.Ignored, Reason: "No link given with /d.");
        if (LinkDetection.AsWebLink(command.Url, allowSpaces: true) is not { } url)
            return new IncomingResult(IncomingAction.Ignored, Reason: LinkDetection.UnsupportedMessage);
        string? folder = string.IsNullOrWhiteSpace(command.Folder) ? null : command.Folder.Trim();
        string? name = string.IsNullOrWhiteSpace(command.FileName) ? null : FileNames.Sanitize(command.FileName.Trim());
        if (!command.Silent && !command.AddToQueue)
            return new IncomingResult(IncomingAction.ShowAddDialog, PendingAdd.From(url) with { SuggestedName = name, Folder = folder });

        var s = settings.Current;
        bool video = VideoSites.IsVideoPage(url);
        RemoteInfo? info = null;
        if (!video && name is null)
        {
            try { info = await _probe(url, new Dictionary<string, string>(), cancellationToken).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { /* the download reports it */ }
            // A web page rather than a file: look for a video on it, like the command-line tool does.
            if (info is not null && string.Equals(info.MimeType, "text/html", StringComparison.OrdinalIgnoreCase) && !Http.IsFtp(url)) video = true;
        }
        var item = store.Add(new AddRequest
        {
            Url = url.AbsoluteUri,
            Kind = video ? DownloadKind.Video : DownloadKind.File,
            QualityId = video ? s.DefaultQuality : null,
            FileName = video ? null : name ?? (info is null ? null : FileNames.Sanitize(info.SuggestedFilename)),
            Size = video ? null : info?.Size,
            Resumable = video ? null : info?.AcceptsRanges,
            Folder = folder,
            QueueId = QueueSettings.MainId,
            Start = !command.AddToQueue,
        });
        return new IncomingResult(IncomingAction.Started, Item: item);
    }

    /// <summary>A haul:// link: opens the Add dialog for its link (or returns Ignored).</summary>
    public IncomingResult OpenHaulUrl(string text) =>
        HaulUrl.Parse(text) is { } link && LinkDetection.AsWebLink(link.Url) is { } url
            ? new IncomingResult(IncomingAction.ShowAddDialog, PendingAdd.From(url, link))
            : new IncomingResult(IncomingAction.Ignored, Reason: "Not a haul://add link.");

    /// <summary>A link dropped on the window or the drop target, or typed: opens the Add dialog.</summary>
    public IncomingResult LinkDropped(string text) =>
        LinkDetection.AsWebLink(text) is { } url
            ? new IncomingResult(IncomingAction.ShowAddDialog, PendingAdd.From(url))
            : new IncomingResult(IncomingAction.Ignored, Reason: "Not a web link.");

    static IncomingResult Dialog(Uri url, IncomingLink link, string? reason, RemoteInfo? info = null) =>
        new(IncomingAction.ShowAddDialog, PendingAdd.From(url, link, fromBrowser: true, reason, info), Reason: reason);

    static Dictionary<string, string> Headers(IncomingLink link)
    {
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(link.Referrer)) h["Referer"] = link.Referrer;
        if (!string.IsNullOrEmpty(link.Cookies)) h["Cookie"] = link.Cookies;
        if (!string.IsNullOrEmpty(link.UserAgent)) h["User-Agent"] = link.UserAgent;
        return h;
    }
}

/// <summary>The links of a web page sent by the browser extension ("Download all links"), ready for the pick list.</summary>
public static class PageLinks
{
    /// <summary>
    /// Downloadable links in page order without duplicates (fragments dropped), each with the page as referrer and
    /// only its own cookies: <paramref name="cookiesFor"/> (the bridge's <see cref="BridgeLinksRequest.CookiesFor"/>)
    /// gives the page's cookies to links on the page's own site and nothing to others. Texts are trimmed to 120 characters.
    /// </summary>
    public static (List<LinkEntry> Entries, Dictionary<string, string> Texts, int Skipped) Entries(
        IReadOnlyList<(string Url, string? Text)> links, string? referrer, Func<string, string?>? cookiesFor = null, string? userAgent = null)
    {
        string? page = LinkDetection.AsWebLink(referrer) is { } r ? r.AbsoluteUri : null;
        string? ua = string.IsNullOrWhiteSpace(userAgent) || userAgent.Any(char.IsControl) ? null : userAgent.Trim();
        var entries = new List<LinkEntry>();
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int skipped = 0;
        foreach (var (raw, text) in links)
        {
            if (LinkDetection.AsWebLink(raw?.Trim(), allowSpaces: true) is not { } url) { skipped++; continue; }
            string clean = Haul.Core.Grabber.HtmlLinks.WithoutFragment(url).AbsoluteUri;
            if (!seen.Add(clean)) continue;
            string? cookies = cookiesFor?.Invoke(clean);
            if (cookies is not null && cookies.Any(char.IsControl)) cookies = null;
            entries.Add(new LinkEntry { Url = clean, Referrer = page, Cookies = cookies, UserAgent = ua });
            if (!string.IsNullOrWhiteSpace(text)) texts[clean] = text.Trim().Length > 120 ? text.Trim()[..117] + "…" : text.Trim();
        }
        return (entries, texts, skipped);
    }
}
