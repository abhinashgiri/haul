import Foundation
import Testing
@testable import HaulCore

/// A queue's "when done" waits until nothing anywhere is running or waiting; sync updates don't count.
struct WhenDoneTests {
    typealias A = WhenDoneActivity

    @Test func waitsForOtherQueuesAndManualDownloads() {
        var t = WhenDoneTracker()
        t.completed(queue: "night")
        // "night" is empty, but a main-queue download still runs: nothing yet.
        #expect(t.check([A(queueID: "night", running: false, waiting: false), A(queueID: "main", running: true, waiting: false)],
                        afterCompletion: true).isEmpty)
        // A queued (or retry-waiting) download elsewhere also holds it back.
        #expect(t.check([A(queueID: "main", running: false, waiting: true)], afterCompletion: false).isEmpty)
        // Everything idle (the main download finished): night's action runs now, once.
        t.completed(queue: "main")
        #expect(t.check([A(queueID: "main", running: false, waiting: false)], afterCompletion: true) == ["main", "night"])
        #expect(t.check([], afterCompletion: true).isEmpty)
    }

    @Test func doneQueueStillRunsWhenTheOthersArePausedByHand() {
        var t = WhenDoneTracker()
        t.completed(queue: "night")
        #expect(t.check([A(queueID: "main", running: true, waiting: false)], afterCompletion: true).isEmpty)
        // The user pauses the main download: main forgets, but night finished its work.
        #expect(t.check([], afterCompletion: false) == ["night"])
    }

    @Test func pausedQueueForgets() {
        var t = WhenDoneTracker()
        t.completed(queue: "night")
        #expect(t.check([A(queueID: "night", running: true, waiting: false)], afterCompletion: true).isEmpty)
        // The user paused its last download: idle, but not done.
        #expect(t.check([], afterCompletion: false).isEmpty)
        #expect(t.check([], afterCompletion: true).isEmpty)
    }

    @Test func syncUpdatesNeitherHoldBackNorSwallowIt() {
        var t = WhenDoneTracker()
        t.completed(queue: "main")
        let syncing = A(queueID: "main", running: true, waiting: false, isSyncUpdate: true)
        #expect(t.check([syncing], afterCompletion: true) == ["main"])
        // The sync update finishing later doesn't run it again.
        #expect(t.check([], afterCompletion: false).isEmpty)
    }

    @Test func stoppedQueueForgets() {
        var t = WhenDoneTracker()
        t.completed(queue: "night")
        #expect(t.check([A(queueID: "main", running: true, waiting: false)], afterCompletion: true).isEmpty)
        t.forget(queue: "night")
        #expect(t.check([], afterCompletion: true).isEmpty)
    }

    @Test func newWorkInADoneQueueWaitsForItsEnd() {
        var t = WhenDoneTracker()
        t.completed(queue: "night")
        #expect(t.check([A(queueID: "main", running: true, waiting: false)], afterCompletion: true).isEmpty)
        // A new download starts in "night", then the user pauses it.
        #expect(t.check([A(queueID: "night", running: true, waiting: false)], afterCompletion: false).isEmpty)
        #expect(t.check([], afterCompletion: false).isEmpty)
    }
}

struct LossyArrayTests {
    struct Item: Codable, Equatable { var id: Int; var name: String }

    @Test func keepsTheReadableElements() throws {
        let json = #"[{"id":1,"name":"a"},{"id":"x"},{"id":3,"name":"c"},42]"#
        let result = try #require(LossyArray.decode(Item.self, from: Data(json.utf8)))
        #expect(result.items == [Item(id: 1, name: "a"), Item(id: 3, name: "c")])
        #expect(result.failed == 2)
    }

    @Test func notAnArrayIsNil() {
        #expect(LossyArray.decode(Item.self, from: Data(#"{"id":1}"#.utf8)) == nil)
        #expect(LossyArray.decode(Item.self, from: Data("garbage".utf8)) == nil)
        #expect(LossyArray.decode(Item.self, from: Data("[]".utf8))?.failed == 0)
    }
}

/// Queue times are clock times: on a daylight-saving day 06:00 is still 06:00 (adding 360 minutes to midnight isn't).
struct ScheduleDSTTests {
    static var berlin: Calendar {
        var c = Calendar(identifier: .gregorian)
        c.timeZone = TimeZone(identifier: "Europe/Berlin")!
        return c
    }

    static func local(_ y: Int, _ mo: Int, _ d: Int, _ h: Int, _ mi: Int) -> Date {
        berlin.date(from: DateComponents(year: y, month: mo, day: d, hour: h, minute: mi))!
    }

    @Test func springForwardAndFallBack() {
        let cal = Self.berlin
        // 2026-03-29: clocks go 02:00 → 03:00. 2026-10-25: 03:00 → 02:00.
        for (y, mo, d) in [(2026, 3, 29), (2026, 10, 25)] {
            let day = Self.local(y, mo, d, 12, 0)
            let at = QueueTimer.time(minutesAfterMidnight: 6 * 60, on: day, calendar: cal)
            #expect(at == Self.local(y, mo, d, 6, 0))
            #expect(cal.component(.hour, from: at!) == 6)
        }
    }

    @Test func occurrencesAndNextUseTheClock() {
        let cal = Self.berlin
        let found = QueueTimer.occurrences(minutesAfterMidnight: 6 * 60 + 30, after: Self.local(2026, 3, 28, 12, 0),
                                           upTo: Self.local(2026, 3, 30, 12, 0), calendar: cal) { _ in true }
        #expect(found == [Self.local(2026, 3, 29, 6, 30), Self.local(2026, 3, 30, 6, 30)])
        let next = QueueTimer.next(minutesAfterMidnight: 6 * 60, after: Self.local(2026, 10, 25, 1, 0), calendar: cal) { _ in true }
        #expect(next == Self.local(2026, 10, 25, 6, 0))
        // A stop time past midnight counts on the day after an allowed day.
        let sunday = cal.component(.weekday, from: Self.local(2026, 10, 25, 12, 0))
        let stops = QueueTimer.occurrences(minutesAfterMidnight: 5 * 60, after: Self.local(2026, 10, 25, 0, 0),
                                           upTo: Self.local(2026, 10, 27, 0, 0), startDayOffset: 1, calendar: cal) {
            cal.component(.weekday, from: $0) == sunday
        }
        #expect(stops == [Self.local(2026, 10, 26, 5, 0)])
    }
}
