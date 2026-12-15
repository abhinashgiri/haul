using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Haul.Core.Grabber;

namespace Haul.Core.App;

/// <summary>
/// One link in a list being imported or exported. Only <see cref="Url"/> is required; the rest is used when known.
/// Queue is the queue's <em>name</em> (ids differ between PCs).
/// </summary>
public sealed record LinkEntry
{
    /// <summary>Not <c>required</c>, so one entry without a link doesn't make the whole JSON file unreadable.</summary>
    [JsonPropertyName("url")] public string Url { get; init; } = "";
    [JsonPropertyName("name")] public string? FileName { get; init; }
    [JsonPropertyName("folder")] public string? Folder { get; init; }
    [JsonPropertyName("queue")] public string? Queue { get; init; }
    [JsonPropertyName("category")] public string? Category { get; init; }
    [JsonPropertyName("referrer")] public string? Referrer { get; init; }
    [JsonPropertyName("userAgent")] public string? UserAgent { get; init; }
    /// <summary>Only from IDM .ef2 files or the grabber; never written to Haul's JSON (cookies are private).</summary>
    [JsonIgnore] public string? Cookies { get; init; }
    [JsonPropertyName("size")] public long? Size { get; init; }
    /// <summary>"video" for a video page (downloaded with yt-dlp); null/"file" for a file.</summary>
    [JsonPropertyName("kind")] public string? Kind { get; init; }
    /// <summary>Videos: the quality id, e.g. "1080" or "audio-mp3".</summary>
    [JsonPropertyName("quality")] public string? Quality { get; init; }
    [JsonPropertyName("title")] public string? Title { get; init; }
}

/// <summary>What was read from a list, plus anything worth telling the user.</summary>
public sealed record LinkImport(IReadOnlyList<LinkEntry> Links, IReadOnlyList<string> Warnings);

public enum LinkListFormat { Text, Json, Ef2 }

/// <summary>How imported links are added.</summary>
public sealed record LinkAddOptions
{
    /// <summary>Folder for links that have none (or whose folder can't be used here). Null = Settings, by category.</summary>
    public string? Folder { get; init; }
    /// <summary>Queue id for links that name no queue (or one that doesn't exist here). Null = main queue.</summary>
    public string? QueueId { get; init; }
    /// <summary>Category for links that name none. Null = by file type.</summary>
    public string? Category { get; init; }
    /// <summary>
    /// Use the folder saved with each link — only when it is inside Haul's download folder or a category folder,
    /// or listed in <see cref="ConfirmedFolders"/> (the user agreed to it). Off by default: a shared list must not
    /// choose where files land.
    /// </summary>
    public bool UseSavedFolders { get; init; }
    /// <summary>Folders outside the download folders that the user explicitly accepted (see <see cref="LinkLists.FoldersNeedingConfirmation"/>).</summary>
    public IReadOnlyCollection<string> ConfirmedFolders { get; init; } = [];
    /// <summary>Use the queue named with each link when this PC has a queue of that name.</summary>
    public bool UseSavedQueues { get; init; } = true;
    /// <summary>Create queues named in the list that this PC doesn't have yet.</summary>
    public bool CreateMissingQueues { get; init; }
    /// <summary>Leave out links already in the download list.</summary>
    public bool SkipExisting { get; init; } = true;
    /// <summary>false = add them waiting ("Download later"); they start when their queue starts.</summary>
    public bool Start { get; init; }
    /// <summary>Sent with every link that has none of its own.</summary>
    public string? Referrer { get; init; }
    public string? Cookies { get; init; }
}

public sealed record LinkAddResult(int Added, int SkippedExisting, int Invalid, IReadOnlyList<DownloadItem> Items);

/// <summary>
/// Link lists: plain text (one link per line), links found in pasted text or HTML, Haul's own JSON (to move a queue
/// to another PC), and IDM's .ef2 export files.
/// </summary>
public static partial class LinkLists
{
    public const string JsonFormatName = "haul-links";

    // MARK: Reading

    /// <summary>Reads a file, choosing the format from its extension or, failing that, its content.</summary>
    public static LinkImport ReadFile(string path)
    {
        string text = File.ReadAllText(path);   // detects UTF-8/UTF-16 byte order marks; UTF-8 otherwise
        string ext = Path.GetExtension(path).ToLowerInvariant();
        var format = ext switch
        {
            ".ef2" => LinkListFormat.Ef2,
            ".json" => LinkListFormat.Json,
            _ => Detect(text),
        };
        return Read(text, format);
    }

