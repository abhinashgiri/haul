import Foundation

/// File addresses a project has found, oldest first (saved as a JSON array in that order), with fast lookups.
/// `trim(to:)` forgets the oldest.
public struct SeenAddresses: Codable, Equatable, Sendable, Sequence, ExpressibleByArrayLiteral {
    private var order: [String] = []
    private var set = Set<String>()

    public init() {}
    public init(arrayLiteral elements: String...) { for e in elements { add(e) } }
    public init(_ urls: [String]) { for u in urls { add(u) } }

    public var count: Int { order.count }
    public var all: [String] { order }
    public func contains(_ url: String) -> Bool { set.contains(url) }

    /// Adds at the newest end; false (and no change of age) when already known.
    @discardableResult public mutating func add(_ url: String) -> Bool {
        guard set.insert(url).inserted else { return false }
        order.append(url)
        return true
    }

    @discardableResult public mutating func remove(_ url: String) -> Bool {
        guard set.remove(url) != nil else { return false }
        order.removeAll { $0 == url }
        return true
    }

    /// Keeps the newest `max` addresses.
    public mutating func trim(to max: Int) {
        let extra = order.count - Swift.max(0, max)
        guard extra > 0 else { return }
        for old in order.prefix(extra) { set.remove(old) }
        order.removeFirst(extra)
    }

    public func makeIterator() -> IndexingIterator<[String]> { order.makeIterator() }

    public init(from decoder: Decoder) throws {
        let urls = (try? decoder.singleValueContainer().decode([String?].self)) ?? []
        for u in urls { if let u { add(u) } }
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.singleValueContainer()
        try c.encode(order)
    }
}

public enum GrabberScheduleKind: String, Codable, Sendable, CaseIterable {
    case off = "Off", daily = "Daily", weekly = "Weekly", everyHours = "EveryHours"
}

/// When a saved grabber project runs by itself (IDM's scheduled grabber projects).
public struct GrabberSchedule: Codable, Equatable, Sendable {
    public var kind: GrabberScheduleKind = .off
    /// Daily/Weekly: local time of day.
    public var time = TimeOfDay(hour: 3, minute: 0)
    /// Weekly: the days; empty = every day.
    public var days: [Weekday] = []
    /// EveryHours: hours between runs (1–720).
    public var hours = 24

    public init(kind: GrabberScheduleKind = .off, time: TimeOfDay = TimeOfDay(hour: 3, minute: 0), days: [Weekday] = [], hours: Int = 24) {
        self.kind = kind
        self.time = time
        self.days = days
        self.hours = hours
    }

    enum CodingKeys: String, CodingKey { case kind = "Kind", time = "Time", days = "Days", hours = "Hours" }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        kind = (try? c.decodeIfPresent(GrabberScheduleKind.self, forKey: .kind)) ?? .off
        time = (try? c.decodeIfPresent(TimeOfDay.self, forKey: .time)) ?? TimeOfDay(hour: 3, minute: 0)
        days = ((try? c.decodeIfPresent([Weekday?].self, forKey: .days)) ?? []).compactMap { $0 }
        hours = (try? c.decodeIfPresent(Int.self, forKey: .hours)) ?? 24
    }
}

/// A saved grab: the grabber's choices, where new files go, an optional schedule, and every file address already
/// found (so a scheduled run only adds what is new). Saved as JSON with the same keys and formats as Haul for
/// Windows' "Grabber projects" files. Cookies are not saved (they are private and expire).
public struct GrabberProject: Codable, Equatable, Sendable, Identifiable {
    public var id = "g-" + String(UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased().prefix(10))
    public var name = "Grabber project"
    public var created = Date()

    // What to grab (GrabberOptions, as plain values).
    public var startURL = ""
    public var depth = 1
    public var scope = GrabberScope.sameSite
    public var externalPagesOneLevel = false
    public var filesFromOtherSites = true
    public var extensions: [String] = []
    public var minSize: Int64?
    public var maxSize: Int64?
    public var lookUpSizes = false
    public var include: [String] = []
    public var exclude: [String] = []
    public var maxPages = 200
    public var maxFiles = 1000
    public var respectRobots = true
    public var parallel = 3
    public var perHostDelayMs = 250

