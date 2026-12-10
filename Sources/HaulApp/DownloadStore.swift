import AppKit
import Foundation
import HaulCore
import UserNotifications

/// A link waiting for the user to confirm in the Add Download sheet (from the clipboard, the
/// browser extension, a haul:// link or the + button).
struct PendingAdd: Identifiable {
    let id = UUID()
    var url: String
    var headers: [String: String] = [:]
    var suggestedName: String?
    var fromBrowser = false
}

@MainActor
final class DownloadStore: ObservableObject {
    static let shared = DownloadStore()

    @Published private(set) var items: [DownloadItem] = []
    @Published private(set) var totalSpeed: Double = 0
    @Published var pendingAdd: PendingAdd?
    @Published var clipboardSuggestion: URL?

    private enum Job {
        case file(SegmentedDownload)
        case media(MediaDownload?)
    }

    private var jobs: [UUID: Job] = [:]
    private var tasks: [UUID: Task<Void, Never>] = [:]
    private var saveWork: DispatchWorkItem?
    private var sleepActivity: NSObjectProtocol?
    private var hadWorkSinceIdle = false
    private var scheduleTimer: Timer?
    private var lastScheduleRun: Date?
    /// Shared by every running download: Settings › Total speed limit.
    private let totalLimiter = SpeedLimiter()
    /// Each running download's own limit (shared by a video's video and audio streams).
    private var itemLimiters: [UUID: SpeedLimiter] = [:]
    private var defaultsObserver: NSObjectProtocol?

    private var storeURL: URL { Tools.supportDirectory.appendingPathComponent("downloads.json") }

    private init() {
        load()
        applyLimitSettings()
        // Limit changes in Settings apply to downloads that are already running.
        defaultsObserver = NotificationCenter.default.addObserver(
            forName: UserDefaults.didChangeNotification, object: nil, queue: .main) { _ in
            Task { @MainActor in DownloadStore.shared.applyLimitSettings() }
        }
        scheduleTimer = Timer.scheduledTimer(withTimeInterval: 30, repeats: true) { _ in
            Task { @MainActor in DownloadStore.shared.checkSchedule() }
        }
        pump()
    }

    // MARK: - Adding

    func addFile(url: URL, name: String, folder: URL, headers: [String: String] = [:], start: Bool = true,
                 connections: Int? = nil, speedLimitKB: Int? = nil) {
        var item = DownloadItem(kind: .file, url: url, title: name, folder: folder,
                                fileName: uniqueName(name, in: folder), status: start ? .queued : .scheduled,
                                headers: headers)
        item.connectionLimit = connections
        item.speedLimitKB = speedLimitKB
        items.insert(item, at: 0)
        changed()
        pump()
    }

    func addMedia(url: URL, title: String, option: QualityOption?, qualityID: String, folder: URL,
                  thumbnail: URL?, headers: [String: String] = [:], start: Bool = true,
                  connections: Int? = nil, speedLimitKB: Int? = nil) {
        var item = DownloadItem(kind: .media, url: url, title: title, folder: folder, status: start ? .queued : .scheduled,
                                headers: headers, qualityID: qualityID, qualityLabel: option?.label, thumbnail: thumbnail)
        item.connectionLimit = connections
        item.speedLimitKB = speedLimitKB
        item.total = option?.estimatedSize
        items.insert(item, at: 0)
        changed()
        pump()
    }

    /// Avoid two downloads writing to the same file name in the same folder.
    private func uniqueName(_ name: String, in folder: URL) -> String {
        let taken = Set(items.filter { $0.folder == folder && !($0.status == .completed) }.compactMap(\.fileName))
        var candidate = name
        var n = 1
        let base = (name as NSString).deletingPathExtension
        let ext = (name as NSString).pathExtension
        while taken.contains(candidate) || FileManager.default.fileExists(atPath: folder.appendingPathComponent(candidate).path) {
            candidate = ext.isEmpty ? "\(base) (\(n))" : "\(base) (\(n)).\(ext)"
            n += 1
        }
        return candidate
    }

