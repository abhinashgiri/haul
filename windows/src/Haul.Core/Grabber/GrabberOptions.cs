using System.Text.RegularExpressions;

namespace Haul.Core.Grabber;

/// <summary>Which pages the grabber visits.</summary>
public enum GrabberScope
{
    /// <summary>Pages on the start page's site (www.example.com and example.com count as one).</summary>
    SameSite,
    /// <summary>Pages in the start page's folder and below it (e.g. everything under /gallery/).</summary>
    SameFolder,
}

/// <summary>File type presets for the grabber's filter (IDM's "Images", "Audio" … templates).</summary>
public static class FileTypes
{
    public static readonly string[] Images = ["jpg", "jpeg", "png", "gif", "webp", "bmp", "tif", "tiff", "svg", "ico", "avif", "heic"];
    public static readonly string[] Audio = ["mp3", "m4a", "aac", "flac", "wav", "ogg", "oga", "opus", "wma", "mid", "midi"];
    public static readonly string[] Video = ["mp4", "m4v", "mkv", "webm", "mov", "avi", "wmv", "flv", "mpg", "mpeg", "3gp", "ts"];
    public static readonly string[] Documents = ["pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "ods", "odp", "rtf", "txt", "csv", "epub", "mobi", "djvu"];
    public static readonly string[] Archives = ["zip", "rar", "7z", "tar", "gz", "tgz", "bz2", "xz", "zst", "iso", "cab"];
    public static readonly string[] Programs = ["exe", "msi", "msix", "appx", "apk", "dmg", "pkg", "deb", "rpm", "jar"];

    /// <summary>Extensions of addresses that are web pages to read (not files).</summary>
    public static readonly HashSet<string> PageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "html", "htm", "xhtml", "shtml", "php", "php3", "php4", "php5", "asp", "aspx", "jsp", "jspx", "cfm", "cgi", "pl", "do", "action",
    };

    /// <summary>"jpg, .PNG;  gif" → jpg, png, gif.</summary>
    public static HashSet<string> ParseList(string? text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return set;
        foreach (var part in text.Split([',', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            string ext = part.Trim().TrimStart('*').TrimStart('.').ToLowerInvariant();
            if (ext.Length > 0) set.Add(ext);
        }
        return set;
    }

    /// <summary>Lower-case extension of the address's last path part, without the dot ("" if none).</summary>
    public static string Extension(Uri url) => ExtensionOf(Uri.UnescapeDataString(url.AbsolutePath.Split('/').LastOrDefault() ?? ""));

    /// <summary>"Photo.JPG" → "jpg"; "" when the name has no extension.</summary>
    public static string ExtensionOf(string fileName)
    {
        int dot = fileName.LastIndexOf('.');
        return dot < 0 || dot == fileName.Length - 1 ? "" : fileName[(dot + 1)..].ToLowerInvariant();
    }
}

/// <summary>Everything the user chose for one grab (IDM's Grabber wizard).</summary>
public sealed record GrabberOptions
{
    public required Uri StartUrl { get; init; }
    /// <summary>0 = only the start page; 1 = also the pages it links to; and so on.</summary>
    public int Depth { get; init; } = 1;
    public GrabberScope Scope { get; init; } = GrabberScope.SameSite;
    /// <summary>Also read pages on other sites that the site links to (one step only: their links aren't followed).</summary>
    public bool ExternalPagesOneLevel { get; init; }
    /// <summary>Keep files stored on other sites (images on a CDN, downloads on a mirror). Default on.</summary>
    public bool FilesFromOtherSites { get; init; } = true;

    /// <summary>File extensions wanted (lower case, no dot). Empty = every file that isn't a web page.</summary>
    public IReadOnlySet<string> Extensions { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    /// <summary>Bytes; files smaller are left out. Needs a size check per file.</summary>
    public long? MinSize { get; init; }
    /// <summary>Bytes; files larger are left out. Needs a size check per file.</summary>
    public long? MaxSize { get; init; }
    /// <summary>Ask the server for each file's size even without a size filter (slower, but shows sizes).</summary>
    public bool LookUpSizes { get; init; }
    /// <summary>
    /// Only files whose address matches one of these (empty = all). <c>*</c> and <c>?</c> are wildcards; a pattern
    /// without them matches anywhere in the address. Case doesn't matter.
    /// </summary>
    public IReadOnlyList<string> Include { get; init; } = [];
    /// <summary>Files and pages whose address matches one of these are skipped.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];

    public int MaxPages { get; init; } = 200;
    public int MaxFiles { get; init; } = 1000;
    public bool RespectRobots { get; init; } = true;
    /// <summary>Pages read at the same time (2–4 is polite).</summary>
    public int Parallel { get; init; } = 3;
    /// <summary>Least time between two requests to one server (robots.txt Crawl-delay raises it, up to 10 s).</summary>
    public TimeSpan PerHostDelay { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Pages larger than this are read only this far.</summary>
    public int MaxPageBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>Sent with every request to the start page's site (from the browser, for pages behind a login).</summary>
    public string? Cookies { get; init; }
    public string? UserAgent { get; init; }
    /// <summary>Referrer for the start page.</summary>
    public string? Referrer { get; init; }

    internal bool NeedsSizes => MinSize is not null || MaxSize is not null || LookUpSizes;
}

/// <summary>Include/exclude patterns: <c>*</c>, <c>?</c> wildcards over the whole address, or a plain substring.</summary>
public static class UrlPatterns
{
    public static bool Matches(string pattern, string url)
    {
        pattern = pattern.Trim();
        if (pattern.Length == 0) return false;
        if (pattern.IndexOfAny(['*', '?']) < 0) return url.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        string regex = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(url, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    public static bool Any(IEnumerable<string> patterns, string url) => patterns.Any(p => Matches(p, url));

    /// <summary>One pattern per line or separated by commas/semicolons.</summary>
    public static List<string> ParseList(string? text) =>
        string.IsNullOrWhiteSpace(text) ? [] :
        text.Split(['\n', '\r', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