    // Where new files go.
    /// Nil = Haul's download folder (by category).
    public var folder: String?
    /// Nil = main queue.
    public var queueID: String?
    /// Nil = by file type.
    public var category: String?
    /// Scheduled runs: start the new downloads (true) or leave them waiting in the queue (false).
    public var startDownloads = false

    public var schedule = GrabberSchedule()
    public var lastRun: Date?
    /// One line about the last run, for the window.
    public var lastResult: String?
    /// File addresses found by earlier runs (added, or already in the list); never added again.
    public var seen = SeenAddresses()

    public init() {}

    /// The grabber's options (nil when the start address isn't a link).
    public func toOptions(cookies: String? = nil) -> GrabberOptions? {
        guard let url = WebLink.parse(startURL) else { return nil }
        var o = GrabberOptions(startURL: url)
        o.depth = depth
        o.scope = scope
        o.externalPagesOneLevel = externalPagesOneLevel
        o.filesFromOtherSites = filesFromOtherSites
        o.extensions = Set(extensions.map { $0.lowercased() })
        o.minSize = minSize
        o.maxSize = maxSize
        o.lookUpSizes = lookUpSizes
        o.include = include
        o.exclude = exclude
        o.maxPages = maxPages
        o.maxFiles = maxFiles
        o.respectRobots = respectRobots
        o.parallel = parallel
        o.perHostDelay = Double(max(0, perHostDelayMs)) / 1000
        o.cookies = cookies
        return o
    }

    /// Copies the grabber's choices into the project (not cookies, not where files go).
    public mutating func setOptions(_ o: GrabberOptions) {
        startURL = (WebLink.parse(o.startURL.absoluteString) ?? o.startURL).absoluteString
        depth = o.depth
        scope = o.scope
        externalPagesOneLevel = o.externalPagesOneLevel
        filesFromOtherSites = o.filesFromOtherSites
        extensions = o.extensions.sorted()
        minSize = o.minSize
        maxSize = o.maxSize
        lookUpSizes = o.lookUpSizes
        include = o.include
        exclude = o.exclude
        maxPages = o.maxPages
        maxFiles = o.maxFiles
        respectRobots = o.respectRobots
        parallel = o.parallel
        perHostDelayMs = Int((o.perHostDelay * 1000).rounded())
    }

    /// The first scheduled time after the last run (or after the project was made, if it never ran); nil when there's
    /// no schedule. Missed runs (Mac off) are not repeated: one catch-up run, then the normal rhythm.
    public func nextRun(in zone: TimeZone = .current) -> Date? {
        let after = lastRun ?? created
        switch schedule.kind {
        case .everyHours:
            return after.addingTimeInterval(Double(min(max(schedule.hours, 1), 720)) * 3600)
        case .daily, .weekly:
            var calendar = Calendar(identifier: .gregorian)
            calendar.timeZone = zone
            let day0 = calendar.startOfDay(for: after)
            for d in 0...8 {
                guard let date = calendar.date(byAdding: .day, value: d, to: day0) else { continue }
                if schedule.kind == .weekly && !schedule.days.isEmpty &&
                    !schedule.days.contains(Weekday(calendarWeekday: calendar.component(.weekday, from: date))) { continue }
                // A time skipped by a clock change moves to the next valid time.
                guard let at = calendar.date(bySettingHour: schedule.time.hour, minute: schedule.time.minute,
                                             second: schedule.time.second, of: date) else { continue }
                if at > after { return at }
            }
            return nil
        case .off:
            return nil
        }
    }

    public func isDue(_ now: Date, in zone: TimeZone = .current) -> Bool {
        guard WebLink.parse(startURL) != nil, let next = nextRun(in: zone) else { return false }
        return next <= now
    }