    // MARK: - Controls

    func pause(_ id: UUID) {
        guard let index = indexOf(id),
              items[index].status.isActive || items[index].status == .queued || items[index].status == .scheduled else { return }
        switch jobs[id] {
        case .file(let engine): engine.pause()
        case .media(let job):
            if let job { job.pause() } else { tasks[id]?.cancel() }
        case nil: break
        }
        items[index].status = .paused
        changed()
    }

    func resume(_ id: UUID) {
        guard let index = indexOf(id), [.paused, .failed, .scheduled].contains(items[index].status) else { return }
        items[index].status = .queued
        items[index].error = nil
        changed()
        pump()
    }

    func remove(_ id: UUID, deleteFile: Bool = false) {
        guard let index = indexOf(id) else { return }
        let item = items[index]
        switch jobs[id] {
        case .file(let engine): engine.cancel()
        case .media(let job): job?.pause(); tasks[id]?.cancel()
        case nil:
            if item.kind == .file, item.status != .completed, let name = item.fileName {
                // Remove partial data of a paused download.
                let dest = item.folder.appendingPathComponent(name)
                try? FileManager.default.removeItem(at: dest.appendingPathExtension("haul"))
                try? FileManager.default.removeItem(at: dest.appendingPathExtension("haul-state"))
            }
        }
        if deleteFile, let saved = item.savedPath {
            try? FileManager.default.trashItem(at: saved, resultingItemURL: nil)
        }
        jobs[id] = nil
        tasks[id] = nil
        itemLimiters[id] = nil
        items.remove(at: index)
        changed()
        pump()
    }

    func pauseAll() { items.filter { $0.status.isActive || $0.status == .queued }.forEach { pause($0.id) } }
    func resumeAll() { items.filter { [.paused, .failed].contains($0.status) }.forEach { resume($0.id) } }
    func clearCompleted() {
        items.removeAll { $0.status == .completed }
        changed()
    }

    func startScheduledNow() {
        for i in items.indices where items[i].status == .scheduled { items[i].status = .queued }
        changed()
        pump()
    }

    func reveal(_ item: DownloadItem) {
        if let saved = item.savedPath, FileManager.default.fileExists(atPath: saved.path) {
            NSWorkspace.shared.activateFileViewerSelecting([saved])
        } else {
            NSWorkspace.shared.open(item.folder)
        }
    }

    func open(_ item: DownloadItem) {
        if let saved = item.savedPath { NSWorkspace.shared.open(saved) }
    }

    /// Before quitting: stop everything so progress is saved and resumes next launch.
    func prepareForQuit() {
        for (id, job) in jobs {
            switch job {
            case .file(let engine): engine.pause()
            case .media(let media): media?.pause()
            }
            if let index = indexOf(id) { items[index].status = .queued }
        }
        saveNow()
    }

    // MARK: - Scheduling

    private func pump() {
        let limit = max(1, Prefs.d.integer(forKey: Prefs.maxSimultaneous))
        var slots = limit - jobs.count
        for item in items.reversed() where slots > 0 && item.status == .queued && jobs[item.id] == nil {
            if serverIsFull(for: item) { continue }   // waits until a download from that server ends
            start(item.id)
            slots -= 1
        }
        updateSleepPrevention()
        if jobs.isEmpty {
            if hadWorkSinceIdle, !items.contains(where: { $0.status == .queued }) {
                hadWorkSinceIdle = false
                if Prefs.d.string(forKey: Prefs.whenDone) == "sleep" { sleepMac() }
            }
        } else {
            hadWorkSinceIdle = true
        }
    }

    /// Settings › Max connections per server: don't start another download from a server whose
    /// connections are all in use (every download needs at least one).
    private func serverIsFull(for item: DownloadItem) -> Bool {
        let cap = ConnectionGate.shared.maxPerHost
        guard cap > 0, item.kind == .file, let host = item.url.host?.lowercased() else { return false }
        let running = items.filter { jobs[$0.id] != nil && $0.kind == .file && $0.url.host?.lowercased() == host }.count
        return max(running, ConnectionGate.shared.inUse(host: host)) >= cap
    }

