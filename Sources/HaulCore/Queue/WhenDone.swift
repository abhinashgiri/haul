import Foundation

/// What one download is doing, as far as a queue's "when done" is concerned.
public struct WhenDoneActivity: Equatable, Sendable {
    public var queueID: String
    /// Has a running job (downloading, looking up, joining…).
    public var running: Bool
    /// Waiting to start (queued, or held by the download quota) or failed and waiting to be tried again.
    public var waiting: Bool
    /// A new version of a file kept up to date: never holds back (or counts towards) a queue's "when done".
    public var isSyncUpdate: Bool

    public init(queueID: String, running: Bool, waiting: Bool, isSyncUpdate: Bool = false) {
        self.queueID = queueID
        self.running = running
        self.waiting = waiting
        self.isSyncUpdate = isSyncUpdate
    }

    public var isBusy: Bool { !isSyncUpdate && (running || waiting) }
}

/// When a queue's "when done" (quit, sleep, shut down) runs. A queue that finished something (completed, or failed for
/// good) and then has nothing running or waiting is done; its action runs only once **nothing anywhere** is running,
/// queued or waiting to retry (Haul's old rule: never sleep while another queue or a manual download still works).
/// A queue that went idle because the user paused or stopped its downloads forgets. Sync updates are ignored.
public struct WhenDoneTracker: Sendable {
    /// Queues that finished something and still have work.
    public private(set) var finishedSomething = Set<String>()
    /// Queues that are done and wait for everything else to be idle.
    public private(set) var done = Set<String>()

    public init() {}

    /// A download of `queueID` completed or failed for good.
    public mutating func completed(queue queueID: String) { finishedSomething.insert(queueID) }

    /// The user stopped or deleted the queue: its "when done" doesn't run.
    public mutating func forget(queue queueID: String) {
        finishedSomething.remove(queueID)
        done.remove(queueID)
    }

    /// Call after every change. `afterCompletion`: this change was a download finishing (or failing for good).
    /// Returns the queues whose "when done" runs now (sorted; empty unless everything is idle).
    public mutating func check(_ activity: [WhenDoneActivity], afterCompletion: Bool) -> [String] {
        let busyQueues = Set(activity.filter(\.isBusy).map(\.queueID))
        for queueID in finishedSomething where !busyQueues.contains(queueID) {
            finishedSomething.remove(queueID)
            if afterCompletion { done.insert(queueID) }
        }
        // A done queue that got new work waits for that to finish (and runs again through `finishedSomething`).
        done.subtract(busyQueues)
        guard !done.isEmpty, busyQueues.isEmpty else { return [] }
        defer { done.removeAll() }
        return done.sorted()
    }
}

/// Decodes a JSON array element by element, so one unreadable element doesn't lose the whole list.
public enum LossyArray {
    /// The readable elements and how many weren't readable; nil when the data isn't a JSON array at all.
    public static func decode<T: Decodable>(_ type: T.Type, from data: Data, decoder: JSONDecoder = JSONDecoder()) -> (items: [T], failed: Int)? {
        guard let wrapped = try? decoder.decode([Element<T>].self, from: data) else { return nil }
        return (wrapped.compactMap(\.value), wrapped.filter { $0.value == nil }.count)
    }

    private struct Element<T: Decodable>: Decodable {
        let value: T?
        init(from decoder: Decoder) throws { value = try? T(from: decoder) }
    }
}
