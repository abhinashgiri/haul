import Foundation

/// Links Haul leaves alone (IDM's "don't catch" rules). Applied to copied links and browser downloads.
public struct SkipRules: Codable, Equatable, Sendable {
    /// Files smaller than this (KB) are left to the browser; 0 = no minimum.
    public var minSizeKB: Int
    /// Extensions (without the dot) never caught, e.g. "jpg", "gif".
    public var extensions: [String]
    /// Sites never caught; "example.com" also covers its subdomains.
    public var siteExceptions: [String]

    public init(minSizeKB: Int = 0, extensions: [String] = [], siteExceptions: [String] = []) {
        self.minSizeKB = minSizeKB
        self.extensions = extensions
        self.siteExceptions = siteExceptions
    }
}

/// Which links Haul can download and which copied links it offers (port of the Windows `LinkDetection` and
/// `VideoSites`; same rules as the Mac's ClipboardWatcher). Pure: no network.
public enum LinkDetection {
    /// File extensions worth offering when a link to them is copied.
    public static let downloadableExtensions: Set<String> = [
        "mp4", "mkv", "webm", "mov", "avi", "m4v", "mp3", "m4a", "flac", "wav", "ogg", "opus",
        "pdf", "epub", "zip", "rar", "7z", "tar", "gz", "tgz", "bz2", "xz", "zst", "iso",
        "dmg", "pkg", "exe", "msi", "deb", "rpm", "apk", "ipa", "bin", "img", "torrent",
    ]

    /// Sites whose pages are videos (yt-dlp), not files.
    public static let videoHosts = [
        "youtube.com", "youtu.be", "vimeo.com", "dailymotion.com", "twitch.tv", "x.com", "twitter.com",
        "instagram.com", "facebook.com", "fb.watch", "tiktok.com", "reddit.com", "soundcloud.com",
        "bilibili.com", "bandcamp.com", "ted.com", "streamable.com", "rumble.com",
    ]

    /// What to tell people when a link has a scheme Haul can't download.
    public static let unsupportedMessage = "Haul can download http://, https://, ftp:// and ftps:// links."

    /// True for http and https links.
    public static func isHTTP(_ url: URL) -> Bool { ["http", "https"].contains(url.scheme?.lowercased() ?? "") }
    /// True for ftp:// and ftps:// links.
    public static func isFTP(_ url: URL) -> Bool { ["ftp", "ftps"].contains(url.scheme?.lowercased() ?? "") }
    /// True for links the engine can download: http, https, ftp and ftps.
    public static func isSupported(_ url: URL) -> Bool { isHTTP(url) || isFTP(url) }

    /// The text as a link Haul can download (http, https, ftp, ftps) when it is exactly one link (surrounding
    /// spaces allowed), else nil. `allowSpaces`: for links that arrive already separated (haul:// parameters,
    /// lists), where "a b.zip" means "a%20b.zip". The result is normalised (see `WebLink`).
    public static func asWebLink(_ text: String?, allowSpaces: Bool = false) -> URL? {
        guard let t = text?.trimmingCharacters(in: .whitespacesAndNewlines), !t.isEmpty else { return nil }
        if !allowSpaces && t.unicodeScalars.contains(where: { CharacterSet.whitespacesAndNewlines.contains($0) }) { return nil }
        guard let url = WebLink.parse(t), isSupported(url) else { return nil }
        return WebLink.host(url).isEmpty ? nil : url
    }

    /// Extension of the link's last path part, lower case without the dot ("" if none).
    public static func fileExtension(_ url: URL) -> String {
        let last = WebLink.path(url).split(separator: "/", omittingEmptySubsequences: false).last.map(String.init) ?? ""
        guard let dot = last.lastIndex(of: "."), last.index(after: dot) != last.endIndex else { return "" }
        return WebLink.unescape(String(last[last.index(after: dot)...])).lowercased()
    }

    /// An ftp(s) link that names a file (not a folder listing ending in "/").
    static func isFTPFile(_ url: URL) -> Bool {
        guard isFTP(url) else { return false }
        return !(WebLink.path(url).split(separator: "/", omittingEmptySubsequences: false).last ?? "").isEmpty
    }

