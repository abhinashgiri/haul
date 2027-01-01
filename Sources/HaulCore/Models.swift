import Foundation

/// What the server told us about a file before downloading it.
public struct RemoteInfo: Codable, Sendable {
    public var originalURL: URL
    public var finalURL: URL
    /// Total size in bytes, or nil when the server does not say.
    public var size: Int64?
    /// True when the server honours `Range` requests, so the file can be split and resumed.
    public var acceptsRanges: Bool
    public var etag: String?
    public var lastModified: String?
    public var suggestedFilename: String
    public var mimeType: String?
    /// Set when the server answered only under this user agent, not the one that came with the link: use it for the
    /// download too.
    public var userAgent: String?

    /// A validator safe to send in `If-Range` (weak ETags are not allowed there).
    var ifRangeValidator: String? {
        if let etag, !etag.hasPrefix("W/") { return etag }
        return lastModified
    }
}

/// A byte range of the file and how much of it has arrived.
struct Segment: Codable {
    var start: Int64
    /// Inclusive end. `Int64.max` when the total size is unknown.
    var end: Int64
    var received: Int64

    var position: Int64 { start + received }
    var isDone: Bool { position > end }
    var remaining: Int64 { end == .max ? .max : max(0, end - position + 1) }
}

/// Saved next to the partial file so a download can resume after a pause, crash or restart.
struct PersistedState: Codable {
    var version = 1
    var url: URL
    var key: String?
    var size: Int64?
    var etag: String?
    var lastModified: String?
    var segments: [Segment]
}

public struct SegmentSnapshot: Sendable, Hashable {
    public var start: Int64
    public var end: Int64
    public var received: Int64
    public var active: Bool
}

public struct DownloadProgress: Sendable {
    public var received: Int64
    public var total: Int64?
    public var bytesPerSecond: Double
    public var activeConnections: Int
    public var segments: [SegmentSnapshot]

    public var fraction: Double? {
        guard let total, total > 0 else { return nil }
        return min(1, Double(received) / Double(total))
    }

    public var eta: TimeInterval? {
        guard let total, bytesPerSecond > 1 else { return nil }
        return Double(max(0, total - received)) / bytesPerSecond
    }
}

public enum HaulError: Error, LocalizedError, Equatable {
    case notHTTP
    case badStatus(Int)
    case serverIgnoredRange
    case unexpectedRange(expected: Int64, got: String)
    case prematureEnd
    case io(String)
    case paused
    case cancelled
    case network(String)
    case tool(String)

    public var errorDescription: String? {
        switch self {
        case .notHTTP: return "Only http, https and ftp links are supported."
        case .badStatus(let code): return "The server answered with HTTP \(code) (\(HTTPURLResponse.localizedString(forStatusCode: code)))."
        case .serverIgnoredRange: return "The file changed on the server, or the server stopped accepting split downloads."
        case .unexpectedRange(let expected, let got): return "The server sent the wrong part of the file (wanted byte \(expected), got \(got))."
        case .prematureEnd: return "The connection closed before the file finished."
        case .io(let msg): return "Could not write the file: \(msg)"
        case .paused: return "Paused."
        case .cancelled: return "Cancelled."
        case .network(let msg): return msg
        case .tool(let msg): return msg
        }
    }
}
