import Foundation
import Testing
@testable import HaulCore

/// Port of the Windows GrabberTestsProjects (schedules, saving, scheduled runs that add only new files).
/// `FakeDownloadList` stands in for the download store.
struct GrabberProjectsTests {
    static let utc = TimeZone(secondsFromGMT: 0)!

    /// 2026-12-14 is a Monday.
    static func at(_ day: Int, _ hour: Int, _ minute: Int = 0) -> Date {
        var c = Calendar(identifier: .gregorian)
        c.timeZone = utc
        return c.date(from: DateComponents(year: 2026, month: 12, day: day, hour: hour, minute: minute))!
    }

    static func project(_ schedule: GrabberSchedule, created: Date, lastRun: Date? = nil) -> GrabberProject {
        var p = GrabberProject()
        p.startURL = "https://x.test/"
        p.schedule = schedule
        p.created = created
        p.lastRun = lastRun
        return p
    }

    private func at(_ d: Int, _ h: Int, _ m: Int = 0) -> Date { Self.at(d, h, m) }

    private func tempFolder() -> URL {
        FileManager.default.temporaryDirectory.appendingPathComponent("haul-projects-\(UUID().uuidString)/Grabber projects")
    }

    @Test func noScheduleIsNeverDue() {
        let p = Self.project(GrabberSchedule(), created: at(1, 0))
        #expect(p.nextRun(in: Self.utc) == nil)
        #expect(!p.isDue(at(31, 0), in: Self.utc))
    }

    @Test func dailyAtATime() {
        var p = Self.project(GrabberSchedule(kind: .daily, time: TimeOfDay(hour: 9, minute: 0)), created: at(14, 10))
        #expect(p.nextRun(in: Self.utc) == at(15, 9))            // made after 9:00: first run tomorrow
        #expect(!p.isDue(at(15, 8, 59), in: Self.utc))
        #expect(p.isDue(at(15, 9), in: Self.utc))
        p.lastRun = at(15, 9)
        #expect(!p.isDue(at(15, 23), in: Self.utc))
        #expect(p.nextRun(in: Self.utc) == at(16, 9))
        // The Mac was off for days: one catch-up run, not one per missed day.
        #expect(p.isDue(at(20, 12), in: Self.utc))
        p.lastRun = at(20, 12)
        #expect(p.nextRun(in: Self.utc) == at(21, 9))
        // Made before 9:00: first run the same day.
        #expect(Self.project(p.schedule, created: at(14, 7)).nextRun(in: Self.utc) == at(14, 9))
    }

    @Test func weeklyOnChosenDays() {
        let s = GrabberSchedule(kind: .weekly, time: TimeOfDay(hour: 20, minute: 30), days: [.wednesday, .saturday])
        var p = Self.project(s, created: at(14, 12))                 // Monday
        #expect(p.nextRun(in: Self.utc) == at(16, 20, 30))          // Wednesday
        p.lastRun = at(16, 20, 31)
        #expect(p.nextRun(in: Self.utc) == at(19, 20, 30))          // Saturday
        p.lastRun = at(19, 20, 30)
        #expect(p.nextRun(in: Self.utc) == at(23, 20, 30))          // next Wednesday
        // No days ticked = every day.
        #expect(Self.project(GrabberSchedule(kind: .weekly, time: TimeOfDay(hour: 20, minute: 30)), created: at(14, 12)).nextRun(in: Self.utc) == at(14, 20, 30))
    }

    @Test func everyNHours() {
        var p = Self.project(GrabberSchedule(kind: .everyHours, hours: 6), created: at(14, 0))
        #expect(p.nextRun(in: Self.utc) == at(14, 6))
        p.lastRun = at(14, 7)
        #expect(!p.isDue(at(14, 12, 59), in: Self.utc))
        #expect(p.isDue(at(14, 13), in: Self.utc))
        p.schedule.hours = 0                                          // clamped to at least 1 hour
        #expect(p.nextRun(in: Self.utc) == at(14, 8))
    }

    @Test func scheduleFollowsLocalTimeZone() {
        let zone = TimeZone(secondsFromGMT: 5 * 3600)!
        let p = Self.project(GrabberSchedule(kind: .daily, time: TimeOfDay(hour: 9, minute: 0)), created: at(14, 0))
        #expect(p.nextRun(in: zone) == at(14, 4))                     // 09:00 at UTC+5 = 04:00 UTC
    }

