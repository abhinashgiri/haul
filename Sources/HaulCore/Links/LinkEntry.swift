import Foundation

/// One link in a list being imported or exported, or found by the site grabber / "Download all links". Only `url`
/// is required; the rest is used when known. `queue` is the queue's *name* (ids differ between Macs/PCs).
/// JSON keys match Haul for Windows (`url`, `name`, `folder`, `queue`, `category`, `referrer`, `userAgent`, `size`,
/// `kind`, `quality`, `title`); cookies are never written to JSON.
public struct LinkEntry: Codable, Equatable, Hashable, Sendable {
    public var url: String
    public var fileName: String?
    public var folder: String?
    public var queue: String?
    public var category: String?
    public var referrer: String?
    public var userAgent: String?
    /// Only from IDM .ef2 files, the grabber or the browser; never written to Haul's JSON (cookies are private).
    public var cookies: String?
    public var size: Int64?
    /// "video" for a video page (downloaded with yt-dlp); nil/"file" for a file.
    public var kind: String?
    /// Videos: the quality id, e.g. "1080" or "audio-mp3".
    public var quality: String?
    public var title: String?

    public init(url: String, fileName: String? = nil, folder: String? = nil, queue: String? = nil, category: String? = nil,
                referrer: String? = nil, userAgent: String? = nil, cookies: String? = nil, size: Int64? = nil,
                kind: String? = nil, quality: String? = nil, title: String? = nil) {
        self.url = url
        self.fileName = fileName
        self.folder = folder
        self.queue = queue
        self.category = category
        self.referrer = referrer
        self.userAgent = userAgent
        self.cookies = cookies
        self.size = size
        self.kind = kind
        self.quality = quality
        self.title = title
    }

    enum CodingKeys: String, CodingKey {
        case url, fileName = "name", folder, queue, category, referrer, userAgent, size, kind, quality, title
    }

    /// A missing "url" reads as "" (so one bad entry doesn't make the whole file unreadable).
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        url = (try? c.decodeIfPresent(String.self, forKey: .url)) ?? ""
        fileName = try? c.decodeIfPresent(String.self, forKey: .fileName)
        folder = try? c.decodeIfPresent(String.self, forKey: .folder)
        queue = try? c.decodeIfPresent(String.self, forKey: .queue)
        category = try? c.decodeIfPresent(String.self, forKey: .category)
        referrer = try? c.decodeIfPresent(String.self, forKey: .referrer)
        userAgent = try? c.decodeIfPresent(String.self, forKey: .userAgent)
        size = try? c.decodeIfPresent(Int64.self, forKey: .size)
        kind = try? c.decodeIfPresent(String.self, forKey: .kind)
        quality = try? c.decodeIfPresent(String.self, forKey: .quality)
        title = try? c.decodeIfPresent(String.self, forKey: .title)
        cookies = nil
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(url, forKey: .url)
        try c.encodeIfPresent(fileName, forKey: .fileName)
        try c.encodeIfPresent(folder, forKey: .folder)
        try c.encodeIfPresent(queue, forKey: .queue)
        try c.encodeIfPresent(category, forKey: .category)
        try c.encodeIfPresent(referrer, forKey: .referrer)
        try c.encodeIfPresent(userAgent, forKey: .userAgent)
        try c.encodeIfPresent(size, forKey: .size)
        try c.encodeIfPresent(kind, forKey: .kind)
        try c.encodeIfPresent(quality, forKey: .quality)
        try c.encodeIfPresent(title, forKey: .title)
    }
}