    /// The copied text as a link worth offering (a downloadable file type, a video page, or an ftp file), or nil.
    /// Skip rules (extensions, sites) are applied when given.
    public static func downloadableLink(_ text: String?, skip: SkipRules? = nil) -> URL? {
        guard let url = asWebLink(text) else { return nil }
        if let skip, isSkipped(url, skip: skip) { return nil }
        return downloadableExtensions.contains(fileExtension(url)) || isVideoPage(url) || isFTPFile(url) ? url : nil
    }

    /// True when the skip rules say to leave this link alone (site exception or skipped extension). `fileName`, when
    /// given, decides the extension instead of the link.
    public static func isSkipped(_ url: URL, skip: SkipRules, fileName: String? = nil) -> Bool {
        if hostMatches(WebLink.host(url), sites: skip.siteExceptions) { return true }
        let ext = fileName.map { FileNames.pathExtension($0).drop(while: { $0 == "." }).lowercased() } ?? fileExtension(url)
        guard !ext.isEmpty else { return false }
        return skip.extensions.contains { e in
            e.trimmingCharacters(in: .whitespaces).drop(while: { $0 == "." }).lowercased() == ext
        }
    }

    /// True when a known size is under the minimum.
    public static func isTooSmall(_ size: Int64?, skip: SkipRules) -> Bool {
        guard skip.minSizeKB > 0, let s = size, s >= 0 else { return false }
        return s < Int64(skip.minSizeKB) * 1000
    }

    // MARK: Video sites

    /// Only http(s) pages on the listed sites; ftp:// links are always files.
    public static func isVideoPage(_ url: URL) -> Bool { isHTTP(url) && hostMatches(WebLink.host(url), sites: videoHosts) }

    /// Playlists and whole channels (the Add dialog lists their videos).
    public static func isPlaylist(_ url: URL) -> Bool {
        guard isVideoPage(url) else { return false }
        let query = WebLink.query(url), path = WebLink.path(url).lowercased()
        if path.hasPrefix("/playlist") { return true }
        if query.contains("list=") && !query.contains("v=") { return true }
        return path.hasPrefix("/@") || path.hasPrefix("/channel/") || path.hasPrefix("/c/")
    }

    /// "example.com" matches example.com and any subdomain of it ("*.example.com" and ".example.com" too).
    public static func hostMatches(_ host: String, sites: [String]) -> Bool {
        var h = host.lowercased()
        while h.hasSuffix(".") { h.removeLast() }
        for raw in sites {
            var site = Substring(raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased())
            while site.hasPrefix("*") { site = site.dropFirst() }
            while site.hasPrefix(".") { site = site.dropFirst() }
            while site.hasSuffix(".") { site = site.dropLast() }
            if site.isEmpty { continue }
            if h == site || h.hasSuffix("." + site) { return true }
        }
        return false
    }
}

/// A link handed to Haul from outside: the browser extension, a haul:// link, the command line.
public struct IncomingLink: Equatable, Sendable {
    public var url: String
    public var filename: String?
    public var referrer: String?
    public var cookies: String?
    public var userAgent: String?
    public var pageTitle: String?
    public var direct: Bool

    public init(url: String, filename: String? = nil, referrer: String? = nil, cookies: String? = nil,
                userAgent: String? = nil, pageTitle: String? = nil, direct: Bool = false) {
        self.url = url
        self.filename = filename
        self.referrer = referrer
        self.cookies = cookies
        self.userAgent = userAgent
        self.pageTitle = pageTitle
        self.direct = direct
    }
}