    @Test func saveListRenameDeleteAndJsonRoundTrip() throws {
        let projects = GrabberProjects(folder: tempFolder())
        defer { try? FileManager.default.removeItem(at: projects.folder.deletingLastPathComponent()) }
        #expect(projects.list().isEmpty)
        var p = GrabberProject()
        p.name = "Wallpapers"
        p.folder = "/Users/me/Downloads/Walls"
        p.queueID = "q-x"
        p.category = "Images"
        p.startDownloads = true
        p.schedule = GrabberSchedule(kind: .weekly, time: TimeOfDay(hour: 7, minute: 15), days: [.friday])
        p.lastRun = at(3, 4)
        p.lastResult = "3 new added."
        p.seen = ["https://x.test/a.jpg"]
        var options = GrabberOptions(startURL: URL(string: "https://x.test/gallery/")!)
        options.depth = 3
        options.scope = .sameFolder
        options.externalPagesOneLevel = true
        options.filesFromOtherSites = false
        options.extensions = FileTypes.parseList("png jpg")
        options.minSize = 1000
        options.maxSize = 5_000_000
        options.lookUpSizes = true
        options.include = ["*/big/*"]
        options.exclude = ["thumb"]
        options.maxPages = 50
        options.maxFiles = 70
        options.respectRobots = false
        options.parallel = 2
        options.perHostDelay = 0.5
        options.cookies = "secret=1"
        p.setOptions(options)
        try projects.save(p)
        let text = try String(contentsOf: projects.folder.appendingPathComponent(p.id + ".json"), encoding: .utf8)
        #expect(!text.contains("secret"))
        #expect(text.contains("\"Weekly\""))
        #expect(text.contains("\"Time\" : \"07:15:00\""))
        #expect(text.contains("\"Days\" : [\n      \"Friday\""))

        let all = projects.list()
        #expect(all.count == 1)
        let back = try #require(all.first)
        #expect(back.name == "Wallpapers")
        #expect(back.folder == p.folder)
        #expect(back.startDownloads)
        #expect(back.schedule.kind == .weekly)
        #expect(back.schedule.time == TimeOfDay(hour: 7, minute: 15))
        #expect(back.schedule.days == [.friday])
        #expect(back.lastRun == at(3, 4))
        #expect(back.seen.contains("https://x.test/a.jpg"))
        let o = try #require(back.toOptions())
        var expected = options
        expected.cookies = nil
        #expect(o == expected)
        #expect(o.extensions == ["png", "jpg"])

        #expect(projects.rename(p.id, to: "  Walls 2 ")?.name == "Walls 2")
        #expect(projects.get(p.id)?.name == "Walls 2")
        try "{ not json".write(to: projects.folder.appendingPathComponent("broken.json"), atomically: true, encoding: .utf8)
        #expect(projects.list().count == 1)                            // broken files are skipped
        #expect(projects.delete(p.id))
        #expect(!projects.delete(p.id))
        #expect(projects.list().isEmpty)
    }

    @Test func readsAWindowsProjectFile() throws {
        let projects = GrabberProjects(folder: tempFolder())
        defer { try? FileManager.default.removeItem(at: projects.folder.deletingLastPathComponent()) }
        try FileManager.default.createDirectory(at: projects.folder, withIntermediateDirectories: true)
        let json = """
            {
              "Id": "g-0123456789",
              "Name": "From Windows",
              "Created": "2026-12-01T10:20:30.1234567+01:00",
              "StartUrl": "https://x.test/",
              "Depth": 2,
              "Scope": "SameFolder",
              "Extensions": ["zip"],
              "MinSize": null,
              "PerHostDelayMs": 100,
              "Schedule": { "Kind": "EveryHours", "Time": "03:00:00", "Days": [], "Hours": 12 },
              "LastRun": "2026-12-02T00:00:00+00:00",
              "Seen": ["b", "a"]
            }
            """
        try json.write(to: projects.folder.appendingPathComponent("g-0123456789.json"), atomically: true, encoding: .utf8)
        let p = try #require(projects.get("g-0123456789"))
        #expect(p.name == "From Windows")
        #expect(p.scope == .sameFolder)
        #expect(p.depth == 2)
        #expect(p.maxPages == 200)                                    // missing: default
        #expect(p.schedule.kind == .everyHours && p.schedule.hours == 12)
        #expect(p.lastRun == at(2, 0))
        #expect(abs(p.created.timeIntervalSince(at(1, 9, 20)) - 30.1234567) < 0.0001)
        #expect(p.seen.all == ["b", "a"])
        #expect(p.toOptions()?.perHostDelay == 0.1)
    }

