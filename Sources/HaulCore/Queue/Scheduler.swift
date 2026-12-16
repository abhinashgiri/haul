import Foundation

/// When a queue starts and stops by itself (Settings › Schedule, per queue; IDM's scheduler). The Windows
/// `QueueSchedule` (named differently here because HaulApp has its own `QueueSchedule`).
public struct QueueTiming: Codable, Hashable, Sendable {
    public var enabled: Bool
    /// Local time to start the queue (default 02:00).
    public var startTime: TimeOfDay
    /// Local time to stop it; nil = run until done.
    public var stopTime: TimeOfDay?
    /// Days it applies to; empty = every day.
    public var days: [Weekday]

    public init(enabled: Bool = false, startTime: TimeOfDay = TimeOfDay(hour: 2), stopTime: TimeOfDay? = nil, days: [Weekday] = []) {
        self.enabled = enabled
        self.startTime = startTime
        self.stopTime = stopTime
        self.days = days
    }

    public func applies(to day: Weekday) -> Bool { days.isEmpty || days.contains(day) }
}

/// A queue start or stop the scheduler decided on.
public struct ScheduledEvent: Equatable, Sendable {
    public var at: Date
    public var queueID: String
    /// true = start the queue, false = stop it.
    public var start: Bool

    public init(at: Date, queueID: String, start: Bool) {
        self.at = at
        self.queueID = queueID
        self.start = start
    }
}

/// The scheduler's decisions (port of the Windows `QueueScheduler`, without its timer and store): the app calls
/// `tick(queues:now:)` every ~20 s and starts/stops the queues it returns. A time is acted on once, and only if it
/// is noticed within `grace` (a Mac that slept through the start time doesn't start downloading hours later).
public struct QueueTimer: Sendable {
    public var grace: TimeInterval = 10 * 60
    public var calendar: Calendar
    /// When the previous tick ran; times after it and up to now are due.
    public private(set) var last: Date

    /// `calendar` decides the local time zone (default: the Mac's current one).
    public init(now: Date = Date(), calendar: Calendar = .current) {
        self.last = now
        self.calendar = calendar
    }

    /// Every start/stop time between the previous tick and `now` on allowed days, oldest first, without those older
    /// than `grace`. `queues`: (queue id, its schedule). The clock going backwards resets without events.
    public mutating func tick(queues: [(id: String, schedule: QueueTiming)], now: Date) -> [ScheduledEvent] {
        guard now > last else { last = now; return [] }
        var events: [ScheduledEvent] = []
        for q in queues where q.schedule.enabled {
            for at in Self.occurrences(q.schedule.startTime, q.schedule, after: last, upTo: now, calendar: calendar) {
                events.append(ScheduledEvent(at: at, queueID: q.id, start: true))
            }
            if let stop = q.schedule.stopTime {
                for at in Self.occurrences(stop, q.schedule, after: last, upTo: now, calendar: calendar) {
                    events.append(ScheduledEvent(at: at, queueID: q.id, start: false))
                }
            }
        }
        last = now
        return events.sorted { $0.at < $1.at }.filter { now.timeIntervalSince($0.at) <= grace }
    }

    /// Times of day falling in (after, upTo] on allowed days.
    public static func occurrences(_ time: TimeOfDay, _ s: QueueTiming, after: Date, upTo: Date, calendar: Calendar) -> [Date] {
        var result: [Date] = []
        var day = calendar.startOfDay(for: after)
        let lastDay = calendar.startOfDay(for: upTo)
        while day <= lastDay {
            if let at = time.on(day, calendar: calendar), at > after, at <= upTo, s.applies(to: Weekday(of: day, calendar: calendar)) {
                result.append(at)
            }
            guard let next = calendar.date(byAdding: .day, value: 1, to: day) else { break }
            day = next
        }
        return result
    }

    /// `minutes` after midnight on the day of `day`, by the clock (02:00 stays 02:00 on a daylight-saving day; adding
    /// minutes to midnight would be an hour off after the change). Clamped to 00:00–23:59.
    public static func time(minutesAfterMidnight minutes: Int, on day: Date, calendar: Calendar) -> Date? {
        let m = min(max(minutes, 0), 24 * 60 - 1)
        return calendar.date(bySettingHour: m / 60, minute: m % 60, second: 0, of: day)
    }

    /// Clock times (`minutes` after midnight) in (after, upTo] on days `applies` accepts. `startDayOffset` 1: the time
    /// counts on the day after an accepted day (a stop time past midnight).
    public static func occurrences(minutesAfterMidnight minutes: Int, after: Date, upTo: Date, startDayOffset: Int = 0,
                                   calendar: Calendar, applies: (Date) -> Bool) -> [Date] {
        var result: [Date] = []
        var day = calendar.startOfDay(for: after)
        let lastDay = calendar.startOfDay(for: upTo)
        while day <= lastDay {
            if let at = time(minutesAfterMidnight: minutes, on: day, calendar: calendar), at > after, at <= upTo,
               let startDay = calendar.date(byAdding: .day, value: -startDayOffset, to: day), applies(startDay) {
                result.append(at)
            }
            guard let next = calendar.date(byAdding: .day, value: 1, to: day) else { break }
            day = next
        }
        return result
    }

    /// The first clock time (`minutes` after midnight) after `now` on a day `applies` accepts (within a week).
    public static func next(minutesAfterMidnight minutes: Int, after now: Date, calendar: Calendar, applies: (Date) -> Bool) -> Date? {
        let today = calendar.startOfDay(for: now)
        for d in 0...7 {
            guard let day = calendar.date(byAdding: .day, value: d, to: today),
                  let at = time(minutesAfterMidnight: minutes, on: day, calendar: calendar) else { continue }
            if at > now, applies(day) { return at }
        }
        return nil
    }

    /// When the queue next starts by schedule (for "Starts at 02:00 tomorrow"), or nil when it's off.
    public static func nextStart(_ s: QueueTiming, now: Date, calendar: Calendar = .current) -> Date? {
        guard s.enabled else { return nil }
        return next(s.startTime, s, after: now, calendar: calendar)
    }

    /// The first time of day after `now` on an allowed day (within a week).
    static func next(_ time: TimeOfDay, _ s: QueueTiming, after now: Date, calendar: Calendar) -> Date? {
        let today = calendar.startOfDay(for: now)
        for d in 0...7 {
            guard let day = calendar.date(byAdding: .day, value: d, to: today), let at = time.on(day, calendar: calendar) else { continue }
            if at > now && s.applies(to: Weekday(of: day, calendar: calendar)) { return at }
        }
        return nil
    }

    /// The latest scheduled start at or before `now` (within a week).
    static func lastOccurrence(_ s: QueueTiming, now: Date, calendar: Calendar) -> Date? {
        let today = calendar.startOfDay(for: now)
        for d in 0...7 {
            guard let day = calendar.date(byAdding: .day, value: -d, to: today), let at = s.startTime.on(day, calendar: calendar) else { continue }
            if at <= now && s.applies(to: Weekday(of: day, calendar: calendar)) { return at }
        }
        return nil
    }
}