/// haul://add?url=… links (bookmarklets, other apps, a second Haul launch).
public enum HaulURL {
    /// Reads `haul://add?url=<link>[&filename=…&referrer=…&title=…]` (also `haul:add?url=…` and `haul://add/?url=…`).
    /// Nil unless it holds an http(s)/ftp(s) link.
    public static func parse(_ text: String?) -> IncomingLink? {
        guard let t = text?.trimmingCharacters(in: .whitespacesAndNewlines), !t.isEmpty,
              t.lowercased().hasPrefix("haul:") else { return nil }
        let rest = t.dropFirst(5).drop(while: { $0 == "/" })
        guard let q = rest.firstIndex(of: "?") else { return nil }
        var action = rest[..<q]
        while action.hasSuffix("/") { action = action.dropLast() }
        guard action.lowercased() == "add" else { return nil }
        let query = parseQuery(String(rest[rest.index(after: q)...]))
        guard let link = query["url"], let url = LinkDetection.asWebLink(link, allowSpaces: true) else { return nil }
        return IncomingLink(url: url.absoluteString, filename: query["filename"], referrer: query["referrer"], pageTitle: query["title"])
    }

    /// Builds a haul://add link (for tests and "copy as haul link").
    public static func build(_ url: String) -> String { "haul://add?url=" + WebLink.escapeDataString(url) }

    /// Keys are lower case; the first value of a key wins.
    static func parseQuery(_ query: String) -> [String: String] {
        var result: [String: String] = [:]
        for part in query.split(separator: "&", omittingEmptySubsequences: true) {
            let eq = part.firstIndex(of: "=")
            let key = decode(String(eq.map { part[..<$0] } ?? part)).lowercased()
            let value = eq.map { decode(String(part[part.index(after: $0)...])) } ?? ""
            if result[key] == nil { result[key] = value }
        }
        return result
    }

    static func decode(_ s: String) -> String { WebLink.unescape(s.replacingOccurrences(of: "+", with: " ")) }
}

/// One entry of a page's "Download all links" pick list (see `PageLinks`).
public enum PageLinks {
    /// Downloadable links in page order without duplicates (fragments dropped), each with the page as referrer and
    /// only its own cookies: `cookiesFor` gives the page's cookies to links on the page's own site and nil to others.
    /// Texts are trimmed to 120 characters. Returns the entries, the texts by link, and how many links were skipped.
    public static func entries(_ links: [(url: String?, text: String?)], referrer: String?,
                               cookiesFor: ((String) -> String?)? = nil, userAgent: String? = nil)
        -> (entries: [LinkEntry], texts: [String: String], skipped: Int) {
        let page = LinkDetection.asWebLink(referrer)?.absoluteString
        var ua: String? = nil
        if let u = userAgent, !u.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
           !u.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) {
            ua = u.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        var entries: [LinkEntry] = []
        var texts: [String: String] = [:]
        var seen = Set<String>()
        var skipped = 0
        for (raw, text) in links {
            guard let url = LinkDetection.asWebLink(raw?.trimmingCharacters(in: .whitespacesAndNewlines), allowSpaces: true) else {
                skipped += 1
                continue
            }
            let clean = WebLink.withoutFragment(url).absoluteString
            guard seen.insert(clean).inserted else { continue }
            var cookies = cookiesFor?(clean)
            if let c = cookies, c.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) { cookies = nil }
            entries.append(LinkEntry(url: clean, referrer: page, userAgent: ua, cookies: cookies))
            if let t = text?.trimmingCharacters(in: .whitespacesAndNewlines), !t.isEmpty {
                texts[clean] = t.count > 120 ? String(t.prefix(117)) + "…" : t
            }
        }
        return (entries, texts, skipped)
    }

    /// The bridge's cookie rule (Windows `BridgeLinksRequest.CookiesFor`): the page's cookies go only to links with
    /// the page's scheme and host.
    public static func sameOriginCookies(page: String?, cookies: String?) -> (String) -> String? {
        let origin = LinkDetection.asWebLink(page).map(Self.origin)
        return { link in
            guard let origin, let cookies, let url = LinkDetection.asWebLink(link, allowSpaces: true) else { return nil }
            return Self.origin(url) == origin ? cookies : nil
        }
    }

    static func origin(_ url: URL) -> String { "\(url.scheme?.lowercased() ?? "")://\(WebLink.host(url))" }
}