    @Test func defaultFolderFollowsHaulDataDir() {
        let before = ProcessInfo.processInfo.environment["HAUL_DATA_DIR"]
        setenv("HAUL_DATA_DIR", "/tmp/haul-data-test", 1)
        defer { if let before { setenv("HAUL_DATA_DIR", before, 1) } else { unsetenv("HAUL_DATA_DIR") } }
        #expect(GrabberProjects().folder.path == "/tmp/haul-data-test/Grabber projects")
    }

    private func zipProject(_ site: FakeSite, _ name: String, queue: String? = nil) -> GrabberProject {
        var p = GrabberProject()
        p.name = name
        p.queueID = queue
        var o = GrabberOptions(startURL: site.url())
        o.depth = 1
        o.extensions = FileTypes.parseList("zip")
        o.perHostDelay = 0
        p.setOptions(o)
        return p
    }

    private func projects(_ site: FakeSite, clock: FakeClock? = nil) -> GrabberProjects {
        GrabberProjects(folder: tempFolder(), now: { clock?.now ?? Date() }, newGrabber: { try SiteGrabber(options: $0, fetcher: site) })
    }

    @Test func runsAddOnlyNewFilesAndTickRunsDueProjects() async throws {
        let site = FakeSite()
        let list = FakeDownloadList()
        let clock = FakeClock(at(14, 10))
        let projects = projects(site, clock: clock)
        defer { try? FileManager.default.removeItem(at: projects.folder.deletingLastPathComponent()) }
        var p = zipProject(site, "Test site zips", queue: "q-grab")
        p.created = at(14, 9)
        p.schedule = GrabberSchedule(kind: .everyHours, hours: 1)
        try projects.save(p)

        // Already in the list before the first run: not added again, but remembered.
        list.insert(site.url("files/a.zip").absoluteString)

        #expect(projects.dueProjects(at(14, 9, 59)).isEmpty)
        #expect(projects.dueProjects(at(14, 10)).count == 1)
        let runs = await projects.tick(now: at(14, 10), list: list)
        #expect(runs.count == 1)
        let first = try #require(runs.first)
        #expect(first.found == 3)       // a.zip, open.zip, report.zip
        #expect(first.added == 2)
        let added = list.items.filter { $0.target.queueID == "q-grab" }
        #expect(added.count == 2)
        #expect(added.allSatisfy { !$0.target.start })                // waiting, as the project says
        #expect(added.contains { $0.entry.fileName == "report.zip" && $0.entry.referrer == site.url().absoluteString })

        var saved = try #require(projects.get(p.id))
        #expect(saved.lastRun == at(14, 10))
        #expect(saved.seen.count == 3)
        #expect(saved.lastResult?.contains("2 new") == true)
        #expect(projects.dueProjects(at(14, 10, 30)).isEmpty)

        // The user deletes the downloads; the next run still doesn't bring them back.
        list.removeAll()
        clock.advance(3600)
        let second = await projects.tick(now: at(14, 11), list: list)
        #expect(second.count == 1 && second[0].added == 0)
        #expect(list.items.isEmpty)

        // A new file on the site would be added: simulate by forgetting one seen address.
        saved = try #require(projects.get(p.id))
        saved.seen.remove(site.url("files/open.zip").absoluteString)
        saved.startDownloads = true
        try projects.save(saved)
        let third = await projects.run(saved, list: list)
        #expect(third.added == 1)
        #expect(list.items.map(\.entry.fileName) == ["open.zip"])
        #expect(list.items.first?.target.start == true)
    }

    @Test func changesMadeDuringARunAreKeptAndDeletedProjectsStayDeleted() async throws {
        let site = FakeSite(delay: 0.4)
        let list = FakeDownloadList()
        let projects = projects(site)
        defer { try? FileManager.default.removeItem(at: projects.folder.deletingLastPathComponent()) }

        var p = zipProject(site, "Before")
        p.schedule = GrabberSchedule(kind: .everyHours, hours: 2)
        try projects.save(p)
        let running = Task { await projects.run(p, list: list) }
        try await Task.sleep(nanoseconds: 150_000_000)
        #expect(projects.isRunning(p.id))
        projects.rename(p.id, to: "After")
        projects.update(p.id) { q in
            q.folder = "/Users/me/Downloads/New"
            q.schedule.hours = 5
        }
        let run = await running.value
        #expect(run.added == 3)
        let saved = try #require(projects.get(p.id))
        #expect(saved.name == "After")                                // the rename survived the run
        #expect(saved.folder == "/Users/me/Downloads/New")
        #expect(saved.schedule.hours == 5)
        #expect(saved.lastRun != nil)                                 // and the run's results were merged in
        #expect(saved.seen.count == 3)

        var gone = zipProject(site, "Deleted while running")
        gone.schedule = GrabberSchedule(kind: .everyHours, hours: 1)
        try projects.save(gone)
        let running2 = Task { await projects.run(gone, list: list) }
        try await Task.sleep(nanoseconds: 150_000_000)
        #expect(projects.delete(gone.id))
        _ = await running2.value
        #expect(projects.get(gone.id) == nil)                         // not written back, so its schedule stopped
        #expect(!projects.list().contains { $0.id == gone.id })
    }

