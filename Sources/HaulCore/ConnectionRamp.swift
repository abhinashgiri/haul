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
///
/// When the server refuses a connection the ceiling drops below that count. After a hold one single connection more is
/// tried: a refusal may have been a bad moment rather than a limit. Two such tries refused = it is a limit, and the
/// ceiling stays for the rest of the download.
struct ConnectionRamp {
    static let gain = 1.15
    static let settleSeconds = 0.25
    static let maxWaitForFirstBytes = 3.0
    static let measureSeconds = 1.0
    static let firstHoldSeconds = 10.0
    static let maxHoldSeconds = 120.0
    /// Tries above a lowered ceiling that may be refused before it is final.
    static let maxFailedTries = 2
    /// Refusals this close together are one event; this long after a try that worked, a new one.
    static let sameRefusalSeconds = 2.0
    static let newRefusalSeconds = 60.0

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

    /// The server refused a connection before.
    var wasPushedBack: Bool { pushedBackAt != nil }

    // After the server pushed back
    private var fullMaxLevel: Int?        // the ceiling before it was lowered
    private var tryingAbove: Int?         // the lowered ceiling, while one connection more is tried
    private var failedTries = 0
    private var tryWorkedAt: Double?
    private var pushedBackAt: Double?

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

    /// A speed limit held the download back, or the server asked to wait: the connection count isn't what limits it.
    mutating func limitedBySpeedLimit() { limited = true }

    /// The server refused a connection while `workers` were open: stay below that, at least for a while (and for
    /// `retryAfter` seconds if the server said so).
    mutating func serverPushedBack(now: Double, workers: Int, retryAfter: Double = 0) {
        if tryingAbove != nil {
            failedTries += 1
        } else if let worked = tryWorkedAt {
            failedTries = now - worked < Self.newRefusalSeconds ? failedTries + 1 : 0
        }
        tryingAbove = nil
        tryWorkedAt = nil
        if fullMaxLevel == nil { fullMaxLevel = maxLevel }
        maxLevel = max(1, workers - 1)
        learned = min(learned, maxLevel)
        level = min(level, maxLevel)
        baseline = nil
        firstLowSpeed = nil
        // Several connections refused together are one event: hold once.
        if pushedBackAt.map({ now - $0 >= Self.sameRefusalSeconds }) ?? true { hold(now) }
        pushedBackAt = now
        holdUntil = max(holdUntil ?? now, now + retryAfter)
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

        if let below = tryingAbove, level > below {
            // The server took one more: what it refused before was not a limit.
            tryingAbove = nil
            tryWorkedAt = now
            maxLevel = max(maxLevel, fullMaxLevel ?? maxLevel)
            // One more among several gives less than 15% even when it helps, so judge the speed at the next step.
            if let base = baseline, level < base.level * 2 {
                if level < maxLevel { return min(maxLevel, level * 2) }
                learned = level
                baseline = (level, speed)
                holdUntil = nil
                return nil
            }
        }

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
        if level < maxLevel { return level * 2 }
        if let full = fullMaxLevel, maxLevel < full, failedTries < Self.maxFailedTries {
            tryingAbove = level
            maxLevel = level + 1
            return maxLevel
        }
        return nil
    }

    private mutating func hold(_ now: Double) {
        holdUntil = now + holdSeconds
        holdSeconds = min(Self.maxHoldSeconds, holdSeconds * 2)
    }
}
