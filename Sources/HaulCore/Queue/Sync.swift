import Foundation

/// What a synchronization check decided (Windows `SyncVerdict`; named differently because HaulApp has its own).
public enum SyncCheckVerdict: String, Codable, Sendable {
    /// Same version as the downloaded one.
    case unchanged
    /// A newer version (or the local file is missing): download it again.
    case changed
    /// The server gives nothing to compare (no ETag, no Last-Modified, no size).
    case unknown
    /// The server couldn't be asked (offline, HTTP error, a web page instead of the file…).
    case failed
}

/// What the app remembers about a downloaded file kept up to date (the parts of its download item the check needs).
public struct SyncState: Equatable, Sendable {
    public var fileName: String?
    public var etag: String?
    public var lastModified: String?
    public var size: Int64?
    /// The item's own check interval in minutes; nil/0 = Settings › Synchronization decides.
    public var intervalMinutes: Int?
    public var lastChecked: Date?
    public var finished: Date?
    public var added: Date

    public init(fileName: String? = nil, etag: String? = nil, lastModified: String? = nil, size: Int64? = nil,
                intervalMinutes: Int? = nil, lastChecked: Date? = nil, finished: Date? = nil, added: Date = Date()) {
        self.fileName = fileName
        self.etag = etag
        self.lastModified = lastModified
        self.size = size
        self.intervalMinutes = intervalMinutes
        self.lastChecked = lastChecked
        self.finished = finished
        self.added = added
    }

    /// The time checks are counted from: the last check, else when it finished, else when it was added.
    public var since: Date { lastChecked ?? finished ?? added }
}

/// What the server says about the file now (from the first-byte probe; `RemoteInfo` has the same fields).
public struct SyncRemote: Equatable, Sendable {
    public var etag: String?
    public var lastModified: String?
    public var size: Int64?
    public var mimeType: String?

    public init(etag: String? = nil, lastModified: String? = nil, size: Int64? = nil, mimeType: String? = nil) {
        self.etag = etag
        self.lastModified = lastModified
        self.size = size
        self.mimeType = mimeType
    }

    public init(_ info: RemoteInfo) {
        self.init(etag: info.etag, lastModified: info.lastModified, size: info.size, mimeType: info.mimeType)
    }
}

/// The synchronization queue's settings (IDM's "periodic synchronization"): files marked "Keep this file up to date"
/// are checked on the server from time to time and downloaded again when they changed.
public struct SyncSettings: Codable, Equatable, Sendable {
    /// Master switch: off = no checks at all (items keep their "keep up to date" mark).
    public var enabled: Bool
    /// Minutes between checks for items without their own interval (default: once a day).
    public var intervalMinutes: Int
    /// true = items without their own interval are checked at `schedule`'s start times instead.
    public var useSchedule: Bool
    /// Check times when `useSchedule` is on (only startTime and days are used).
    public var schedule: QueueTiming
    /// Keep the previous version as "name (previous).ext" when a changed file replaces it.
    public var keepBackup: Bool

    public init(enabled: Bool = true, intervalMinutes: Int = 24 * 60, useSchedule: Bool = false,
                schedule: QueueTiming = QueueTiming(enabled: true, startTime: TimeOfDay(hour: 3)), keepBackup: Bool = false) {
        self.enabled = enabled
        self.intervalMinutes = intervalMinutes
        self.useSchedule = useSchedule
        self.schedule = schedule
        self.keepBackup = keepBackup
    }

    /// Choices offered in the UI (minutes).
    public static let intervalChoices: [(label: String, minutes: Int)] = [
        ("Every 15 minutes", 15), ("Every 30 minutes", 30), ("Every hour", 60), ("Every 3 hours", 180), ("Every 6 hours", 360),
        ("Every 12 hours", 720), ("Every day", 1440), ("Every 2 days", 2880), ("Every week", 10080), ("Every 30 days", 43200),
    ]
}