    enum CodingKeys: String, CodingKey {
        case id = "Id", name = "Name", created = "Created", startURL = "StartUrl", depth = "Depth", scope = "Scope"
        case externalPagesOneLevel = "ExternalPagesOneLevel", filesFromOtherSites = "FilesFromOtherSites", extensions = "Extensions"
        case minSize = "MinSize", maxSize = "MaxSize", lookUpSizes = "LookUpSizes", include = "Include", exclude = "Exclude"
        case maxPages = "MaxPages", maxFiles = "MaxFiles", respectRobots = "RespectRobots", parallel = "Parallel"
        case perHostDelayMs = "PerHostDelayMs", folder = "Folder", queueID = "QueueId", category = "Category"
        case startDownloads = "StartDownloads", schedule = "Schedule", lastRun = "LastRun", lastResult = "LastResult", seen = "Seen"
    }

    /// Missing or null fields keep their defaults (like the Windows reader).
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        func v<T: Decodable>(_ key: CodingKeys) -> T? { (try? c.decodeIfPresent(T.self, forKey: key)) ?? nil }
        id = v(.id) ?? ""
        name = v(.name) ?? name
        created = v(.created) ?? created
        startURL = v(.startURL) ?? ""
        depth = v(.depth) ?? depth
        scope = v(.scope) ?? scope
        externalPagesOneLevel = v(.externalPagesOneLevel) ?? false
        filesFromOtherSites = v(.filesFromOtherSites) ?? true
        extensions = (v(.extensions) as [String?]?)?.compactMap { $0 } ?? []
        minSize = v(.minSize)
        maxSize = v(.maxSize)
        lookUpSizes = v(.lookUpSizes) ?? false
        include = (v(.include) as [String?]?)?.compactMap { $0 } ?? []
        exclude = (v(.exclude) as [String?]?)?.compactMap { $0 } ?? []
        maxPages = v(.maxPages) ?? maxPages
        maxFiles = v(.maxFiles) ?? maxFiles
        respectRobots = v(.respectRobots) ?? true
        parallel = v(.parallel) ?? parallel
        perHostDelayMs = v(.perHostDelayMs) ?? perHostDelayMs
        folder = v(.folder)
        queueID = v(.queueID)
        category = v(.category)
        startDownloads = v(.startDownloads) ?? false
        schedule = v(.schedule) ?? GrabberSchedule()
        lastRun = v(.lastRun)
        lastResult = v(.lastResult)
        seen = v(.seen) ?? SeenAddresses()
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(id, forKey: .id)
        try c.encode(name, forKey: .name)
        try c.encode(created, forKey: .created)
        try c.encode(startURL, forKey: .startURL)
        try c.encode(depth, forKey: .depth)
        try c.encode(scope, forKey: .scope)
        try c.encode(externalPagesOneLevel, forKey: .externalPagesOneLevel)
        try c.encode(filesFromOtherSites, forKey: .filesFromOtherSites)
        try c.encode(extensions, forKey: .extensions)
        try c.encodeIfPresent(minSize, forKey: .minSize)
        try c.encodeIfPresent(maxSize, forKey: .maxSize)
        try c.encode(lookUpSizes, forKey: .lookUpSizes)
        try c.encode(include, forKey: .include)
        try c.encode(exclude, forKey: .exclude)
        try c.encode(maxPages, forKey: .maxPages)
        try c.encode(maxFiles, forKey: .maxFiles)
        try c.encode(respectRobots, forKey: .respectRobots)
        try c.encode(parallel, forKey: .parallel)
        try c.encode(perHostDelayMs, forKey: .perHostDelayMs)
        try c.encodeIfPresent(folder, forKey: .folder)
        try c.encodeIfPresent(queueID, forKey: .queueID)
        try c.encodeIfPresent(category, forKey: .category)
        try c.encode(startDownloads, forKey: .startDownloads)
        try c.encode(schedule, forKey: .schedule)
        try c.encodeIfPresent(lastRun, forKey: .lastRun)
        try c.encodeIfPresent(lastResult, forKey: .lastResult)
        try c.encode(seen, forKey: .seen)
    }
}

extension GrabberSchedule {
    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(kind, forKey: .kind)
        try c.encode(time, forKey: .time)
        try c.encode(days, forKey: .days)
        try c.encode(hours, forKey: .hours)
    }
}

/// What one run of a project did.
public struct GrabberProjectRun: Equatable, Sendable {
    public var projectID: String
    public var projectName: String
    public var found: Int
    public var added: Int
    public var cancelled: Bool
    public var summary: String
    public var error: String?
}

