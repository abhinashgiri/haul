import Foundation
import Testing
@testable import HaulCore

/// Port of the Windows SchedulerStartsAndStopsQueuesOnChosenDays, on the pure tick (UTC calendar, fixed dates).
struct SchedulerTests {
    static var utc: Calendar {
        var c = Calendar(identifier: .gregorian)
        c.timeZone = TimeZone(identifier: "UTC")!
        return c
    }

    static func at(_ y: Int, _ mo: Int, _ d: Int, _ h: Int, _ mi: Int) -> Date {
        utc.date(from: DateComponents(year: y, month: mo, day: d, hour: h, minute: mi))!
    }

    static let schedule = QueueTiming(enabled: true, startTime: TimeOfDay(hour: 2), stopTime: TimeOfDay(hour: 6), days: Weekday.weekdays)

    @Test func startsAndStopsQueuesOnChosenDays() {
        // 2026-12-14 is a Monday.
        var timer = QueueTimer(now: Self.at(2026, 12, 14, 1, 58), calendar: Self.utc)
        let queues = [(id: "main", schedule: Self.schedule)]

        #expect(timer.tick(queues: queues, now: Self.at(2026, 12, 14, 1, 59)).isEmpty)
        let started = timer.tick(queues: queues, now: Self.at(2026, 12, 14, 2, 1))
        #expect(started == [ScheduledEvent(at: Self.at(2026, 12, 14, 2, 0), queueID: "main", start: true)])
        #expect(timer.tick(queues: queues, now: Self.at(2026, 12, 14, 2, 1)).isEmpty)   // same time again: nothing new

        let stopped = timer.tick(queues: queues, now: Self.at(2026, 12, 14, 6, 1))
        #expect(stopped == [ScheduledEvent(at: Self.at(2026, 12, 14, 6, 0), queueID: "main", start: false)])

        // Saturday 02:01: not a chosen day.
        _ = timer.tick(queues: queues, now: Self.at(2026, 12, 19, 1, 59))
        #expect(timer.tick(queues: queues, now: Self.at(2026, 12, 19, 2, 1)).isEmpty)

        // Slept through Monday's start (woke at 05:00): too late, don't start.
        _ = timer.tick(queues: queues, now: Self.at(2026, 12, 21, 1, 0))
        #expect(timer.tick(queues: queues, now: Self.at(2026, 12, 21, 5, 0)).isEmpty)

        // Friday after 02:00 → Monday.
        #expect(QueueTimer.nextStart(Self.schedule, now: Self.at(2026, 12, 18, 3, 0), calendar: Self.utc) == Self.at(2026, 12, 21, 2, 0))
    }

    @Test func offSchedulesDoNothingAndClockGoingBackResets() {
        var off = Self.schedule
        off.enabled = false
        #expect(QueueTimer.nextStart(off, now: Self.at(2026, 12, 18, 3, 0), calendar: Self.utc) == nil)
        var timer = QueueTimer(now: Self.at(2026, 12, 14, 1, 58), calendar: Self.utc)
        #expect(timer.tick(queues: [(id: "q", schedule: off)], now: Self.at(2026, 12, 14, 2, 1)).isEmpty)
        #expect(timer.tick(queues: [(id: "q", schedule: Self.schedule)], now: Self.at(2026, 12, 14, 1, 0)).isEmpty)
        #expect(timer.last == Self.at(2026, 12, 14, 1, 0))
        // Several queues: events come oldest first; every day when no days are chosen.
        timer.grace = 3600
        let daily = QueueTiming(enabled: true, startTime: TimeOfDay(hour: 1, minute: 30))
        let events = timer.tick(queues: [(id: "a", schedule: Self.schedule), (id: "b", schedule: daily)], now: Self.at(2026, 12, 14, 2, 5))
        #expect(events.map(\.queueID) == ["b", "a"])
        #expect(QueueTimer.nextStart(daily, now: Self.at(2026, 12, 19, 3, 0), calendar: Self.utc) == Self.at(2026, 12, 20, 1, 30))
    }
}