    /// Applies the speed and connection settings, including to downloads already running.
    private func applyLimitSettings() {
        totalLimiter.bytesPerSecond = Int64(max(0, Prefs.d.integer(forKey: Prefs.totalSpeedLimitKB))) * 1000
        let cap = max(0, Prefs.d.integer(forKey: Prefs.maxConnectionsPerServer))
        let capChanged = cap != ConnectionGate.shared.maxPerHost
        ConnectionGate.shared.maxPerHost = cap
        for (id, limiter) in itemLimiters {
            if let item = items.first(where: { $0.id == id }) { limiter.bytesPerSecond = speedLimit(for: item) }
        }
        if capChanged { pump() }
    }

    /// Bytes per second for one download: its own setting from the Add dialog, else Settings. 0 = none.
    private func speedLimit(for item: DownloadItem) -> Int64 {
        Int64(max(0, item.speedLimitKB ?? Prefs.d.integer(forKey: Prefs.speedLimitKB))) * 1000
    }

    private func checkSchedule() {
        guard Prefs.d.bool(forKey: Prefs.scheduleEnabled) else { return }
        let seconds = Prefs.d.integer(forKey: Prefs.scheduleTime)
        let cal = Calendar.current
        let now = Date()
        let startOfDay = cal.startOfDay(for: now)
        let target = startOfDay.addingTimeInterval(TimeInterval(seconds))
        // Fire once, within a few minutes after the chosen time.
        guard now >= target, now.timeIntervalSince(target) < 300 else { return }
        if let last = lastScheduleRun, cal.isDate(last, inSameDayAs: now) { return }
        lastScheduleRun = now
        startScheduledNow()
    }

    private func sleepMac() {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/pmset")
        p.arguments = ["sleepnow"]
        try? p.run()
    }

    private func updateSleepPrevention() {
        if !jobs.isEmpty, sleepActivity == nil {
            sleepActivity = ProcessInfo.processInfo.beginActivity(
                options: [.idleSystemSleepDisabled, .suddenTerminationDisabled], reason: "Downloading files")
        } else if jobs.isEmpty, let activity = sleepActivity {
            ProcessInfo.processInfo.endActivity(activity)
            sleepActivity = nil
        }
    }

    // MARK: - Running a download

