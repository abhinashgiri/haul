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

/// "Keep this file up to date" (IDM's synchronization queue): options and what the last check found.
struct SyncInfo: Codable, Equatable {
    var enabled = true
    /// Minutes between checks; nil = Settings › Synchronization.
    var intervalMinutes: Int?
    /// Keep the previous version as "name (previous).ext"; nil = Settings.
    var keepBackup: Bool?
    var lastChecked: Date?
    /// When a changed version was last downloaded.
    var lastChanged: Date?
    /// What the last check found, in words ("Up to date", "Changed on the server", "Check failed: …").
    var lastResult: String?
    var lastCheckFailed: Bool?
}

/// Why a download will replace an existing file when it completes.
enum ReplaceMode: String, Codable {
    /// "Redownload", or "Overwrite" when the file already existed.
    case overwrite
    /// The synchronization check found a newer version on the server.
    case syncUpdate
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
    /// Which queue it belongs to; nil = the main queue (lists saved before queues existed).
    var queueID: String?
    /// Files: the server's validators for the downloaded version (synchronization compares them).
    var etag: String?
    var lastModified: String?
    /// Nil = not kept up to date.
    var sync: SyncInfo?
    /// Set while a new version downloads to replace the existing file (in one step, when complete).
    var replace: ReplaceMode?
    /// Automatic tries used since the last success or user action.
    var retryCount: Int?
    /// A failed download that will be tried again by itself at this time.
    var retryAt: Date?

    // Live values, not saved.
    var speed: Double = 0
    var eta: TimeInterval?
    var connections = 0
    var segments: [SegmentSnapshot] = []
    var phaseNote: String?

    enum CodingKeys: String, CodingKey {
        case id, kind, url, title, folder, fileName, savedPath, status, received, total, error, added, completed,
             headers, qualityID, qualityLabel, thumbnail, connectionLimit, speedLimitKB,
             queueID, etag, lastModified, sync, replace, retryCount, retryAt
    }

    var queueKey: String { queueID ?? DownloadQueue.mainID }
    var keepsInSync: Bool { sync?.enabled == true }
    var waitingToRetry: Bool { status == .failed && retryAt != nil }
    /// Lower-cased host of the link.
    var host: String? { url.host?.lowercased() }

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