    @Test func seenForgetsTheOldestAndKeepsItsOrderOnDisk() throws {
        var seen = SeenAddresses()
        for u in ["u1", "u2", "u3", "u4", "u5"] { seen.add(u) }
        let again = seen.add("u2")
        #expect(!again)                          // already known: doesn't become newer
        seen.trim(to: 3)
        #expect(Array(seen) == ["u3", "u4", "u5"])
        #expect(!seen.contains("u1"))
        let readded = seen.add("u1")
        #expect(readded)                         // forgotten, so new again, at the newest end
        seen.trim(to: 3)
        #expect(Array(seen) == ["u4", "u5", "u1"])
        let removed = seen.remove("u5")
        #expect(removed)
        #expect(Array(seen) == ["u4", "u1"])

        let projects = GrabberProjects(folder: tempFolder())
        defer { try? FileManager.default.removeItem(at: projects.folder.deletingLastPathComponent()) }
        var p = GrabberProject()
        p.startURL = "https://x.test/"
        p.seen = ["z", "a", "m"]
        try projects.save(p)
        #expect(projects.get(p.id).map { Array($0.seen) } == ["z", "a", "m"])
    }

    @Test func filesWhoseAddFailedAreTriedAgain() async throws {
        let site = FakeSite()
        let list = FakeDownloadList()
        let projects = projects(site)
        defer { try? FileManager.default.removeItem(at: projects.folder.deletingLastPathComponent()) }
        let p = zipProject(site, "Flaky adds")
        try projects.save(p)
        list.insert(site.url("files/a.zip").absoluteString)           // already in the list: counts as seen

        // open.zip fails to be added this time.
        list.failing = { $0.url.contains("open.zip") }
        let first = await projects.run(p, list: list)
        #expect(first.added == 1)                                      // report.zip
        let seen = try #require(projects.get(p.id)).seen
        #expect(seen.contains(site.url("files/a.zip").absoluteString))
        #expect(!seen.contains { $0.contains("open.zip") })

        list.failing = { _ in false }
        let second = await projects.run(p, list: list)
        #expect(second.added == 1)                                     // open.zip, now that adding works
        #expect(list.items.contains { $0.entry.fileName == "open.zip" })
        #expect(projects.get(p.id)?.seen.count == 3)
    }

    @Test func cancelledOrFailedRuns() async throws {
        let site = FakeSite()
        let list = FakeDownloadList()
        let projects = projects(site)
        defer { try? FileManager.default.removeItem(at: projects.folder.deletingLastPathComponent()) }
        var p = GrabberProject()
        p.name = "Dead site"
        var o = GrabberOptions(startURL: URL(string: "http://127.0.0.1:9/")!)
        o.requestTimeout = 2
        p.setOptions(o)
        try projects.save(p)
        let run = await projects.run(p, list: list)
        #expect(run.added == 0)
        #expect(projects.get(p.id)?.lastRun != nil)                    // recorded, so it isn't retried every tick

        var q = GrabberProject()
        q.name = "Cancelled"
        q.setOptions(GrabberOptions(startURL: URL(string: "http://127.0.0.1:9/")!))
        try projects.save(q)
        let task = Task { () -> GrabberProjectRun in
            withUnsafeCurrentTask { $0?.cancel() }
            return await projects.run(q, list: list)
        }
        let cancelled = await task.value
        #expect(cancelled.cancelled)
        #expect(projects.get(q.id)?.lastRun == nil)
        #expect(list.items.isEmpty)

        var bad = GrabberProject()
        bad.startURL = "not a link"
        try projects.save(bad)
        #expect(await projects.run(bad, list: list).error != nil)
    }
}
