import Foundation

/// The `Retry-After` header of a 429 or 503 answer.
enum RetryAfter {
    /// The engine never waits longer than this for one answer, whatever the server asks.
    static let longest = 120.0

    /// "120" or "Wed, 21 Oct 2026 07:28:00 GMT" -> seconds from now (0 when that time has passed), nil if missing or
    /// unreadable.
    static func seconds(_ header: String?, now: Date = Date()) -> Double? {
        guard let text = header?.trimmingCharacters(in: .whitespaces), !text.isEmpty else { return nil }
        if text.allSatisfy({ $0.isASCII && $0.isNumber }) { return Double(text) }
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.timeZone = TimeZone(identifier: "GMT")
        formatter.dateFormat = "EEE, dd MMM yyyy HH:mm:ss zzz"
        return formatter.date(from: text).map { max(0, $0.timeIntervalSince(now)) }
    }
}