    private func start(_ id: UUID) {
        guard let index = indexOf(id) else { return }
        let item = items[index]
        items[index].error = nil
        let folder = folderFor(item)
        let connections = max(1, item.connectionLimit ?? Prefs.d.integer(forKey: Prefs.connections))
        let adaptive = Prefs.d.bool(forKey: Prefs.adaptiveConnections)
        let limiter = SpeedLimiter(bytesPerSecond: speedLimit(for: item))
        itemLimiters[id] = limiter

        switch item.kind {
        case .file:
            guard let name = item.fileName else { return }
            var options = SegmentedDownload.Options()
            options.connections = connections
            options.adaptive = adaptive
            options.headers = item.headers
            options.limiters = [limiter, totalLimiter]
            options.connectionGate = .shared
            options.startConnections = HostMemory.connections(for: item.url)
            let engine = SegmentedDownload(url: item.url, destination: folder.appendingPathComponent(name), options: options)
            engine.onProgress = { p in
                Task { @MainActor in DownloadStore.shared.apply(p, to: id) }
            }
            jobs[id] = .file(engine)
            items[index].status = .downloading
            tasks[id] = Task { @MainActor in
                do {
                    let saved = try await engine.run()
                    // Only the adaptive ramp learns anything about the server.
                    if adaptive { HostMemory.remember(engine.bestConnections, for: item.url) }
                    self.finished(id, at: saved)
                } catch {
                    self.stopped(id, error: error)
                }
            }

        case .media:
            jobs[id] = .media(nil)
            items[index].status = .fetching
            items[index].phaseNote = "Looking up the video…"
            tasks[id] = Task { @MainActor in
                do {
                    let info = try await MediaDownload.fetchInfo(url: item.url)
                    try Task.checkCancellation()
                    let choices = QualityPicker.options(for: info)
                    guard let option = choices.first(where: { $0.id == item.qualityID })
                        ?? QualityPicker.match(item.qualityID ?? "", in: choices)
                        ?? QualityPicker.defaultOption(choices) else {
                        throw HaulError.tool("No downloadable formats on this page.")
                    }
                    let job = MediaDownload(info: info, option: option, directory: folder, connections: connections)
                    job.adaptive = adaptive
                    job.limiters = [limiter, self.totalLimiter]
                    job.connectionGate = .shared
                    job.startConnections = HostMemory.connections(for: option.video?.url.flatMap(URL.init(string:)) ?? item.url)
                    job.onProgress = { p in
                        Task { @MainActor in DownloadStore.shared.apply(p, to: id) }
                    }
                    guard self.jobs[id] != nil, let i = self.indexOf(id), self.items[i].status == .fetching else {
                        throw HaulError.paused   // paused or removed while looking up
                    }
                    self.jobs[id] = .media(job)
                    self.items[i].title = info.displayTitle
                    self.items[i].qualityID = option.id
                    self.items[i].qualityLabel = option.label
                    self.items[i].total = option.estimatedSize
                    self.items[i].status = .downloading
                    self.items[i].phaseNote = nil
                    if let thumb = info.thumbnail { self.items[i].thumbnail = URL(string: thumb) }
                    let saved = try await job.run()
                    self.finished(id, at: saved)
                } catch is CancellationError {
                    self.stopped(id, error: HaulError.paused)
                } catch {
                    self.stopped(id, error: error)
                }
            }
        }
        changed()
    }

    private func folderFor(_ item: DownloadItem) -> URL {
        guard Prefs.d.bool(forKey: Prefs.sortIntoFolders) else { return item.folder }
        return item.folder.appendingPathComponent(item.category.title, isDirectory: true)
    }

    fileprivate func apply(_ p: DownloadProgress, to id: UUID) {
        guard let i = indexOf(id), items[i].status == .downloading else { return }
        items[i].received = p.received
        items[i].total = p.total
        items[i].speed = p.bytesPerSecond
        items[i].eta = p.eta
        items[i].connections = p.activeConnections
        items[i].segments = p.segments
        updateTotalSpeed()
    }

    fileprivate func apply(_ p: MediaDownload.Progress, to id: UUID) {
        guard let i = indexOf(id), items[i].status == .downloading || items[i].status == .merging else { return }
        switch p.phase {
        case .downloading:
            items[i].received = p.received
            if let total = p.total { items[i].total = total }
            items[i].speed = p.bytesPerSecond
            items[i].eta = p.eta
            items[i].connections = p.connections
            items[i].phaseNote = nil
        case .merging, .converting:
            items[i].status = .merging
            items[i].speed = 0
            items[i].eta = nil
            items[i].connections = 0
            items[i].phaseNote = p.phase == .merging ? "Joining video and audio…" : "Converting to MP3…"
        }
        updateTotalSpeed()
    }

    private func updateTotalSpeed() {
        totalSpeed = items.filter { $0.status == .downloading }.reduce(0) { $0 + $1.speed }
    }

    private func finished(_ id: UUID, at saved: URL) {
        jobs[id] = nil
        tasks[id] = nil
        itemLimiters[id] = nil
        if let i = indexOf(id) {
            items[i].status = .completed
            items[i].savedPath = saved
            items[i].fileName = saved.lastPathComponent
            items[i].completed = Date()
            items[i].speed = 0
            items[i].eta = nil
            items[i].connections = 0
            items[i].phaseNote = nil
            if let size = try? FileManager.default.attributesOfItem(atPath: saved.path)[.size] as? Int64 {
                items[i].total = size
                items[i].received = size
            }
            FileMarks.mark(saved, from: items[i].url, referrer: items[i].headers["Referer"])
            notify(title: "Download complete", body: saved.lastPathComponent)
        }
        updateTotalSpeed()
        changed()
        pump()
    }