/// The synchronization queue's decisions (port of the pure parts of the Windows `SyncManager`): has the file changed
/// on the server (ETag, else Last-Modified, else size), and when is the next check due. The app does the probing,
/// the timer and the re-download.
public enum SyncRules {
    /// Is the server's file a different version from the one downloaded? Returns the verdict and a line for the UI.
    public static func compare(_ item: SyncState, _ remote: SyncRemote, fileExists: Bool = true) -> (verdict: SyncCheckVerdict, result: String) {
        let ext = FileNames.pathExtension(item.fileName ?? "").lowercased()
        if remote.mimeType?.lowercased() == "text/html" && ext != ".html" && ext != ".htm" {
            return (.failed, "Check failed: the server sent a web page instead of the file (the link may have expired or need a login).")
        }
        if !fileExists { return (.changed, "The file is no longer on this Mac; downloading it again") }

        if let mine = item.etag, let theirs = remote.etag {
            return tag(mine) == tag(theirs) ? (.unchanged, "Up to date") : (.changed, "Changed on the server")
        }
        if let myDate = item.lastModified, let theirDate = remote.lastModified {
            let same: Bool
            if let a = httpDate(myDate), let b = httpDate(theirDate) { same = a == b }
            else { same = myDate.trimmingCharacters(in: .whitespaces) == theirDate.trimmingCharacters(in: .whitespaces) }
            return same ? (.unchanged, "Up to date") : (.changed, "Changed on the server")
        }
        if let mySize = item.size, let theirSize = remote.size, mySize != theirSize {
            return (.changed, "Changed on the server (different size)")
        }
        if item.etag == nil && item.lastModified == nil && (remote.etag != nil || remote.lastModified != nil) {
            return (.unchanged, "Up to date (remembering the server's version from now on)")
        }
        if item.size != nil && remote.size != nil {
            return (.unchanged, "Same size. This server doesn't say when the file changes, so only size changes are noticed.")
        }
        return (.unknown, "Can't tell: this server sends no date, tag or size for the file.")
    }

    /// True when the item should be checked at `now` (by its own interval, Settings' interval, or the schedule).
    public static func isDue(_ item: SyncState, settings: SyncSettings, now: Date, calendar: Calendar = .current) -> Bool {
        let since = item.since
        if let own = item.intervalMinutes, own > 0 { return now.timeIntervalSince(since) >= Double(own) * 60 }
        if settings.useSchedule {
            guard let last = QueueTimer.lastOccurrence(settings.schedule, now: now, calendar: calendar) else { return false }
            return last > since
        }
        return now.timeIntervalSince(since) >= Double(max(1, settings.intervalMinutes)) * 60
    }

    /// When the item will be checked next (for the list and Properties); nil when sync is off or `keepsInSync` is false.
    public static func nextCheck(_ item: SyncState, keepsInSync: Bool = true, settings: SyncSettings, now: Date,
                                 calendar: Calendar = .current) -> Date? {
        guard keepsInSync, settings.enabled else { return nil }
        let since = item.since
        if let own = item.intervalMinutes, own > 0 { return since.addingTimeInterval(Double(own) * 60) }
        if !settings.useSchedule { return since.addingTimeInterval(Double(max(1, settings.intervalMinutes)) * 60) }
        if let last = QueueTimer.lastOccurrence(settings.schedule, now: now, calendar: calendar), last > since { return now }   // missed: next tick
        return QueueTimer.next(settings.schedule.startTime, settings.schedule, after: now, calendar: calendar)
    }

    static func tag(_ etag: String) -> String {
        let t = etag.trimmingCharacters(in: .whitespaces)
        return t.hasPrefix("W/") ? String(t.dropFirst(2)) : t
    }

    /// An HTTP date (RFC 1123, RFC 850, asctime) or ISO 8601; nil when it isn't one.
    static func httpDate(_ text: String) -> Date? {
        let t = text.trimmingCharacters(in: .whitespaces)
        for format in ["EEE, dd MMM yyyy HH:mm:ss zzz", "EEEE, dd-MMM-yy HH:mm:ss zzz", "EEE MMM d HH:mm:ss yyyy", "dd MMM yyyy HH:mm:ss zzz"] {
            let f = DateFormatter()
            f.locale = Locale(identifier: "en_US_POSIX")
            f.timeZone = TimeZone(identifier: "UTC")
            f.dateFormat = format
            if let d = f.date(from: t) { return d }
        }
        return ISO8601DateFormatter().date(from: t)
    }
}
