import Foundation

/// A token bucket that one or more downloads share, so their combined speed stays at a limit.
///
/// Each download keeps its own limiter for "speed limit per download" (shared by the video and
/// audio streams of one video), and the app adds one limiter shared by every running download
/// for "total speed limit". The rate can be changed while downloads run.
public final class SpeedLimiter: @unchecked Sendable {
    private let lock = NSLock()
    private var rate: Double
    private var tokens: Double = 0
    private var lastRefill = DispatchTime.now()

    /// `bytesPerSecond` 0 or less means no limit.
    public init(bytesPerSecond: Int64 = 0) {
        rate = Double(max(0, bytesPerSecond))
    }

    /// Bytes per second; 0 = no limit. Safe to change at any time.
    public var bytesPerSecond: Int64 {
        get { lock.lock(); defer { lock.unlock() }; return Int64(rate) }
        set {
            lock.lock(); defer { lock.unlock() }
            rate = Double(max(0, newValue))
            tokens = min(tokens, rate / 4)
            if rate == 0 { tokens = 0 }
        }
    }

    /// Records `count` bytes that just arrived and returns how long the caller should pause
    /// before reading more (0 when it is within the limit).
    public func consume(_ count: Int64) -> TimeInterval {
        lock.lock(); defer { lock.unlock() }
        let now = DispatchTime.now()
        let elapsed = Double(now.uptimeNanoseconds - lastRefill.uptimeNanoseconds) / 1e9
        lastRefill = now
        guard rate > 0 else { return 0 }
        // Refill, allowing at most a quarter second of burst, then spend what just arrived.
        tokens = min(rate / 4, tokens + elapsed * rate) - Double(count)
        return tokens < 0 ? -tokens / rate : 0
    }
}

/// Caps how many connections Haul opens to one server at once, across all downloads
/// ("max connections per server"). Every download may always keep one connection, so a
/// download never stalls completely because others hold the server's connections.
public final class ConnectionGate: @unchecked Sendable {
    public static let shared = ConnectionGate()

    private let lock = NSLock()
    private var limit = 0
    private var open: [String: Int] = [:]

    public init(maxPerHost: Int = 0) { limit = max(0, maxPerHost) }

    /// Most connections to one host; 0 = no limit. Lowering it does not close connections
    /// already open, it only stops new ones until the count is below the limit.
    public var maxPerHost: Int {
        get { lock.lock(); defer { lock.unlock() }; return limit }
        set { lock.lock(); defer { lock.unlock() }; limit = max(0, newValue) }
    }

    /// Connections open to `host` right now.
    public func inUse(host: String?) -> Int {
        guard let host = host?.lowercased() else { return 0 }
        lock.lock(); defer { lock.unlock() }
        return open[host] ?? 0
    }

    /// Takes one connection slot. With `force` it is taken even over the limit (a download's
    /// first connection).
    func acquire(host: String?, force: Bool) -> Bool {
        guard let host = host?.lowercased() else { return true }
        lock.lock(); defer { lock.unlock() }
        let count = open[host] ?? 0
        if !force, limit > 0, count >= limit { return false }
        open[host] = count + 1
        return true
    }

    func release(host: String?) {
        guard let host = host?.lowercased() else { return }
        lock.lock(); defer { lock.unlock() }
        let count = (open[host] ?? 0) - 1
        open[host] = count > 0 ? count : nil
    }
}
