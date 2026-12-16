import Combine
import Foundation
import HaulCore

/// What to do once a queue has finished (IDM's "when done"). Saved by raw value.
enum WhenDoneAction: String, Codable, CaseIterable, Identifiable {
    case nothing, quit, sleep, shutdown
    var id: String { rawValue }

    var title: String {
        switch self {
        case .nothing: return "Do nothing"
        case .quit: return "Quit Haul"
        case .sleep: return "Put the Mac to sleep"
        case .shutdown: return "Shut down the Mac"
        }
    }
}

/// Start (and optionally stop) a queue at set times: every day, on chosen weekdays, or once on one date.
struct QueueSchedule: Codable, Equatable {
    var enabled = false
    /// Minutes after local midnight (default 02:00, like the old single schedule).
    var startMinutes = 120
    /// Minutes after local midnight to stop the queue; nil = run until done.
    var stopMinutes: Int?
    /// Calendar weekdays (1 = Sunday … 7 = Saturday) it applies to; empty = every day. Ignored when `onceOn` is set.
    var days: [Int] = []
    /// Set = "Once": only on this calendar day (any time of that day; the time comes from startMinutes).
    var onceOn: Date?

    func applies(to day: Date, calendar: Calendar = .current) -> Bool {
        if let once = onceOn { return calendar.isDate(day, inSameDayAs: once) }
        return days.isEmpty || days.contains(calendar.component(.weekday, from: day))
    }

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        enabled = try c.decodeIfPresent(Bool.self, forKey: .enabled) ?? false
        startMinutes = try c.decodeIfPresent(Int.self, forKey: .startMinutes) ?? 120
        stopMinutes = try c.decodeIfPresent(Int.self, forKey: .stopMinutes)
        days = try c.decodeIfPresent([Int].self, forKey: .days) ?? []
        onceOn = try c.decodeIfPresent(Date.self, forKey: .onceOn)
    }
}

/// A named download queue. The main queue (`DownloadQueue.mainID`) always exists and can't be deleted.
struct DownloadQueue: Codable, Identifiable, Equatable {
    static let mainID = "main"

    var id: String
    var name: String
    /// Most downloads of this queue at once. 0 = shares Settings › files at a time with the other such queues.
    var maxSimultaneous = 0
    var schedule = QueueSchedule()
    var whenDone: WhenDoneAction = .nothing
    /// Automatic tries for a download that failed for a reason that may pass (network, timeouts, server busy); 0 = never.
    var retryCount = 5
    /// Seconds between those tries.
    var retryDelaySeconds = 30

    var isMain: Bool { id == Self.mainID }

    init(id: String = UUID().uuidString, name: String) {
        self.id = id
        self.name = name
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(String.self, forKey: .id)
        name = try c.decodeIfPresent(String.self, forKey: .name) ?? "Queue"
        maxSimultaneous = try c.decodeIfPresent(Int.self, forKey: .maxSimultaneous) ?? 0
        schedule = try c.decodeIfPresent(QueueSchedule.self, forKey: .schedule) ?? QueueSchedule()
        whenDone = (try? c.decodeIfPresent(WhenDoneAction.self, forKey: .whenDone)) ?? .nothing
        retryCount = try c.decodeIfPresent(Int.self, forKey: .retryCount) ?? 5
        retryDelaySeconds = try c.decodeIfPresent(Int.self, forKey: .retryDelaySeconds) ?? 30
    }
}

/// The list of queues, saved in UserDefaults (`Prefs.queues`, JSON). No SwiftUI here.
@MainActor
final class QueueStore: ObservableObject {
    static let shared = QueueStore()

    @Published private(set) var queues: [DownloadQueue] = []
    /// The queue whose settings sheet is open in the main window (nil = none).
    @Published var editingQueueID: String?
    /// A new queue open in the main window's editor: added to the list only when its Save is pressed.
    @Published private(set) var draft: DownloadQueue?
    /// Downloads to move into the draft queue once it's saved ("Move to Queue › New Queue…").
    private var draftMoves = Set<UUID>()

    private init(defaults: UserDefaults = .standard) {
        queues = Self.load(from: defaults)
    }

    var main: DownloadQueue { queues.first { $0.isMain } ?? DownloadQueue(id: DownloadQueue.mainID, name: "Main queue") }