    public static LinkImport Read(string text, LinkListFormat format) => format switch
    {
        LinkListFormat.Json => ParseJson(text),
        LinkListFormat.Ef2 => ParseEf2(text),
        _ => ParseText(text),
    };

    /// <summary>JSON when it starts with "{" or "[", .ef2 when the first line is "&lt;", else text.</summary>
    public static LinkListFormat Detect(string text)
    {
        string t = text.TrimStart('﻿', ' ', '\t', '\r', '\n');
        if (t.StartsWith('{') || t.StartsWith('[')) return LinkListFormat.Json;
        string first = t.Split('\n', 2)[0].Trim();
        return first == "<" ? LinkListFormat.Ef2 : LinkListFormat.Text;
    }

    /// <summary>
    /// A text list: one link per line; blank lines and lines starting with # are skipped. A line may be
    /// "link&lt;TAB&gt;name&lt;TAB&gt;folder" (what <see cref="ToText"/> writes with details). Anything else on a line —
    /// or a whole HTML page — is searched for links.
    /// </summary>
    public static LinkImport ParseText(string text)
    {
        if (LooksLikeHtml(text)) return new LinkImport(ExtractLinks(text).Select(u => new LinkEntry { Url = u }).ToList(), []);
        var links = new List<LinkEntry>();
        var warnings = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int lineNo = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNo++;
            string line = raw.Trim().TrimStart('﻿');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            string[] fields = raw.TrimEnd('\r').Split('\t');
            if (fields.Length > 1 && LinkDetection.AsWebLink(fields[0].Trim()) is { } tabbed)
            {
                if (seen.Add(tabbed.AbsoluteUri))
                    links.Add(new LinkEntry
                    {
                        Url = tabbed.AbsoluteUri,
                        FileName = Blank(fields[1]),
                        Folder = fields.Length > 2 ? Blank(fields[2]) : null,
                    });
                continue;
            }
            if (LinkDetection.AsWebLink(line) is { } url)
            {
                if (seen.Add(url.AbsoluteUri)) links.Add(new LinkEntry { Url = url.AbsoluteUri });
                continue;
            }
            var found = ExtractLinks(line);
            if (found.Count == 0) warnings.Add($"Line {lineNo} has no web link: \"{Short(line)}\"");
            foreach (var u in found) if (seen.Add(u)) links.Add(new LinkEntry { Url = u });
        }
        return new LinkImport(links, warnings);
    }

    /// <summary>
    /// Every http(s)/ftp(s) link in pasted text or HTML, in order, without duplicates: href/src/srcset of HTML tags
    /// (relative ones resolved against <paramref name="baseUrl"/> when given) and bare links in the text.
    /// </summary>
    public static List<string> ExtractLinks(string text, Uri? baseUrl = null)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(Uri? u)
        {
            if (u is not null && LinkDetection.AsWebLink(u.AbsoluteUri) is not null && seen.Add(u.AbsoluteUri)) result.Add(u.AbsoluteUri);
        }
        if (LooksLikeHtml(text))
        {
            var page = HtmlLinks.Parse(text);
            foreach (var link in page.Links)
            {
                if (baseUrl is not null) Add(HtmlLinks.Resolve(baseUrl, page.BaseHref, link.Url));
                else if (Uri.TryCreate(link.Url.Trim(), UriKind.Absolute, out var abs)) Add(HtmlLinks.WithoutFragment(abs));
                else if (page.BaseHref is not null && Uri.TryCreate(page.BaseHref, UriKind.Absolute, out var b)) Add(HtmlLinks.Resolve(b, null, link.Url));
            }
        }
        foreach (Match m in BareLink().Matches(text))
        {
            string candidate = TrimTrailing(WebUtility.HtmlDecode(m.Value));
            if (LinkDetection.AsWebLink(candidate) is { } u) Add(HtmlLinks.WithoutFragment(u));
        }
        return result;
    }

    /// <summary>Drops punctuation that ends a sentence rather than the link: "see https://x.com/a.zip." → …a.zip.</summary>
    static string TrimTrailing(string url)
    {
        while (url.Length > 0)
        {
            char c = url[^1];
            if (".,;:!?'\"*".Contains(c)) { url = url[..^1]; continue; }
            // Keep a ")" that closes a "(" in the link (Wikipedia-style), drop an unmatched one.
            if (c is ')' or ']' or '}')
            {
                char open = c == ')' ? '(' : c == ']' ? '[' : '{';
                if (url.Count(ch => ch == open) < url.Count(ch => ch == c)) { url = url[..^1]; continue; }
            }
            break;
        }
        return url;
    }

    [GeneratedRegex(@"(?:https?|ftps?)://[^\s<>""'`]+", RegexOptions.IgnoreCase)]
    private static partial Regex BareLink();

    static bool LooksLikeHtml(string text) => HtmlTag().IsMatch(text);

    [GeneratedRegex(@"<(a|img|html|body|div|p|video|audio|source|link|base|iframe|span|table|li)[\s>]", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTag();

    // MARK: Haul JSON

    sealed class JsonFile
    {
        [JsonPropertyName("format")] public string Format { get; set; } = JsonFormatName;
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("exported")] public DateTimeOffset? Exported { get; set; }
        [JsonPropertyName("links")] public List<LinkEntry> Links { get; set; } = [];
    }

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Haul's list file: <c>{"format":"haul-links","version":1,"links":[{url,name,folder,queue,category,…}]}</c>; a bare array works too.</summary>
    public static LinkImport ParseJson(string text)
    {
        var warnings = new List<string>();
        List<LinkEntry?>? raw;
        try
        {
            string t = text.TrimStart('﻿', ' ', '\t', '\r', '\n');
            if (t.StartsWith('['))
                raw = JsonSerializer.Deserialize<List<LinkEntry?>>(t, JsonOptions);
            else
            {
                using var doc = JsonDocument.Parse(t, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if (doc.RootElement.TryGetProperty("format", out var f) && f.ValueKind == JsonValueKind.String && f.GetString() != JsonFormatName)
                    warnings.Add($"This file says it is \"{f.GetString()}\", not a Haul link list; reading it anyway.");
                if (doc.RootElement.TryGetProperty("version", out var v) && v.TryGetInt32(out int version) && version > 1)
                    warnings.Add("This list was made by a newer Haul; some details may be left out.");
                raw = doc.RootElement.TryGetProperty("links", out var links)
                    ? links.Deserialize<List<LinkEntry?>>(JsonOptions)
                    : throw new JsonException("no \"links\"");
            }
        }
        catch (JsonException e)
        {
            return new LinkImport([], [$"This isn't a Haul link list ({e.Message})."]);
        }
        var result = new List<LinkEntry>();
        int bad = 0;
        foreach (var e in raw ?? [])
        {
            if (e is null || LinkDetection.AsWebLink(e.Url, allowSpaces: true) is not { } url) { bad++; continue; }
            result.Add(e with { Url = url.AbsoluteUri });
        }
        if (bad > 0) warnings.Add($"{bad} entr{(bad == 1 ? "y has" : "ies have")} no usable web link and {(bad == 1 ? "was" : "were")} left out.");
        return new LinkImport(result, warnings);
    }

    public static string ToJson(IEnumerable<LinkEntry> links, DateTimeOffset? exported = null) =>
        JsonSerializer.Serialize(new JsonFile { Exported = exported ?? DateTimeOffset.Now, Links = links.Select(ForExport).ToList() }, JsonOptions);

    // MARK: IDM .ef2

    /// <summary>
    /// IDM's export file (Tasks › Export › to IDM export file). Each link is a block:
    /// <code>
    /// &lt;
    /// https://example.com/file.zip
    /// referer: https://example.com/
    /// cookie: a=b
    /// User-Agent: Mozilla/5.0 …
    /// filename: file.zip
    /// username: …
    /// password: …
    /// postdata: …
    /// &gt;
    /// </code>
    /// Haul reads the link, referer, cookie, User-Agent and filename. Blocks with postdata (a form POST) are
    /// skipped: Haul only downloads with GET, so they would fetch the wrong thing. Usernames/passwords are not
    /// imported (Haul keeps no per-download passwords); such links are imported with a warning.
    /// </summary>
    public static LinkImport ParseEf2(string text)
    {
        var links = new List<LinkEntry>();
        var warnings = new List<string>();
        int withLogin = 0, withPost = 0, bad = 0;
        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim().TrimStart('﻿') != "<") continue;
            string? url = null, referer = null, cookie = null, agent = null, filename = null;
            bool login = false, post = false;
            int j = i + 1;
            for (; j < lines.Length; j++)
            {
                string line = lines[j].Trim();
                if (line == ">") break;
                if (line == "<") { j--; break; }   // missing ">": the next block starts
                if (line.Length == 0) continue;
                if (url is null && line.Contains("://")) { url = line; continue; }
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string key = line[..colon].Trim().ToLowerInvariant();
                string value = line[(colon + 1)..].Trim();
                switch (key)
                {
                    case "referer" or "referrer": referer = Blank(value); break;
                    case "cookie": cookie = Blank(value); break;
                    case "user-agent": agent = Blank(value); break;
                    case "filename": filename = Blank(value); break;
                    case "username" or "password": if (value.Length > 0) login = true; break;
                    case "postdata": if (value.Length > 0) post = true; break;
                }
            }
            i = j;
            if (post) { withPost++; continue; }
            if (LinkDetection.AsWebLink(url, allowSpaces: true) is not { } u) { bad++; continue; }
            if (login) withLogin++;
            links.Add(new LinkEntry { Url = u.AbsoluteUri, Referrer = referer, Cookies = cookie, UserAgent = agent, FileName = filename });
        }
        if (withPost > 0) warnings.Add($"{withPost} link(s) need a form to be sent (POST) and were left out: Haul can't download those.");
        if (withLogin > 0) warnings.Add($"{withLogin} link(s) had a user name and password in IDM; Haul doesn't import passwords, so those may fail.");
        if (bad > 0) warnings.Add($"{bad} entr{(bad == 1 ? "y" : "ies")} had no usable link (only http, https, ftp and ftps work).");
        return new LinkImport(links, warnings);
    }

    /// <summary>Writes an .ef2 file IDM can import (link, referer, User-Agent, filename; no cookies or passwords).</summary>
    public static string ToEf2(IEnumerable<LinkEntry> links)
    {
        var sb = new StringBuilder();
        foreach (var l in links.Select(ForExport))
        {
            sb.Append("<\r\n").Append(OneLine(l.Url)).Append("\r\n");
            if (Blank(l.Referrer) is { } r) sb.Append("referer: ").Append(OneLine(r)).Append("\r\n");
            if (Blank(l.UserAgent) is { } ua) sb.Append("User-Agent: ").Append(OneLine(ua)).Append("\r\n");
            if (Blank(l.FileName) is { } f) sb.Append("filename: ").Append(OneLine(f)).Append("\r\n");
            sb.Append(">\r\n");
        }
        return sb.ToString();
    }

    // MARK: Text export

    /// <summary>One link per line; with details, "link&lt;TAB&gt;name&lt;TAB&gt;folder" (read back by <see cref="ParseText"/>).</summary>
    public static string ToText(IEnumerable<LinkEntry> links, bool withDetails = false)
    {
        var sb = new StringBuilder();
        foreach (var l in links.Select(ForExport))
        {
            sb.Append(OneLine(l.Url));
            if (withDetails && (Blank(l.FileName) is not null || Blank(l.Folder) is not null))
                sb.Append('\t').Append(OneLine(l.FileName ?? "").Replace('\t', ' ')).Append('\t').Append(OneLine(l.Folder ?? "").Replace('\t', ' '));
            sb.Append("\r\n");
        }
        return sb.ToString();
    }

    public static string Write(IEnumerable<LinkEntry> links, LinkListFormat format, bool withDetails = true) => format switch
    {
        LinkListFormat.Json => ToJson(links),
        LinkListFormat.Ef2 => ToEf2(links),
        _ => ToText(links, withDetails),
    };

    // MARK: From and to the download list

    /// <summary>Download list rows as entries (queue by name, so they land in the same-named queue on another PC).</summary>
    public static List<LinkEntry> FromItems(IEnumerable<DownloadItem> items, AppSettings settings) =>
        items.Select(i => new LinkEntry
        {
            Url = WithoutUserInfo(i.Url),
            FileName = i.Kind == DownloadKind.File ? i.FileName : null,
            Folder = string.IsNullOrEmpty(i.Folder) ? null : i.Folder,
            Queue = settings.Queue(i.QueueId)?.Name,
            Category = i.Category,
            Referrer = i.Referrer is null ? null : WithoutUserInfo(i.Referrer),
            UserAgent = i.UserAgent,
            Size = i.Size,
            Kind = i.Kind == DownloadKind.Video ? "video" : null,
            Quality = i.Kind == DownloadKind.Video ? i.QualityId : null,
            Title = i.Kind == DownloadKind.Video && i.Title is { } t ? LinkCredentials.Redact(t) : null,
        }).ToList();

    /// <summary>
    /// Adds the links to the download list. Each one keeps its own name, folder, queue and category when it has
    /// them and they can be used on this PC; otherwise <paramref name="options"/> decides.
    /// </summary>
    public static LinkAddResult AddToStore(DownloadStore store, IEnumerable<LinkEntry> links, LinkAddOptions options)
    {
        var settings = store.Settings;
        var existing = options.SkipExisting
            ? store.Items.Select(i => i.Url).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var list = links.ToList();

        if (options.UseSavedQueues && options.CreateMissingQueues)
        {
            var missing = list.Select(l => l.Queue?.Trim()).Where(q => !string.IsNullOrEmpty(q)).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(q => QueueByName(settings.Current, q!) is null).ToList();
            if (missing.Count > 0)
                settings.Update(s =>
                {
                    foreach (var name in missing)
                        if (QueueByName(s, name!) is null)
                            s.Queues.Add(new QueueSettings { Id = "q-" + Guid.NewGuid().ToString("N")[..8], Name = name! });
                });
        }

        var current = settings.Current;
        var added = new List<DownloadItem>();
        int skipped = 0, invalid = 0;
        foreach (var l in list)
        {
            if (LinkDetection.AsWebLink(l.Url, allowSpaces: true) is not { } url) { invalid++; continue; }
            if (!existing.Add(url.AbsoluteUri)) { skipped++; continue; }
            string? queue = options.QueueId;
            if (options.UseSavedQueues && Blank(l.Queue) is { } qn && QueueByName(current, qn) is { } q) queue = q.Id;
            string? folder = options.UseSavedFolders && SavedFolder(l.Folder, current, options.ConfirmedFolders) is { } f ? f : options.Folder;
            string? category = Blank(l.Category) is { } c && current.Category(c) is not null ? c : options.Category;
            bool video = string.Equals(l.Kind, "video", StringComparison.OrdinalIgnoreCase);
            try
            {
                added.Add(store.Add(new AddRequest
                {
                    Url = url.AbsoluteUri,
                    Kind = video ? DownloadKind.Video : DownloadKind.File,
                    FileName = video ? null : Blank(l.FileName),
                    Title = video ? Blank(l.Title) : null,
                    QualityId = video ? Blank(l.Quality) ?? current.DefaultQuality : null,
                    Folder = folder,
                    Category = category,
                    QueueId = queue,
                    Size = l.Size,
                    Start = options.Start,
                    Referrer = Blank(l.Referrer) ?? options.Referrer,
                    Cookies = Blank(l.Cookies) ?? options.Cookies,
                    UserAgent = Blank(l.UserAgent),
                }));
            }
            catch (ArgumentException) { invalid++; }
        }
        return new LinkAddResult(added.Count, skipped, invalid, added);
    }

    static QueueSettings? QueueByName(AppSettings s, string nameOrId) =>
        s.Queues.FirstOrDefault(q => string.Equals(q.Name, nameOrId.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? s.Queues.FirstOrDefault(q => q.Id == nameOrId.Trim());

    /// <summary>
    /// A folder from a list as a clean full local path, or null when it must not be used. Checked as text only — the
    /// disk (or network) is never touched here, so a <c>\\server\share</c> in a shared list can't make Windows
    /// connect to it (and send the user's login hash). Refused: UNC and device paths (<c>\\…</c>, <c>\\?\</c>,
    /// <c>\\.\</c>), relative paths, paths without a drive letter (Windows), "..", alternate data streams, and
    /// Startup folders.
    /// </summary>
    internal static string? CleanFolder(string? folder)
    {
        if (Blank(folder) is not { } f) return null;
        if (f.Any(char.IsControl) || f.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        if (f.StartsWith(@"\\", StringComparison.Ordinal) || f.StartsWith("//", StringComparison.Ordinal) ||
            f.StartsWith(@"\??\", StringComparison.Ordinal) || f.StartsWith(@"\/", StringComparison.Ordinal) || f.StartsWith(@"/\", StringComparison.Ordinal))
            return null;
        if (OperatingSystem.IsWindows())
        {
            if (f.Length < 3 || !char.IsAsciiLetter(f[0]) || f[1] != ':' || f[2] is not ('\\' or '/')) return null;
            if (f.IndexOf(':', 2) >= 0) return null;   // C:\x\file:stream
        }
        else if (!f.StartsWith('/')) return null;
        if (f.Split('\\', '/').Any(part => part == "..")) return null;
        string full;
        try { full = Path.GetFullPath(f); } catch (Exception) { return null; }
        full = full.Length > 3 ? full.TrimEnd('\\', '/') : full;
        string normal = full.Replace('\\', '/');
        if (normal.Contains("/Start Menu/Programs/Startup", StringComparison.OrdinalIgnoreCase) ||
            normal.Contains("/Startup/", StringComparison.OrdinalIgnoreCase) && normal.Contains("/Start Menu/", StringComparison.OrdinalIgnoreCase))
            return null;
        return full;
    }

    /// <summary>Haul's download folder and every category folder: saved folders inside these are used without asking.</summary>
    static List<string> SafeRoots(AppSettings s)
    {
        var roots = new List<string>();
        void Add(string? path) { if (CleanFolder(path) is { } p) roots.Add(p); }
        Add(s.DownloadFolder);
        foreach (var c in s.Categories)
        {
            Add(c.Folder);
            Add(Path.Combine(s.DownloadFolder, c.Name));
        }
        return roots;
    }

    static bool IsInside(string path, string root)
    {
        string p = path.Replace('\\', '/').TrimEnd('/') + "/";
        string r = root.Replace('\\', '/').TrimEnd('/') + "/";
        return p.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The saved folder to use for a link, or null (then the chosen/default folder is used).</summary>
    internal static string? SavedFolder(string? folder, AppSettings settings, IReadOnlyCollection<string> confirmed)
    {
        if (CleanFolder(folder) is not { } f) return null;
        if (SafeRoots(settings).Any(root => IsInside(f, root))) return f;
        return confirmed.Any(c => CleanFolder(c) is { } cc && string.Equals(cc, f, StringComparison.OrdinalIgnoreCase)) ? f : null;
    }

    /// <summary>
    /// Folders named in the list that are outside Haul's download folders but are existing local folders: the UI
    /// lists them and asks before using them (pass the accepted ones as <see cref="LinkAddOptions.ConfirmedFolders"/>).
    /// Only paths that passed the text checks are looked up on disk, so no network path is ever touched.
    /// </summary>
    public static IReadOnlyList<string> FoldersNeedingConfirmation(IEnumerable<LinkEntry> links, AppSettings settings)
    {
        var roots = SafeRoots(settings);
        var result = new List<string>();
        foreach (var f in links.Select(l => CleanFolder(l.Folder)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (roots.Any(r => IsInside(f, r))) continue;
            try { if (Directory.Exists(f)) result.Add(f); } catch (Exception) { }
        }
        return result;
    }

    /// <summary>The link without "user:password@" (exports never carry passwords).</summary>
    internal static string WithoutUserInfo(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.UserInfo.Length > 0
            ? u.GetComponents(UriComponents.AbsoluteUri & ~UriComponents.UserInfo, UriFormat.UriEscaped)
            : url;

    static LinkEntry ForExport(LinkEntry e) => e with
    {
        Url = WithoutUserInfo(e.Url),
        Referrer = e.Referrer is null ? null : WithoutUserInfo(e.Referrer),
        Title = e.Title is null ? null : LinkCredentials.Redact(e.Title),   // older lists used the link (with its login) as title
        FileName = e.FileName is null ? null : LinkCredentials.Redact(e.FileName),
        Cookies = null,
    };

    static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    static string OneLine(string s) => s.Replace("\r", " ").Replace("\n", " ").Trim();
    static string Short(string s) => s.Length <= 80 ? s : s[..77] + "…";
}
