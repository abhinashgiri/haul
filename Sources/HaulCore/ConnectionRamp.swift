import Foundation

/// The adaptive connection count's decisions (AGENTS.md §5), without clocks, sockets or queues so they can be tested
/// with simulated time and byte counts. Times are seconds on any monotonic clock. Not thread-safe: the engine calls
/// it on its serial queue. Same logic as the Windows engine's `ConnectionRamp`.
///
/// Doubles the connection count while each doubling makes the download at least 15% faster; goes back to the previous
/// count when it doesn't and holds there (10 s, doubling up to 120 s) before trying again. A level is measured only
/// once all its connections receive data (or 3 s after it was set), for at least 1 s. A doubling that looks useless is
/// measured once more before going back, so one stalled second (a busy machine, a server hiccup) can't pin the
/// download at a low count; a server that really doesn't give more fails both windows.
struct ConnectionRamp {
    static let gain = 1.15
    static let settleSeconds = 0.25
    static let maxWaitForFirstBytes = 3.0
    static let measureSeconds = 1.0
    static let firstHoldSeconds = 10.0
    static let maxHoldSeconds = 120.0

    /// Connections wanted right now (the engine may have fewer when a per-server cap is full).
    private(set) var level = 1
    /// Ceiling, lowered when the server pushes back.
    var maxLevel = 1
    /// The count that worked best so far (remembered per site).
    private(set) var learned = 1

    private var levelSetAt = 0.0
    private var readyAt = 0.0
    private var window: (time: Double, bytes: Int64)?
    private var baseline: (level: Int, speed: Double)?
    private var firstLowSpeed: Double?
    private var holdUntil: Double?
    private var holdSeconds = ConnectionRamp.firstHoldSeconds
    private var limited = false

    init(maxLevel: Int = 1) {
        self.maxLevel = maxLevel
    }

    /// The engine now runs `level` connections (after clamping to caps); measure afresh.
    mutating func levelSet(now: Double, level: Int) {
        self.level = max(1, level)
        levelSetAt = now
        readyAt = now + Self.settleSeconds
        window = nil
        firstLowSpeed = nil
    }

    /// A speed limit held the download back: the connection count isn't what limits it.
    mutating func limitedBySpeedLimit() { limited = true }

    /// The server refused a connection while `workers` were open: never go that high again.
    mutating func serverPushedBack(now: Double, workers: Int) {
        maxLevel = max(1, workers - 1)
        learned = min(learned, maxLevel)
        level = min(level, maxLevel)
        baseline = nil
        firstLowSpeed = nil
        hold(now)
        window = nil
    }

    /// Called a few times a second with the total bytes received so far and whether every open connection has
    /// received data since it was opened. Returns the new level when it should change, else nil.
    mutating func evaluate(now: Double, received: Int64, allFlowing: Bool) -> Int? {
        if limited {
            limited = false
            window = nil
            firstLowSpeed = nil
            return nil
        }
        if let holdUntil, now < holdUntil { return nil }
        if now < readyAt { return nil }
        guard let start = window else {
            // New connections need a TCP (+TLS) round trip or more before data flows; measuring before that makes
            // a doubling look useless (seen on slow machines and high-latency links).
            if !allFlowing && now - levelSetAt < Self.maxWaitForFirstBytes { return nil }
            window = (now, received)
            return nil
        }
        let seconds = now - start.time
        if seconds < Self.measureSeconds { return nil }
        var speed = Double(received - start.bytes) / seconds
        window = nil

        if let base = baseline, level > base.level, speed < base.speed * Self.gain {
            guard let first = firstLowSpeed else {
                // Measure once more right away before deciding.
                firstLowSpeed = speed
                window = (now, received)
                return nil
            }
            speed = max(speed, first)
            firstLowSpeed = nil
            if speed < base.speed * Self.gain {
                // More connections did not help (or made it worse): go back and wait before retrying.
                learned = base.level
                baseline = nil
                hold(now)
                return base.level
            }
        }
        firstLowSpeed = nil
        holdUntil = nil
        baseline = (level, speed)
        learned = level
        return level < maxLevel ? level * 2 : nil
    }

    private mutating func hold(_ now: Double) {
        holdUntil = now + holdSeconds
        holdSeconds = min(Self.maxHoldSeconds, holdSeconds * 2)
    }
}
