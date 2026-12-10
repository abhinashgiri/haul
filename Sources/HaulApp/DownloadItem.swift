import Foundation
import HaulCore

enum FileCategory: String, CaseIterable, Codable, Identifiable {
    case video, music, documents, compressed, programs, images, other
    var id: String { rawValue }

    var title: String {
        switch self {
        case .video: return "Video"
        case .music: return "Music"
        case .documents: return "Documents"
        case .compressed: return "Compressed"
        case .programs: return "Programs"
        case .images: return "Images"
        case .other: return "Other"
        }
    }

    var symbol: String {
        switch self {
        case .video: return "film"
        case .music: return "music.note"
        case .documents: return "doc.text"
        case .compressed: return "archivebox"
        case .programs: return "app.badge"
        case .images: return "photo"
        case .other: return "doc"
        }
    }

    static func forFile(named name: String) -> FileCategory {
        let ext = (name as NSString).pathExtension.lowercased()
        switch ext {
        case "mp4", "mkv", "webm", "mov", "avi", "m4v", "flv", "wmv", "ts", "3gp": return .video
        case "mp3", "m4a", "aac", "flac", "wav", "ogg", "opus", "wma", "aiff", "alac": return .music
        case "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "rtf", "epub", "pages", "numbers", "key", "csv", "odt": return .documents
        case "zip", "rar", "7z", "tar", "gz", "tgz", "bz2", "xz", "zst", "iso": return .compressed
        case "dmg", "pkg", "app", "exe", "msi", "deb", "rpm", "apk", "ipa": return .programs
        case "jpg", "jpeg", "png", "gif", "webp", "heic", "svg", "tiff", "bmp", "raw", "avif": return .images
        default: return .other
        }
    }

    /// File extensions worth offering to download when a link to them is copied.
    static let downloadableExtensions: Set<String> = [
        "mp4", "mkv", "webm", "mov", "avi", "m4v", "mp3", "m4a", "flac", "wav", "ogg", "opus",
        "pdf", "epub", "zip", "rar", "7z", "tar", "gz", "tgz", "bz2", "xz", "zst", "iso",
        "dmg", "pkg", "exe", "msi", "deb", "rpm", "apk", "ipa", "bin", "img", "torrent",
    ]
}

struct DownloadItem: Codable, Identifiable, Equatable {
    enum Kind: String, Codable { case file, media }
    enum Status: String, Codable {
        case queued, scheduled, fetching, downloading, merging, paused, completed, failed

        var isActive: Bool { self == .fetching || self == .downloading || self == .merging }
    }

    var id = UUID()
    var kind: Kind
    var url: URL
    var title: String
    var folder: URL
    /// For files: the name to save as. For media: nil until finished.
    var fileName: String?
    var savedPath: URL?
    var status: Status
    var received: Int64 = 0
    var total: Int64?
    var error: String?
    var added = Date()
    var completed: Date?
    /// Sent with every request: cookies, referrer and user agent passed on by the browser.
    var headers: [String: String] = [:]
    /// Media only: which quality to fetch (QualityOption.id, e.g. "1080p60" or "audio-mp3").
    var qualityID: String?
    var qualityLabel: String?
    var thumbnail: URL?
    /// Set in the Add dialog for this download only; nil = use Settings.
    var connectionLimit: Int?
    /// KB/s for this download only; nil = use Settings, 0 = no limit.
    var speedLimitKB: Int?

    // Live values, not saved.
    var speed: Double = 0
    var eta: TimeInterval?
    var connections = 0
    var segments: [SegmentSnapshot] = []
    var phaseNote: String?

    enum CodingKeys: String, CodingKey {
        case id, kind, url, title, folder, fileName, savedPath, status, received, total, error, added, completed,
             headers, qualityID, qualityLabel, thumbnail, connectionLimit, speedLimitKB
    }

    var category: FileCategory {
        if kind == .media {
            if let q = qualityID, q.hasPrefix("audio") { return .music }
            return .video
        }
        return FileCategory.forFile(named: savedPath?.lastPathComponent ?? fileName ?? url.lastPathComponent)
    }

    var fraction: Double? {
        if status == .completed { return 1 }
        guard let total, total > 0 else { return nil }
        return min(1, Double(received) / Double(total))
    }

    var displayName: String { savedPath?.lastPathComponent ?? fileName ?? title }
}