    func queue(_ id: String?) -> DownloadQueue? { queues.first { $0.id == (id ?? DownloadQueue.mainID) } }

    func name(of id: String?) -> String { queue(id)?.name ?? main.name }

    @discardableResult
    func add(name: String) -> DownloadQueue {
        let q = DownloadQueue(name: uniqueName(name.trimmingCharacters(in: .whitespaces).isEmpty ? "New queue" : name))
        queues.append(q)
        save()
        return q
    }

    /// A new queue for the editor, not in the list yet (`update` adds it when the editor's Save is pressed).
    func newDraft() -> DownloadQueue { DownloadQueue(name: uniqueName("New queue")) }

    /// Opens the main window's queue editor on a new, unsaved queue; `moving` joins it once it's saved.
    func beginNewQueue(moving ids: Set<UUID> = []) {
        let q = newDraft()
        draft = q
        draftMoves = ids
        editingQueueID = q.id
    }

    /// The queue the main window's editor shows: a saved one or the draft.
    func editable(_ id: String) -> DownloadQueue? { queues.first { $0.id == id } ?? (draft?.id == id ? draft : nil) }

    func endEditing() {
        editingQueueID = nil
        draft = nil
        draftMoves = []
    }

    /// Saves an edited queue, or adds a new one (from `newDraft`/`beginNewQueue`). Returns the downloads waiting to
    /// move into a new queue.
    @discardableResult
    func update(_ queue: DownloadQueue) -> Set<UUID> {
        var q = queue
        q.name = q.name.trimmingCharacters(in: .whitespaces)
        q.maxSimultaneous = max(0, q.maxSimultaneous)
        q.retryCount = max(0, q.retryCount)
        q.retryDelaySeconds = max(1, q.retryDelaySeconds)
        var moves = Set<UUID>()
        if let i = queues.firstIndex(where: { $0.id == q.id }) {
            if q.name.isEmpty { q.name = queues[i].name }
            queues[i] = q
        } else {
            q.name = uniqueName(q.name.isEmpty ? "New queue" : q.name)
            queues.append(q)
            if draft?.id == q.id { moves = draftMoves }
        }
        if draft?.id == q.id {
            draft = nil
            draftMoves = []
        }
        save()
        return moves
    }

    /// Deletes a user queue (never the main one). The caller moves its downloads to the main queue.
    func remove(_ id: String) {
        guard id != DownloadQueue.mainID else { return }
        queues.removeAll { $0.id == id }
        save()
    }

    /// Queue list order (sidebar): main first, then the user's. Moves a user queue up or down by one.
    func move(_ id: String, by offset: Int) {
        guard let i = queues.firstIndex(where: { $0.id == id }), !queues[i].isMain else { return }
        let j = i + offset
        guard j > 0, j < queues.count else { return }
        queues.swapAt(i, j)
        save()
    }

    private func uniqueName(_ base: String) -> String {
        var name = base
        var n = 2
        while queues.contains(where: { $0.name.caseInsensitiveCompare(name) == .orderedSame }) {
            name = "\(base) \(n)"
            n += 1
        }
        return name
    }

    private func save() {
        if let data = try? JSONEncoder().encode(queues) { Prefs.d.set(data, forKey: Prefs.queues) }
    }

    /// Reads the saved queues. First run with queues: makes the main queue from the old single schedule
    /// (`scheduleEnabled`/`scheduleTime`, every day) and the old global `whenDone` ("sleep" or "nothing").
    static func load(from d: UserDefaults) -> [DownloadQueue] {
        var list: [DownloadQueue] = []
        if let data = d.data(forKey: Prefs.queues), let saved = try? JSONDecoder().decode([DownloadQueue].self, from: data) {
            list = saved
        }
        if !list.contains(where: { $0.isMain }) {
            var main = DownloadQueue(id: DownloadQueue.mainID, name: "Main queue")
            if d.data(forKey: Prefs.queues) == nil {
                main.schedule.enabled = d.bool(forKey: Prefs.scheduleEnabled)
                main.schedule.startMinutes = max(0, min(24 * 60 - 1, d.integer(forKey: Prefs.scheduleTime) / 60))
                main.whenDone = WhenDoneAction(rawValue: d.string(forKey: Prefs.whenDone) ?? "") ?? .nothing
            }
            list.insert(main, at: 0)
            if let data = try? JSONEncoder().encode(list) { d.set(data, forKey: Prefs.queues) }
        } else if let i = list.firstIndex(where: { $0.isMain }), i != 0 {
            list.insert(list.remove(at: i), at: 0)
        }
        return list
    }
}