/// Where a project's new files go (the app maps it to its folders, queues and categories).
public struct GrabberAddTarget: Equatable, Sendable {
    /// Nil = Haul's download folder (by category).
    public var folder: String?
    /// Nil = main queue.
    public var queueID: String?
    /// Nil = by file type.
    public var category: String?
    /// False = add them waiting in the queue.
    public var start: Bool

    public init(folder: String? = nil, queueID: String? = nil, category: String? = nil, start: Bool) {
        self.folder = folder
        self.queueID = queueID
        self.category = category
        self.start = start
    }
}

/// The app's download list, as the grabber projects need it.
public protocol GrabberDownloadList: Sendable {
    /// Addresses (text form, `URL.absoluteString`) of everything in the download list.
    func existingURLs() async -> Set<String>
    /// Adds the links (skipping any already in the list); returns the addresses actually added.
    func add(_ links: [LinkEntry], to target: GrabberAddTarget) async -> [String]
}

/// Saved grabber projects (port of the Windows `GrabberProjects`): list, save, rename, delete, and run them — by hand
/// or on their schedule. The app calls `tick(now:list:)` about once a minute; due projects run one after another and
/// add only files no earlier run has seen. One file per project: `<folder>/<id>.json`.
public final class GrabberProjects: @unchecked Sendable {
    /// Most file addresses remembered per project (the oldest are forgotten first).
    public static let maxSeen = 200_000

    public let folder: URL
    private let now: @Sendable () -> Date
    private let newGrabber: @Sendable (GrabberOptions) throws -> SiteGrabber
    private let lock = NSRecursiveLock()
    private var running = Set<String>()
    private var observers: [@Sendable (GrabberProjectRun) -> Void] = []

    /// The default folder: `$HAUL_DATA_DIR/Grabber projects`, else `~/Library/Application Support/Haul/Grabber projects`.
    public static var defaultFolder: URL {
        if let dir = ProcessInfo.processInfo.environment["HAUL_DATA_DIR"], !dir.isEmpty {
            return URL(fileURLWithPath: dir, isDirectory: true).appendingPathComponent("Grabber projects", isDirectory: true)
        }
        let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support")
        return support.appendingPathComponent("Haul/Grabber projects", isDirectory: true)
    }

    /// The app's one instance (default folder, system clock). The Grabber window and the periodic tick should both
    /// use it, so a project being run by the schedule isn't started twice.
    public static let shared = GrabberProjects()

    /// `newGrabber` makes the grabber for a run (tests pass one with a fake fetcher).
    public init(folder: URL? = nil, now: @escaping @Sendable () -> Date = { Date() },
                newGrabber: (@Sendable (GrabberOptions) throws -> SiteGrabber)? = nil) {
        self.folder = folder ?? Self.defaultFolder
        self.now = now
        self.newGrabber = newGrabber ?? { try SiteGrabber(options: $0) }
    }

    /// Called after every run (from a background task).
    public func onRunFinished(_ observer: @escaping @Sendable (GrabberProjectRun) -> Void) {
        lock.lock()
        observers.append(observer)
        lock.unlock()
    }

    private func path(for id: String) -> URL { folder.appendingPathComponent(FileNames.sanitize(id) + ".json") }

    static func encoder() -> JSONEncoder {
        let e = JSONEncoder()
        e.outputFormatting = [.prettyPrinted, .withoutEscapingSlashes]
        e.dateEncodingStrategy = .custom { date, encoder in
            var c = encoder.singleValueContainer()
            try c.encode(DotNetDate.format(date))
        }
        return e
    }

    static func decoder() -> JSONDecoder {
        let d = JSONDecoder()
        d.dateDecodingStrategy = .custom { decoder in
            let c = try decoder.singleValueContainer()
            let text = try c.decode(String.self)
            guard let date = DotNetDate.parse(text) else {
                throw DecodingError.dataCorruptedError(in: c, debugDescription: "Not a date: \(text)")
            }
            return date
        }
        return d
    }

