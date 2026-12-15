import Foundation

/// An error that knows whether trying again may help. Conform other error types (e.g. the FTP client's errors) so
/// `RetryPolicy` can sort them: return nil to let the policy decide.
public protocol RetryClassifiable: Error {
    var isRetryable: Bool? { get }
}

/// Which failures are worth trying again by themselves (IDM retries queue files; port of the Windows `RetryPolicy`):
/// the network dropped, a timeout, the server was busy or had an error. Not: the file isn't there (404/410), the
/// login was refused, the disk is full, a file couldn't be written, or the link isn't something Haul can download.
public enum RetryPolicy {
    /// Should a download that failed with `error` be tried again by itself? `isFTP`: FTP status codes are permanent.
    public static func isRetryable(_ error: Error?, isFTP: Bool = false) -> Bool {
        guard let error else { return false }
        if let c = error as? RetryClassifiable, let decided = c.isRetryable { return decided }
        if let h = error as? HaulError {
            switch h {
            case .network(let message): return !isDiskFull(message)
            case .prematureEnd, .unexpectedRange: return true
            // FTP 5xx replies are permanent; for HTTP only "busy" and server errors pass.
            case .badStatus(let code): return !isFTP && isTemporaryStatus(code)
            default: return false   // io (disk), notHTTP, tool, paused, cancelled, serverIgnoredRange
            }
        }
        if error is CancellationError { return false }
        if let u = error as? URLError {
            switch u.code {
            case .timedOut, .networkConnectionLost, .notConnectedToInternet, .cannotConnectToHost, .cannotFindHost,
                 .dnsLookupFailed, .resourceUnavailable, .internationalRoamingOff, .callIsActive, .dataNotAllowed,
                 .secureConnectionFailed, .cannotLoadFromNetwork, .backgroundSessionWasDisconnected, .badServerResponse,
                 .zeroByteResource, .cannotParseResponse:
                return true
            default:
                return false
            }
        }
        if let p = error as? POSIXError {
            return [.ECONNRESET, .ECONNREFUSED, .ECONNABORTED, .ETIMEDOUT, .ENETDOWN, .ENETUNREACH, .ENETRESET,
                    .EHOSTUNREACH, .EHOSTDOWN, .EPIPE, .ENOTCONN].contains(p.code)
        }
        let ns = error as NSError
        if ns.domain == NSURLErrorDomain { return isRetryable(URLError(URLError.Code(rawValue: ns.code)), isFTP: isFTP) }
        if ns.domain == NSPOSIXErrorDomain, let code = POSIXErrorCode(rawValue: Int32(ns.code)) {
            return isRetryable(POSIXError(code), isFTP: isFTP)
        }
        return false
    }

    /// An FTP reply code: 4xx is temporary (421 "too many users", 425/426 connection problems), 5xx is permanent.
    public static func isTemporaryFTPReply(_ code: Int) -> Bool { (400...499).contains(code) }

    /// 408 timeout, 425/429 too early/too many, 500–599 server errors except "not implemented" and "version not supported".
    public static func isTemporaryStatus(_ code: Int) -> Bool {
        code == 408 || code == 425 || code == 429 || ((500...599).contains(code) && code != 501 && code != 505)
    }

    /// The disk filled up while writing (ENOSPC / "No space left on device"): trying again won't help.
    static func isDiskFull(_ message: String) -> Bool {
        let m = message.lowercased()
        return m.contains("no space left") || m.contains("disk is full") || m.contains("enospc")
    }

    /// "25 s", "2 min 5 s", "1 h 30 min".
    public static func wait(_ seconds: TimeInterval) -> String {
        let s = max(0, Int64(seconds.rounded(.up)))
        if s < 60 { return "\(s) s" }
        if s < 3600 { return s % 60 == 0 ? "\(s / 60) min" : "\(s / 60) min \(s % 60) s" }
        return "\(s / 3600) h \(s % 3600 / 60) min"
    }
}