/// Starts and stops queues at their scheduled times. Checks every 20 s. A time is acted on once, and only if Haul
/// notices it within `grace` (a Mac that slept through the start time doesn't start downloading hours later).
@MainActor
final class QueueScheduler {
    static let shared = QueueScheduler()
    private var timer: Timer?
    private var last = Date()
    let grace: TimeInterval = 10 * 60

    func start() {
        guard timer == nil else { return }
        last = Date()
        let t = Timer(timeInterval: 20, repeats: true) { _ in
            Task { @MainActor in QueueScheduler.shared.tick() }
        }
        RunLoop.main.add(t, forMode: .common)
        timer = t
    }

    func tick(now: Date = Date()) {
        defer { last = now }
        guard now > last else { return }
        var events: [(at: Date, queue: String, start: Bool)] = []
        for q in QueueStore.shared.queues where q.schedule.enabled {
            for at in Self.occurrences(q.schedule.startMinutes, q.schedule, after: last, upTo: now) { events.append((at, q.id, true)) }
            if let stop = q.schedule.stopMinutes {
                // A stop time before the start time (23:00–06:00) belongs to the night after a start day.
                let offset = stop <= q.schedule.startMinutes ? 1 : 0
                for at in Self.occurrences(stop, q.schedule, after: last, upTo: now, startDayOffset: offset) {
                    events.append((at, q.id, false))
                }
            }
        }
        for e in events.sorted(by: { $0.at < $1.at }) where now.timeIntervalSince(e.at) <= grace {
            if e.start { DownloadStore.shared.startQueue(e.queue, scheduled: true) } else { DownloadStore.shared.stopQueue(e.queue) }
        }
    }

    /// Times of day falling in (after, upTo] on days the schedule applies to (clock times, right across daylight saving).
    /// `startDayOffset` 1: the time counts on the day after a day the schedule applies to.
    static func occurrences(_ minutes: Int, _ s: QueueSchedule, after: Date, upTo: Date, startDayOffset: Int = 0,
                            calendar: Calendar = .current) -> [Date] {
        QueueTimer.occurrences(minutesAfterMidnight: minutes, after: after, upTo: upTo, startDayOffset: startDayOffset,
                               calendar: calendar) { s.applies(to: $0, calendar: calendar) }
    }

    /// When the queue next starts by its schedule (for "Starts 02:00 tomorrow"), or nil.
    static func nextStart(_ s: QueueSchedule, after now: Date = Date(), calendar: Calendar = .current) -> Date? {
        guard s.enabled else { return nil }
        return QueueTimer.next(minutesAfterMidnight: s.startMinutes, after: now, calendar: calendar) { s.applies(to: $0, calendar: calendar) }
    }

    /// "Every day at 02:00–06:00", "Mon, Wed at 02:00", "Once on 20 Dec at 02:00", or "Not scheduled".
    static func summary(_ s: QueueSchedule) -> String {
        guard s.enabled else { return "Not scheduled" }
        let time = clock(s.startMinutes) + (s.stopMinutes.map { "–" + clock($0) } ?? "")
        if let once = s.onceOn {
            return "Once on \(once.formatted(.dateTime.day().month(.abbreviated))) at \(time)"
        }
        if s.days.isEmpty || Set(s.days).count == 7 { return "Every day at \(time)" }
        let symbols = Calendar.current.shortWeekdaySymbols
        let names = s.days.sorted().compactMap { (1...7).contains($0) ? symbols[$0 - 1] : nil }
        return names.joined(separator: ", ") + " at " + time
    }

    static func clock(_ minutes: Int) -> String {
        let date = QueueTimer.time(minutesAfterMidnight: minutes, on: Date(), calendar: .current) ?? Date()
        return date.formatted(date: .omitted, time: .shortened)
    }
}