    /// All saved projects, by name. Broken files are skipped.
    public func list() -> [GrabberProject] {
        guard let files = try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil) else { return [] }
        return files.filter { $0.pathExtension.lowercased() == "json" }.compactMap(Self.load)
            .sorted { $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending }
    }

    public func get(_ id: String) -> GrabberProject? { Self.load(path(for: id)) }

    private static func load(_ file: URL) -> GrabberProject? {
        guard let data = try? Data(contentsOf: file), let p = try? decoder().decode(GrabberProject.self, from: data),
              !p.id.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return nil }
        return p
    }

    /// Saves (creates or replaces) a project, atomically (a crash never leaves half a file).
    public func save(_ project: GrabberProject) throws {
        lock.lock()
        defer { lock.unlock() }
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try Self.encoder().encode(project).write(to: path(for: project.id), options: .atomic)
    }

    /// Reads the saved project, changes it and saves it, all under one lock, so changes from a window and a
    /// scheduled run never overwrite each other. Nil (nothing written) when the project was deleted.
    @discardableResult
    public func update(_ id: String, _ change: (inout GrabberProject) -> Void) -> GrabberProject? {
        lock.lock()
        defer { lock.unlock() }
        guard var p = get(id) else { return nil }
        change(&p)
        do { try save(p) } catch { return nil }
        return p
    }

    @discardableResult
    public func rename(_ id: String, to name: String) -> GrabberProject? {
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        return update(id) { $0.name = trimmed }
    }

    @discardableResult
    public func delete(_ id: String) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        let file = path(for: id)
        guard FileManager.default.fileExists(atPath: file.path) else { return false }
        return (try? FileManager.default.removeItem(at: file)) != nil
    }

    /// Projects whose scheduled time has come (and that aren't running now).
    public func dueProjects(_ now: Date, in zone: TimeZone = .current) -> [GrabberProject] {
        lock.lock()
        defer { lock.unlock() }
        return list().filter { $0.isDue(now, in: zone) && !running.contains($0.id) }
    }

    public func isRunning(_ id: String) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        return running.contains(id)
    }

    /// The periodic tick: runs every due project, one after another, and returns what each did.
    /// Safe to call again while a run is going on (running projects are skipped).
    public func tick(now: Date, list: GrabberDownloadList, zone: TimeZone = .current) async -> [GrabberProjectRun] {
        var runs: [GrabberProjectRun] = []
        for p in dueProjects(now, in: zone) {
            if Task.isCancelled { break }
            runs.append(await run(p, list: list))
        }
        return runs
    }

    /// Runs a project without any window: grabs, adds files no earlier run has seen (and that aren't in the download
    /// list already) to the project's target — started or waiting as the project says — then saves the project with
    /// the new seen addresses and the run time. Cancelling (the calling Task) adds nothing and leaves the project as
    /// it was. A project that was never saved only gets its run recorded in the returned value.
    public func run(_ project: GrabberProject, list: GrabberDownloadList) async -> GrabberProjectRun {
        let started: Bool = {
            lock.lock()
            defer { lock.unlock() }
            return running.insert(project.id).inserted
        }()
        guard started else {
            return GrabberProjectRun(projectID: project.id, projectName: project.name, found: 0, added: 0, cancelled: false, summary: "Already running.")
        }
        defer { endRun(project.id) }
        // Read the saved copy for the grab's choices; what the run learns is merged into a fresh copy at the end.
        let saved = get(project.id)
        let p = saved ?? project
        var newlySeen: [String] = []
        let run: GrabberProjectRun
        func stopped(_ found: Int) -> GrabberProjectRun {
            finish(GrabberProjectRun(projectID: p.id, projectName: p.name, found: found, added: 0, cancelled: true,
                                     summary: "Stopped before it finished; nothing was added."))
        }
        do {
            guard let options = p.toOptions() else { throw GrabberError.notWebStartPage }
            let result = try await newGrabber(options).run()
            if result.cancelled || Task.isCancelled { return stopped(result.files.count) }
            let fresh = result.files.filter { !p.seen.contains($0.url.absoluteString) }
            let inListBefore = await list.existingURLs()
            var addedURLs = Set<String>()
            if !fresh.isEmpty {
                addedURLs = Set(await list.add(fresh.map(\.linkEntry),
                                               to: GrabberAddTarget(folder: p.folder, queueID: p.queueID, category: p.category, start: p.startDownloads)))
            }
            // Seen = added now, or already in the download list. A file whose add failed is tried again next run.
            newlySeen = fresh.map(\.url.absoluteString).filter { addedURLs.contains($0) || inListBefore.contains($0) }
            let summary = "\(result.files.count.formatted()) file(s) found on \(result.pagesRead.formatted()) page(s); \(addedURLs.count.formatted()) new added."
            run = GrabberProjectRun(projectID: p.id, projectName: p.name, found: result.files.count, added: addedURLs.count, cancelled: false, summary: summary)
        } catch {
            if Task.isCancelled { return stopped(0) }
            run = GrabberProjectRun(projectID: p.id, projectName: p.name, found: 0, added: 0, cancelled: false,
                                    summary: "The run failed: " + error.localizedDescription, error: error.localizedDescription)
        }
        // Record the run even when it failed, so a broken site isn't retried every minute. Merge into the project as
        // saved now (renamed or edited meanwhile); a project deleted meanwhile stays deleted.
        let time = now()
        if saved != nil {
            update(p.id) { q in
                for u in newlySeen { q.seen.add(u) }
                q.seen.trim(to: Self.maxSeen)
                q.lastRun = time
                q.lastResult = run.summary
            }
        }
        return finish(run)
    }

    private func endRun(_ id: String) {
        lock.lock()
        running.remove(id)
        lock.unlock()
    }

    private func finish(_ run: GrabberProjectRun) -> GrabberProjectRun {
        lock.lock()
        let list = observers
        lock.unlock()
        for o in list { o(run) }
        return run
    }
}