    private func stopped(_ id: UUID, error: Error) {
        jobs[id] = nil
        tasks[id] = nil
        itemLimiters[id] = nil
        if let i = indexOf(id) {
            items[i].speed = 0
            items[i].eta = nil
            items[i].connections = 0
            items[i].phaseNote = nil
            if items[i].status == .paused || items[i].status == .queued
                || (error as? HaulError) == .paused || (error as? HaulError) == .cancelled {
                // Quitting sets queued so it resumes next launch; otherwise the user paused it.
                if items[i].status != .queued { items[i].status = .paused }
            } else {
                items[i].status = .failed
                items[i].error = error.localizedDescription
                notify(title: "Download failed", body: "\(items[i].displayName): \(error.localizedDescription)")
            }
        }
        updateTotalSpeed()
        changed()
        pump()
    }

    private func notify(title: String, body: String) {
        guard Prefs.d.bool(forKey: Prefs.notifyOnComplete), Bundle.main.bundleIdentifier != nil else { return }
        let content = UNMutableNotificationContent()
        content.title = title
        content.body = body
        UNUserNotificationCenter.current().add(UNNotificationRequest(identifier: UUID().uuidString, content: content, trigger: nil))
    }

    private func indexOf(_ id: UUID) -> Int? { items.firstIndex { $0.id == id } }

    // MARK: - Saving

    private func changed() {
        saveWork?.cancel()
        let work = DispatchWorkItem { Task { @MainActor in DownloadStore.shared.saveNow() } }
        saveWork = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 1, execute: work)
    }

    func saveNow() {
        try? FileManager.default.createDirectory(at: Tools.supportDirectory, withIntermediateDirectories: true)
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        if let data = try? encoder.encode(items) { try? data.write(to: storeURL, options: .atomic) }
    }

    private func load() {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        guard let data = try? Data(contentsOf: storeURL),
              var loaded = try? decoder.decode([DownloadItem].self, from: data) else { return }
        for i in loaded.indices where loaded[i].status.isActive {
            loaded[i].status = .queued   // was running when the app quit: carry on
        }
        items = loaded
    }
}

/// Remembers how many connections worked best for each site, so the next download from the
/// same site starts at full speed instead of ramping up again.
enum HostMemory {
    private static let key = "hostConnections"

    static func connections(for url: URL) -> Int? {
        guard let host = url.host else { return nil }
        let value = (UserDefaults.standard.dictionary(forKey: key)?[host] as? Int) ?? 0
        return value > 0 ? value : nil
    }

    static func remember(_ connections: Int, for url: URL) {
        guard let host = url.host, connections > 0 else { return }
        var all = UserDefaults.standard.dictionary(forKey: key) ?? [:]
        all[host] = connections
        UserDefaults.standard.set(all, forKey: key)
    }
}

/// Marks finished files the way Safari does: macOS checks them for malware before they open
/// (quarantine) and Finder shows where they came from.
enum FileMarks {
    static func mark(_ file: URL, from source: URL, referrer: String?) {
        let quarantine = String(format: "0081;%08x;Haul;%@", Int(Date().timeIntervalSince1970), UUID().uuidString)
        _ = quarantine.withCString { setxattr(file.path, "com.apple.quarantine", $0, strlen($0), 0, 0) }

        let sources = [source.absoluteString] + (referrer.map { [$0] } ?? [])
        if let plist = try? PropertyListSerialization.data(fromPropertyList: sources, format: .binary, options: 0) {
            _ = plist.withUnsafeBytes {
                setxattr(file.path, "com.apple.metadata:kMDItemWhereFroms", $0.baseAddress, plist.count, 0, 0)
            }
        }
    }
}
