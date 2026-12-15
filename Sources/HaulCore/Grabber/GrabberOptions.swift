import Foundation

/// Which pages the grabber visits. Raw values match Haul for Windows' project files.
public enum GrabberScope: String, Codable, Sendable, CaseIterable {
    /// Pages on the start page's site (www.example.com and example.com count as one).
    case sameSite = "SameSite"
    /// Pages in the start page's folder and below it (e.g. everything under /gallery/).
    case sameFolder = "SameFolder"
}

/// File type presets for the grabber's filter (IDM's "Images", "Audio" … templates).
public enum FileTypes {
    public static let images = ["jpg", "jpeg", "png", "gif", "webp", "bmp", "tif", "tiff", "svg", "ico", "avif", "heic"]
    public static let audio = ["mp3", "m4a", "aac", "flac", "wav", "ogg", "oga", "opus", "wma", "mid", "midi"]
    public static let video = ["mp4", "m4v", "mkv", "webm", "mov", "avi", "wmv", "flv", "mpg", "mpeg", "3gp", "ts"]
    public static let documents = ["pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "ods", "odp", "rtf", "txt", "csv", "epub", "mobi", "djvu"]
    public static let archives = ["zip", "rar", "7z", "tar", "gz", "tgz", "bz2", "xz", "zst", "iso", "cab"]
    public static let programs = ["exe", "msi", "msix", "appx", "apk", "dmg", "pkg", "deb", "rpm", "jar"]

    /// Extensions of addresses that are web pages to read (not files).
    public static let pageExtensions: Set<String> = [
        "", "html", "htm", "xhtml", "shtml", "php", "php3", "php4", "php5", "asp", "aspx", "jsp", "jspx", "cfm", "cgi", "pl", "do", "action",
    ]

    /// "jpg, .PNG;  gif" → jpg, png, gif (lower case, no dots or "*").
    public static func parseList(_ text: String?) -> Set<String> {
        guard let text, !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return [] }
        var set = Set<String>()
        for part in grabberSplit(text, ",; \t\n\r") {
            let ext = part.trimmingCharacters(in: .whitespacesAndNewlines).drop(while: { $0 == "*" }).drop(while: { $0 == "." }).lowercased()
            if !ext.isEmpty { set.insert(ext) }
        }
        return set
    }

    /// Lower-case extension of the address's last path part, without the dot ("" if none).
    public static func fileExtension(_ url: URL) -> String {
        let last = WebLink.path(url).split(separator: "/", omittingEmptySubsequences: false).last.map(String.init) ?? ""
        return extensionOf(WebLink.unescape(last))
    }

    /// "Photo.JPG" → "jpg"; "" when the name has no extension.
    public static func extensionOf(_ fileName: String) -> String {
        guard let dot = fileName.lastIndex(of: "."), fileName.index(after: dot) != fileName.endIndex else { return "" }
        return fileName[fileName.index(after: dot)...].lowercased()
    }
}

/// Everything the user chose for one grab (IDM's Grabber wizard). Defaults match Haul for Windows.
public struct GrabberOptions: Equatable, Sendable {
    public var startURL: URL
    /// 0 = only the start page; 1 = also the pages it links to; and so on.
    public var depth = 1
    public var scope = GrabberScope.sameSite
    /// Also read pages on other sites that the site links to (one step only: their links aren't followed).
    public var externalPagesOneLevel = false
    /// Keep files stored on other sites (images on a CDN, downloads on a mirror).
    public var filesFromOtherSites = true

    /// File extensions wanted (lower case, no dot). Empty = every file that isn't a web page.
    public var extensions: Set<String> = []
    /// Bytes; files smaller are left out. Needs a size check per file.
    public var minSize: Int64?
    /// Bytes; files larger are left out. Needs a size check per file.
    public var maxSize: Int64?
    /// Ask the server for each file's size even without a size filter (slower, but shows sizes).
    public var lookUpSizes = false
    /// Only files whose address matches one of these (empty = all). `*` and `?` are wildcards; a pattern without
    /// them matches anywhere in the address. Case doesn't matter.
    public var include: [String] = []
    /// Files and pages whose address matches one of these are skipped.
    public var exclude: [String] = []

    public var maxPages = 200
    public var maxFiles = 1000
    public var respectRobots = true
    /// Pages read at the same time (2–4 is polite; clamped to 1–8).
    public var parallel = 3
    /// Least time (seconds) between two requests to one server (robots.txt Crawl-delay raises it, up to 10 s).
    public var perHostDelay: TimeInterval = 0.25
    /// Seconds per request.
    public var requestTimeout: TimeInterval = 30
    /// Pages larger than this are read only this far.
    public var maxPageBytes = 4 * 1024 * 1024

    /// Sent with every request to the start page's origin (from the browser, for pages behind a login).
    public var cookies: String?
    public var userAgent: String?
    /// Referrer for the start page.
    public var referrer: String?

    public init(startURL: URL) { self.startURL = startURL }

    var needsSizes: Bool { minSize != nil || maxSize != nil || lookUpSizes }
}

/// Include/exclude patterns: `*`, `?` wildcards over the whole address, or a plain substring (case-insensitive).
public enum UrlPatterns {
    public static func matches(_ pattern: String, _ url: String) -> Bool {
        let p = pattern.trimmingCharacters(in: .whitespacesAndNewlines)
        if p.isEmpty { return false }
        if !p.contains("*") && !p.contains("?") { return url.range(of: p, options: .caseInsensitive) != nil }
        let regex = "^" + NSRegularExpression.escapedPattern(for: p)
            .replacingOccurrences(of: "\\*", with: ".*").replacingOccurrences(of: "\\?", with: ".") + "$"
        guard let re = try? NSRegularExpression(pattern: regex, options: [.caseInsensitive, .dotMatchesLineSeparators]) else { return false }
        return re.firstMatch(in: url, range: NSRange(url.startIndex..., in: url)) != nil
    }

    public static func any(_ patterns: [String], _ url: String) -> Bool { patterns.contains { matches($0, url) } }

    /// One pattern per line or separated by commas/semicolons.
    public static func parseList(_ text: String?) -> [String] {
        guard let text else { return [] }
        return grabberSplit(text, "\n\r,;")
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty }
    }
}

/// Splits on any of the given characters, comparing Unicode scalars (so "\r\n" counts as two separators), dropping
/// empty parts.
func grabberSplit(_ text: String, _ separators: String) -> [String] {
    let set = Set(separators.unicodeScalars)
    var parts: [String] = []
    var current = String.UnicodeScalarView()
    for s in text.unicodeScalars {
        if set.contains(s) {
            if !current.isEmpty { parts.append(String(current)); current = String.UnicodeScalarView() }
        } else {
            current.append(s)
        }
    }
    if !current.isEmpty { parts.append(String(current)) }
    return parts
}