/// .NET's `DateTimeOffset` JSON text: "2026-12-03T04:00:00+00:00", fractions up to 7 digits, "Z" accepted.
enum DotNetDate {
    static func format(_ date: Date, zone: TimeZone = .current) -> String {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = zone
        let c = calendar.dateComponents([.year, .month, .day, .hour, .minute, .second, .nanosecond], from: date)
        var s = String(format: "%04d-%02d-%02dT%02d:%02d:%02d", c.year ?? 0, c.month ?? 0, c.day ?? 0, c.hour ?? 0, c.minute ?? 0, c.second ?? 0)
        let ticks = Int((Double(c.nanosecond ?? 0) / 100).rounded())
        if ticks > 0 && ticks < 10_000_000 {
            var frac = String(format: "%07d", ticks)
            while frac.hasSuffix("0") { frac.removeLast() }
            s += "." + frac
        }
        let offset = zone.secondsFromGMT(for: date)
        s += String(format: "%@%02d:%02d", offset < 0 ? "-" : "+", abs(offset) / 3600, abs(offset) % 3600 / 60)
        return s
    }

    static func parse(_ text: String) -> Date? {
        let pattern = #"^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})(?::(\d{2})(?:\.(\d+))?)?(Z|[+-]\d{2}:?\d{2})?$"#
        guard let re = try? NSRegularExpression(pattern: pattern),
              let m = re.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)) else { return nil }
        func g(_ i: Int) -> String? { Range(m.range(at: i), in: text).map { String(text[$0]) } }
        var zone = TimeZone.current
        if let z = g(8) {
            if z == "Z" { zone = TimeZone(secondsFromGMT: 0)! } else {
                let digits = z.dropFirst().replacingOccurrences(of: ":", with: "")
                let seconds = (Int(digits.prefix(2)) ?? 0) * 3600 + (Int(digits.suffix(2)) ?? 0) * 60
                zone = TimeZone(secondsFromGMT: z.hasPrefix("-") ? -seconds : seconds) ?? zone
            }
        }
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = zone
        var c = DateComponents()
        c.year = Int(g(1)!); c.month = Int(g(2)!); c.day = Int(g(3)!); c.hour = Int(g(4)!); c.minute = Int(g(5)!)
        c.second = g(6).flatMap { Int($0) } ?? 0
        guard let base = calendar.date(from: c) else { return nil }
        let fraction = g(7).flatMap { Double("0." + $0) } ?? 0
        return base.addingTimeInterval(fraction)
    }
}
