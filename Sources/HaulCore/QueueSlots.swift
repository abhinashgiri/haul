import Foundation

/// Decides which waiting downloads may start now (IDM-style named queues). Pure logic, no clocks or UI.
///
/// Rules (same as Haul for Windows' `DownloadStore.Pump`):
/// - A queue whose own limit is 0 shares the global "files at a time" with every other such queue
///   (the main queue normally does).
/// - A queue with its own limit (> 0) has its own slots, independent of the global setting.
/// - Max connections per server: a file download doesn't start while its server's connections are all in use
///   (every download needs at least one); it starts when one from that server ends.
/// - Candidates are considered in the order given (queue order); one that can't start doesn't block the others.
public enum QueueSlots {
    public struct Candidate: Sendable, Equatable {
        public var id: UUID
        public var queueID: String
        /// Lower-cased host for file downloads (the per-server cap applies); nil for videos.
        public var host: String?
        public init(id: UUID, queueID: String, host: String?) {
            self.id = id
            self.queueID = queueID
            self.host = host
        }
    }

    public struct Running: Sendable, Equatable {
        public var queueID: String
        public var host: String?
        public init(queueID: String, host: String?) {
            self.queueID = queueID
            self.host = host
        }
    }

    /// - Parameters:
    ///   - candidates: waiting downloads in start order.
    ///   - running: downloads running now.
    ///   - globalLimit: Settings › files at a time (shared by queues without their own limit).
    ///   - queueLimit: a queue's own limit; 0 = shares the global one.
    ///   - perServerCap: Settings › max connections per server; 0 = no cap.
    ///   - connectionsInUse: open connections to a host right now (from the engine's ConnectionGate).
    /// - Returns: the ids to start, in order.
    public static func pick(candidates: [Candidate], running: [Running], globalLimit: Int,
                            queueLimit: (String) -> Int, perServerCap: Int = 0,
                            connectionsInUse: (String) -> Int = { _ in 0 }) -> [UUID] {
        var shared = max(1, globalLimit) - running.filter { queueLimit($0.queueID) <= 0 }.count
        var perQueue: [String: Int] = [:]
        var perHost: [String: Int] = [:]
        for r in running {
            perQueue[r.queueID, default: 0] += 1
            if let h = r.host { perHost[h, default: 0] += 1 }
        }
        var picked: [UUID] = []
        for c in candidates {
            let own = queueLimit(c.queueID)
            if own > 0 ? perQueue[c.queueID, default: 0] >= own : shared <= 0 { continue }
            if perServerCap > 0, let h = c.host, max(perHost[h, default: 0], connectionsInUse(h)) >= perServerCap { continue }
            picked.append(c.id)
            if own <= 0 { shared -= 1 }
            perQueue[c.queueID, default: 0] += 1
            if let h = c.host { perHost[h, default: 0] += 1 }
        }
        return picked
    }
}
