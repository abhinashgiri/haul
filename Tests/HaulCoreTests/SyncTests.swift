import Foundation
import Testing
@testable import HaulCore

/// Port of the pure parts of the Windows SyncTests (compare and due times), with a UTC calendar.
struct SyncTests {
    static var utc: Calendar {
        var c = Calendar(identifier: .gregorian)
        c.timeZone = TimeZone(identifier: "UTC")!
        return c
    }
    static func at(_ y: Int, _ mo: Int, _ d: Int, _ h: Int, _ mi: Int = 0) -> Date {
        utc.date(from: DateComponents(year: y, month: mo, day: d, hour: h, minute: mi))!
    }
    static let start = at(2026, 12, 14, 10)   // a Monday

    static func remote(_ etag: String? = nil, _ lastModified: String? = nil, size: Int64? = 123, mime: String? = "application/zip") -> SyncRemote {
        SyncRemote(etag: etag, lastModified: lastModified, size: size, mimeType: mime)
    }

    @Test func compareUsesETagThenDateThenSize() {
        let item = SyncState(fileName: "a.zip", etag: "\"v1\"", lastModified: "Mon, 14 Dec 2026 10:00:00 GMT", size: 123)
        #expect(SyncRules.compare(item, Self.remote("\"v1\"", "Tue, 15 Dec 2026 10:00:00 GMT", size: 999)).verdict == .unchanged)   // ETag wins
        #expect(SyncRules.compare(item, Self.remote("W/\"v1\"")).verdict == .unchanged)
        #expect(SyncRules.compare(item, Self.remote("\"v2\"")).verdict == .changed)

        let dated = SyncState(fileName: "a.zip", lastModified: "Mon, 14 Dec 2026 10:00:00 GMT", size: 123)
        #expect(SyncRules.compare(dated, Self.remote(nil, "Mon, 14 Dec 2026 10:00:00 GMT")).verdict == .unchanged)
        #expect(SyncRules.compare(dated, Self.remote(nil, "Monday, 14-Dec-26 10:00:00 GMT")).verdict == .unchanged)   // same date, other form
        #expect(SyncRules.compare(dated, Self.remote(nil, "Mon, 14 Dec 2026 11:00:00 GMT")).verdict == .changed)

        let bare = SyncState(fileName: "a.zip", size: 123)
        #expect(SyncRules.compare(bare, Self.remote(size: 124)).verdict == .changed)
        let same = SyncRules.compare(bare, Self.remote(size: 123))
        #expect(same.verdict == .unchanged)
        #expect(same.result.contains("only size changes"))
        #expect(SyncRules.compare(SyncState(fileName: "a.zip"), Self.remote(size: nil)).verdict == .unknown)
        // No validators remembered yet (older item): the server's are learned, not treated as a change.
        #expect(SyncRules.compare(bare, Self.remote("\"x\"")).verdict == .unchanged)

        #expect(SyncRules.compare(item, Self.remote("\"v1\"", mime: "text/html")).verdict == .failed)   // a login page
        #expect(SyncRules.compare(SyncState(fileName: "page.html", etag: "\"v1\""), Self.remote("\"v1\"", mime: "text/html")).verdict == .unchanged)
        #expect(SyncRules.compare(item, Self.remote("\"v1\""), fileExists: false).verdict == .changed)
    }

    @Test func dueByOwnIntervalSettingsIntervalOrSchedule() {
        let cal = Self.utc, start = Self.start
        var settings = SyncSettings(intervalMinutes: 60)
        var item = SyncState(finished: start, added: start)
        #expect(!SyncRules.isDue(item, settings: settings, now: start.addingTimeInterval(59 * 60), calendar: cal))
        #expect(SyncRules.isDue(item, settings: settings, now: start.addingTimeInterval(60 * 60), calendar: cal))
        #expect(SyncRules.nextCheck(item, settings: settings, now: start, calendar: cal) == start.addingTimeInterval(3600))

        item.intervalMinutes = 15
        item.lastChecked = start.addingTimeInterval(30 * 60)
        #expect(!SyncRules.isDue(item, settings: settings, now: start.addingTimeInterval(44 * 60), calendar: cal))
        #expect(SyncRules.isDue(item, settings: settings, now: start.addingTimeInterval(45 * 60), calendar: cal))

        // Schedule: 03:00 on weekdays. Finished Monday 10:00 → next is Tuesday 03:00.
        settings = SyncSettings(useSchedule: true, schedule: QueueTiming(enabled: true, startTime: TimeOfDay(hour: 3), days: Weekday.weekdays))
        item = SyncState(finished: start, added: start)
        let hour: TimeInterval = 3600
        #expect(!SyncRules.isDue(item, settings: settings, now: start.addingTimeInterval(16 * hour), calendar: cal))   // Tue 02:00
        #expect(SyncRules.isDue(item, settings: settings, now: start.addingTimeInterval(17 * hour), calendar: cal))    // Tue 03:00
        #expect(SyncRules.isDue(item, settings: settings, now: start.addingTimeInterval(30 * hour), calendar: cal))    // missed: caught up once
        item.lastChecked = start.addingTimeInterval(30 * hour)
        #expect(!SyncRules.isDue(item, settings: settings, now: start.addingTimeInterval(31 * hour), calendar: cal))
        #expect(SyncRules.nextCheck(item, settings: settings, now: start.addingTimeInterval(31 * hour), calendar: cal) == Self.at(2026, 12, 16, 3))
        // Missed time: checked at the next tick.
        item.lastChecked = start
        #expect(SyncRules.nextCheck(item, settings: settings, now: start.addingTimeInterval(30 * hour), calendar: cal) == start.addingTimeInterval(30 * hour))
        // Friday after 03:00 → next is Monday (no weekend checks).
        item.lastChecked = Self.at(2026, 12, 18, 3)
        #expect(SyncRules.nextCheck(item, settings: settings, now: Self.at(2026, 12, 18, 4), calendar: cal) == Self.at(2026, 12, 21, 3))
        // Off: no next check.
        settings.enabled = false
        #expect(SyncRules.nextCheck(item, settings: settings, now: start, calendar: cal) == nil)
        #expect(SyncRules.nextCheck(item, keepsInSync: false, settings: SyncSettings(), now: start, calendar: cal) == nil)
    }
}
