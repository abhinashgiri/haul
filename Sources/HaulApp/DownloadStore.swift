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

    /// Newest first. A queue's start order is the reverse (oldest first); see `queueOrder`.
    @Published private(set) var items: [DownloadItem] = []
    @Published private(set) var totalSpeed: Double = 0
    @Published var pendingAdd: PendingAdd?
    @Published var clipboardSuggestion: URL?
    /// While the download quota holds: when downloads start again (nil = no quota wait).
    @Published private(set) var quotaUntil: Date?

    private enum Job {
        case file(SegmentedDownload)
        case media(MediaDownload?)
    }

    private var jobs: [UUID: Job] = [:]
    private var tasks: [UUID: Task<Void, Never>] = [:]
    private var saveWork: DispatchWorkItem?
    private var sleepActivity: NSObjectProtocol?
    private var housekeeping: Timer?
    /// Shared by every running download: Settings › Total speed limit.
    private let totalLimiter = SpeedLimiter()
    /// Each running download's own limit (shared by a video's video and audio streams).
    private var itemLimiters: [UUID: SpeedLimiter] = [:]
    private var defaultsObserver: NSObjectProtocol?
    /// Which queues' "when done" runs, and when (only once nothing anywhere is running or waiting).
    private var whenDone = WhenDoneTracker()
    // Download quota: bytes counted in the current window, and what each running download had reported.
    private var quotaWindowStart: Date?
    private var quotaBytes: Int64 = 0
    private var lastReceived: [UUID: Int64] = [:]

    private var queues: QueueStore { .shared }
    private var storeURL: URL { Tools.supportDirectory.appendingPathComponent("downloads.json") }
    /// Suffix of the file a new version downloads to while the old file stays usable.
    static let updateSuffix = ".haul-update"

    private init() {
        load()
        applyLimitSettings()
        // Limit changes in Settings apply to downloads that are already running.
        defaultsObserver = NotificationCenter.default.addObserver(
            forName: UserDefaults.didChangeNotification, object: nil, queue: .main) { _ in
            Task { @MainActor in DownloadStore.shared.applyLimitSettings() }
        }
        // Automatic retries and the end of a quota wait.
        let timer = Timer(timeInterval: 1, repeats: true) { _ in
            Task { @MainActor in DownloadStore.shared.tick() }
        }
        RunLoop.main.add(timer, forMode: .common)
        housekeeping = timer
        pump()
    }

    // MARK: - Adding

    /// Adds a file download. When a file with that name already exists in the folder, `ifExists` (or Settings ›
    /// "When a file already exists"; "Ask" saves under a new name, nothing asks here) decides: a free name
    /// "file (2).ext", replace it once the new one is complete, or skip. A password in `url` goes to the Keychain once
    /// the download is really added (`NetworkSettings.storableLink`), never into the list. Returns the new item's id,
    /// or nil when skipped (or when the Keychain refused the password; an alert says so).
    @discardableResult
    func addFile(url: URL, name: String, folder: URL, headers: [String: String] = [:], start: Bool = true,
                 connections: Int? = nil, speedLimitKB: Int? = nil, queueID: String? = nil,
                 keepInSync: Bool = false, ifExists: FileExistsChoice? = nil) -> UUID? {
        var fileName = name
        var replace: ReplaceMode?
        let dir = effectiveFolder(folder, forName: name)
        let onDisk = FileManager.default.fileExists(atPath: dir.appendingPathComponent(name).path)
        if onDisk, !nameTakenInList(name, folder: folder) {
            switch ifExists ?? FileExistsChoice.fromSettings {
            case .skip: return nil
            case .overwrite: replace = .overwrite
            case .rename: fileName = uniqueName(name, in: folder)
            }
        } else {
            fileName = uniqueName(name, in: folder)
        }
        // Only now (added for sure, and nothing in between can prune it): the password to the Keychain.
        let stored: URL
        do { stored = try NetworkSettings.shared.storableLink(url) } catch {
            NetworkSettings.reportKeychainFailure()
            return nil
        }
        var item = DownloadItem(kind: .file, url: stored, title: fileName, folder: folder,
                                fileName: fileName, status: start ? .queued : .scheduled, headers: headers)
        item.connectionLimit = connections
        item.speedLimitKB = speedLimitKB
        item.queueID = validQueue(queueID)
        item.replace = replace
        if keepInSync { item.sync = SyncInfo() }
        items.insert(item, at: 0)
        changed()
        pump()
        return item.id
    }

    @discardableResult
    func addMedia(url: URL, title: String, option: QualityOption?, qualityID: String, folder: URL,
                  thumbnail: URL?, headers: [String: String] = [:], start: Bool = true,
                  connections: Int? = nil, speedLimitKB: Int? = nil, queueID: String? = nil) -> UUID {
        var item = DownloadItem(kind: .media, url: url, title: title, folder: folder, status: start ? .queued : .scheduled,
                                headers: headers, qualityID: qualityID, qualityLabel: option?.label, thumbnail: thumbnail)
        item.connectionLimit = connections
        item.speedLimitKB = speedLimitKB
        item.queueID = validQueue(queueID)
        item.total = option?.estimatedSize
        items.insert(item, at: 0)
        changed()
        pump()
        return item.id
    }

    private func validQueue(_ id: String?) -> String? {
        guard let id, id != DownloadQueue.mainID, queues.queue(id) != nil else { return nil }
        return id
    }

    /// The folder a file actually goes to (Settings › Sort into folders by type).
    private func effectiveFolder(_ folder: URL, forName name: String) -> URL {
        guard Prefs.d.bool(forKey: Prefs.sortIntoFolders) else { return folder }
        return folder.appendingPathComponent(FileCategory.forFile(named: name).title, isDirectory: true)
    }

    private func nameTakenInList(_ name: String, folder: URL) -> Bool {
        items.contains { $0.folder == folder && $0.status != .completed && $0.fileName == name }
    }

    /// A name no unfinished download in the list and no file in the folder has: "file (2).ext", "file (3).ext"…
    private func uniqueName(_ name: String, in folder: URL) -> String {
        let taken = Set(items.filter { $0.folder == folder && $0.status != .completed }.compactMap(\.fileName))
        let dir = effectiveFolder(folder, forName: name)
        let base = (name as NSString).deletingPathExtension
        let ext = (name as NSString).pathExtension
        var candidate = name
        var n = 2
        while taken.contains(candidate) || FileManager.default.fileExists(atPath: dir.appendingPathComponent(candidate).path) {
            candidate = ext.isEmpty ? "\(base) (\(n))" : "\(base) (\(n)).\(ext)"
            n += 1
        }
        return candidate
    }

    // MARK: - Controls (one item)

    func pause(_ id: UUID) {
        guard let index = indexOf(id) else { return }
        let status = items[index].status
        if status.isActive || status == .queued || status == .scheduled {
            halt(id)
            items[index].status = .paused
        } else if items[index].waitingToRetry {
            items[index].status = .paused   // stops the automatic tries
        } else { return }
        resetRetries(index)
        changed()
        pump()
    }

    func resume(_ id: UUID) {
        guard let index = indexOf(id), [.paused, .failed, .scheduled].contains(items[index].status) else { return }
        items[index].status = .queued
        items[index].error = nil
        resetRetries(index)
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
            if item.kind == .file, item.status != .completed || item.replace != nil { deletePartialFiles(of: item) }
        }
        if deleteFile, let saved = item.savedPath {
            try? FileManager.default.trashItem(at: saved, resultingItemURL: nil)
        }
        jobs[id] = nil
        tasks[id] = nil
        itemLimiters[id] = nil
        lastReceived[id] = nil
        items.remove(at: index)
        changed()
        pump()
    }

    /// "Redownload": downloads the file again from the start. A finished file stays until the new copy is complete
    /// and is then replaced in one step; an unfinished one starts over (its partial data is dropped).
    func redownload(_ id: UUID) {
        guard let i = indexOf(id) else { return }
        let hadFile = items[i].status == .completed || items[i].replace != nil
        if jobs[id] != nil {
            items[i].status = .queued   // so the stopped job doesn't count as paused; it restarts when it has ended
            switch jobs[id] {
            case .file(let engine): engine.cancel()
            case .media(let job): job?.pause(); tasks[id]?.cancel()
            case nil: break
            }
        } else if items[i].kind == .file, items[i].status != .completed || items[i].replace != nil {
            deletePartialFiles(of: items[i])
        }
        if hadFile {
            if let saved = items[i].savedPath, FileManager.default.fileExists(atPath: saved.path) {
                items[i].replace = .overwrite
                if items[i].kind == .file { items[i].fileName = saved.lastPathComponent }
            } else {
                items[i].replace = nil
                items[i].savedPath = nil
            }
        }
        items[i].status = .queued
        items[i].error = nil
        items[i].received = 0
        items[i].segments = []
        items[i].completed = nil
        resetRetries(i)
        changed()
        pump()
    }

    // MARK: - Controls (several items, for the list's selection)

    func pause(_ ids: Set<UUID>) { ordered(ids).forEach { pause($0) } }
    func resume(_ ids: Set<UUID>) { ordered(ids).forEach { resume($0) } }
    func redownload(_ ids: Set<UUID>) { ordered(ids).forEach { redownload($0) } }
    func remove(_ ids: Set<UUID>, deleteFile: Bool = false) { ids.forEach { remove($0, deleteFile: deleteFile) } }

    /// Ids in queue start order, so resuming several keeps their order.
    private func ordered(_ ids: Set<UUID>) -> [UUID] { items.reversed().map(\.id).filter { ids.contains($0) } }

    func pauseAll() { items.filter { $0.status.isActive || $0.status == .queued || $0.waitingToRetry }.forEach { pause($0.id) } }
    func resumeAll() { items.filter { [.paused, .failed].contains($0.status) }.forEach { resume($0.id) } }
    func clearCompleted() {
        items.removeAll { $0.status == .completed && $0.replace == nil }
        changed()
    }

    func startScheduledNow() {
        for i in items.indices where items[i].status == .scheduled { items[i].status = .queued }
        changed()
        pump()
    }

    // MARK: - Queues

    /// A queue's downloads in start order (first to start on top).
    func queueOrder(_ queueID: String) -> [DownloadItem] { items.reversed().filter { $0.queueKey == queueID } }

    /// True while the queue has something running or waiting to start.
    func isQueueRunning(_ queueID: String) -> Bool {
        items.contains { $0.queueKey == queueID && (jobs[$0.id] != nil || $0.status == .queued || $0.waitingToRetry) }
    }

    func moveToQueue(_ ids: Set<UUID>, queueID: String) {
        let target = validQueue(queueID)
        for i in items.indices where ids.contains(items[i].id) { items[i].queueID = target }
        changed()
        pump()
    }

    /// Moves a download one place earlier (`up`) or later in its queue's start order.
    func moveInQueue(_ id: UUID, up: Bool) {
        guard let i = indexOf(id) else { return }
        let q = items[i].queueKey
        // Start order is the reverse of `items`: earlier = a higher index.
        let others = up ? Array(items.indices.filter { $0 > i }) : Array(items.indices.filter { $0 < i }.reversed())
        guard let j = others.first(where: { items[$0].queueKey == q && items[$0].status != .completed }) else { return }
        items.swapAt(i, j)
        changed()
    }

    /// "Start queue" by hand: its waiting, paused and failed downloads become queued (like IDM). By its schedule
    /// (`scheduled`): only those waiting for the queue (Scheduled) and failed ones waiting to be tried again; what the
    /// user paused, or what failed for good, stays as it is.
    func startQueue(_ queueID: String, scheduled: Bool = false) {
        for i in items.indices where items[i].queueKey == queueID
            && (scheduled ? items[i].status == .scheduled || items[i].waitingToRetry
                          : [.scheduled, .paused, .failed].contains(items[i].status)) {
            items[i].status = .queued
            items[i].error = nil
            resetRetries(i)
        }
        changed()
        pump()
    }

    /// "Stop queue": its running and queued downloads wait (Scheduled) until it starts again. No automatic tries,
    /// and its "when done" doesn't run.
    func stopQueue(_ queueID: String) {
        for i in items.indices where items[i].queueKey == queueID {
            if items[i].status.isActive || items[i].status == .queued {
                halt(items[i].id)
                items[i].status = .scheduled
                items[i].phaseNote = nil
            }
            if items[i].retryAt != nil { items[i].retryAt = nil }
        }
        whenDone.forget(queue: queueID)
        changed()
        pump()
    }

    /// Deletes a user queue; its downloads move to the main queue.
    func deleteQueue(_ queueID: String) {
        guard queueID != DownloadQueue.mainID else { return }
        for i in items.indices where items[i].queueID == queueID { items[i].queueID = nil }
        queues.remove(queueID)
        whenDone.forget(queue: queueID)
        changed()
        pump()
    }

    // MARK: - Keep up to date (synchronization)

    /// Turns "Keep this file up to date" on or off (files only). What earlier checks found is kept.
    func setSync(_ ids: Set<UUID>, enabled: Bool, intervalMinutes: Int? = nil) {
        for i in items.indices where ids.contains(items[i].id) && items[i].kind == .file {
            if enabled {
                var s = items[i].sync ?? SyncInfo()
                s.enabled = true
                if let intervalMinutes { s.intervalMinutes = intervalMinutes > 0 ? intervalMinutes : nil }
                items[i].sync = s
            } else {
                items[i].sync = nil
            }
        }
        changed()
    }

    /// Records a synchronization check. When the file changed, the new version is queued: it downloads like any
    /// other (queue limits apply) and replaces the file in one step when complete.
    func applySyncCheck(_ id: UUID, verdict: SyncCheckVerdict, result: String, remote: RemoteInfo?) {
        guard let i = indexOf(id), var sync = items[i].sync, sync.enabled,
              items[i].status == .completed, items[i].replace == nil else { return }
        sync.lastChecked = Date()
        sync.lastResult = result
        sync.lastCheckFailed = verdict == .failed || verdict == .unknown
        items[i].sync = sync
        if let remote, verdict == .unchanged {
            // First check of a file downloaded without validators: remember them now.
            if items[i].etag == nil { items[i].etag = remote.etag }
            if items[i].lastModified == nil { items[i].lastModified = remote.lastModified }
        }
        if verdict == .changed {
            items[i].replace = .syncUpdate
            if let saved = items[i].savedPath { items[i].fileName = saved.lastPathComponent }
            items[i].status = .queued
            items[i].received = 0
            items[i].segments = []
            items[i].error = nil
            if let size = remote?.size { items[i].total = size }
            resetRetries(i)
        }
        changed()
        if verdict == .changed { pump() }
    }

    // MARK: - Finder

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
        for id in jobs.keys {
            halt(id)
            if let index = indexOf(id) { items[index].status = .queued }
        }
        saveNow()
    }

    // MARK: - Queue engine

    /// Starts as many queued downloads as "files at a time", per-queue limits and the per-server cap allow.
    /// `afterCompletion`: called because a download finished or failed for good (a queue's "when done" may run).
    private func pump(afterCompletion: Bool = false) {
        if quotaHolds() {
            let note = Self.quotaNote(quotaUntil ?? Date())
            for i in items.indices where items[i].status == .queued && jobs[items[i].id] == nil && items[i].phaseNote != note {
                items[i].phaseNote = note
            }
        } else {
            let running = items.filter { jobs[$0.id] != nil }
                .map { QueueSlots.Running(queueID: $0.queueKey, host: $0.kind == .file ? $0.host : nil) }
            let candidates = items.reversed().filter { $0.status == .queued && jobs[$0.id] == nil }
                .map { QueueSlots.Candidate(id: $0.id, queueID: $0.queueKey, host: $0.kind == .file ? $0.host : nil) }
            let picked = QueueSlots.pick(
                candidates: candidates, running: running,
                globalLimit: Prefs.d.integer(forKey: Prefs.maxSimultaneous),
                queueLimit: { [queues] in queues.queue($0)?.maxSimultaneous ?? 0 },
                perServerCap: ConnectionGate.shared.maxPerHost,
                connectionsInUse: { ConnectionGate.shared.inUse(host: $0) })
            picked.forEach(start)
            // Something started: a sleep / shut-down countdown no longer applies.
            if !picked.isEmpty { SystemActions.cancelCountdown() }
        }
        updateSleepPrevention()
        checkQueuesDone(afterCompletion)
    }

    /// A queue that finished something and now has nothing running, waiting or about to be retried is done; its
    /// "when done" runs once nothing anywhere (other queues, manual downloads) is running, queued or waiting to retry.
    /// A queue that went idle because the user paused or stopped its downloads only forgets. Sync updates don't count
    /// (`WhenDoneTracker`). Several queues done at once: the strongest action (shut down > sleep > quit) runs once.
    private func checkQueuesDone(_ afterCompletion: Bool) {
        let activity = items.map {
            WhenDoneActivity(queueID: $0.queueKey, running: jobs[$0.id] != nil,
                             waiting: $0.status == .queued || $0.waitingToRetry, isSyncUpdate: $0.replace == .syncUpdate)
        }
        let due = whenDone.check(activity, afterCompletion: afterCompletion)
        let acting = due.compactMap { queues.queue($0) }.filter { $0.whenDone != .nothing }
        let rank: [WhenDoneAction: Int] = [.nothing: 0, .quit: 1, .sleep: 2, .shutdown: 3]
        guard let strongest = acting.max(by: { rank[$0.whenDone, default: 0] < rank[$1.whenDone, default: 0] }) else { return }
        SystemActions.whenDone(strongest.whenDone, queueNames: acting.map(\.name))
    }

    /// Stops a download's engine (keeps its partial data). The caller sets the status it should end in.
    private func halt(_ id: UUID) {
        switch jobs[id] {
        case .file(let engine): engine.pause()
        case .media(let job):
            if let job { job.pause() } else { tasks[id]?.cancel() }
        case nil: break
        }
    }

    private func resetRetries(_ index: Int) {
        items[index].retryCount = nil
        items[index].retryAt = nil
    }

    /// Once a second: failed downloads whose retry time has come go back in the queue; the quota wait ends.
    private func tick() {
        let now = Date()
        var any = false
        for i in items.indices where items[i].waitingToRetry && (items[i].retryAt ?? now) <= now {
            items[i].retryAt = nil   // retryCount stays, so the next failure counts on (3/5…)
            items[i].status = .queued
            items[i].error = nil
            any = true
        }
        if let until = quotaUntil, now >= until || !Prefs.d.bool(forKey: Prefs.quotaEnabled) {
            liftQuota()
            any = true
        }
        if any {
            changed()
            pump()
        }
    }

    // MARK: - Download quota

    static func quotaNote(_ until: Date) -> String {
        "Quota reached, resumes at \(until.formatted(date: .omitted, time: .shortened))"
    }

    private func quotaHolds() -> Bool {
        guard let until = quotaUntil else { return false }
        if !Prefs.d.bool(forKey: Prefs.quotaEnabled) || Date() >= until { liftQuota(); return false }
        return true
    }

    private func liftQuota() {
        guard quotaUntil != nil else { return }
        quotaUntil = nil
        quotaWindowStart = nil
        quotaBytes = 0
        for i in items.indices where items[i].status == .queued && items[i].phaseNote != nil { items[i].phaseNote = nil }
    }

    /// Counts what arrived since the last report; reaching the quota stops every download until the window ends.
    private func countForQuota(_ id: UUID, received: Int64) {
        let previous = lastReceived[id] ?? received
        lastReceived[id] = received
        let delta = received - previous
        guard Prefs.d.bool(forKey: Prefs.quotaEnabled), delta > 0 else { return }
        let now = Date()
        let window = TimeInterval(max(1, Prefs.d.integer(forKey: Prefs.quotaMinutes)) * 60)
        if quotaUntil == nil, quotaWindowStart.map({ now.timeIntervalSince($0) >= window }) ?? true {
            quotaWindowStart = now
            quotaBytes = 0
        }
        quotaBytes += delta
        let limit = Int64(max(1, Prefs.d.integer(forKey: Prefs.quotaMB))) * 1_000_000
        guard quotaUntil == nil, quotaBytes >= limit else { return }
        let until = (quotaWindowStart ?? now).addingTimeInterval(window)
        quotaUntil = until
        for runningID in jobs.keys {
            halt(runningID)
            if let i = indexOf(runningID) { items[i].status = .queued }   // starts again by itself
        }
        changed()
    }

    // MARK: - Settings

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

    /// Queue limits changed (queue editor): may start more downloads.
    func queuesChanged() { pump() }

    /// Bytes per second for one download: its own setting from the Add dialog, else Settings. 0 = none.
    private func speedLimit(for item: DownloadItem) -> Int64 {
        Int64(max(0, item.speedLimitKB ?? Prefs.d.integer(forKey: Prefs.speedLimitKB))) * 1000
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

    /// Where a file download is (or will be) saved for good.
    private func targetURL(of item: DownloadItem) -> URL? {
        if let saved = item.savedPath { return saved }
        guard let name = item.fileName else { return nil }
        return folderFor(item).appendingPathComponent(name)
    }

    /// Where the engine writes: the target, or "<target>.haul-update" while a new version replaces an existing file.
    private func engineDestination(of item: DownloadItem) -> URL? {
        guard let target = targetURL(of: item) else { return nil }
        guard item.replace != nil else { return target }
        return target.deletingLastPathComponent().appendingPathComponent(target.lastPathComponent + Self.updateSuffix)
    }

    private func deletePartialFiles(of item: DownloadItem) {
        guard let dest = engineDestination(of: item) else { return }
        let fm = FileManager.default
        try? fm.removeItem(at: dest.appendingPathExtension("haul"))
        try? fm.removeItem(at: dest.appendingPathExtension("haul-state"))
        if item.replace != nil, !fm.fileExists(atPath: dest.appendingPathExtension("haul").path) { try? fm.removeItem(at: dest) }
    }

    private func start(_ id: UUID) {
        guard let index = indexOf(id) else { return }
        let item = items[index]
        items[index].error = nil
        items[index].phaseNote = nil
        lastReceived[id] = item.received
        let folder = folderFor(item)
        let connections = max(1, item.connectionLimit ?? Prefs.d.integer(forKey: Prefs.connections))
        let adaptive = Prefs.d.bool(forKey: Prefs.adaptiveConnections)
        let limiter = SpeedLimiter(bytesPerSecond: speedLimit(for: item))
        itemLimiters[id] = limiter

        switch item.kind {
        case .file:
            guard let destination = engineDestination(of: item), let target = targetURL(of: item) else { return }
            let replace = item.replace
            let keepBackup = replace == .syncUpdate && (item.sync?.keepBackup ?? Prefs.d.bool(forKey: Prefs.syncKeepBackup))
            if replace != nil {
                let fm = FileManager.default
                if fm.fileExists(atPath: destination.path), !fm.fileExists(atPath: destination.appendingPathExtension("haul").path) {
                    // The new version was downloaded completely but couldn't be put in place ("ready as
                    // X.haul-update"): try only the replace again instead of downloading it once more. Partial files
                    // and stale updates are deleted elsewhere (redownload, a sync update failing for good).
                    do {
                        let saved = try FileReplacer.replace(target, with: destination, keepBackup: keepBackup)
                        finished(id, at: saved, remote: nil, pumpLater: true)
                    } catch {
                        items[index].status = .downloading   // so `stopped` treats it as a failure, not a pause
                        stopped(id, error: error, pumpLater: true)
                    }
                    return
                }
                if replace == .syncUpdate { items[index].phaseNote = "Downloading the new version…" }
            }
            var options = SegmentedDownload.Options()
            options.connections = connections
            options.adaptive = adaptive
            options.headers = item.headers
            options.limiters = [limiter, totalLimiter]
            options.connectionGate = .shared
            options.startConnections = HostMemory.connections(for: item.url)
            let engine = SegmentedDownload(url: item.url, destination: destination, options: options)
            engine.onProgress = { p in
                Task { @MainActor in DownloadStore.shared.apply(p, to: id) }
            }
            jobs[id] = .file(engine)
            items[index].status = .downloading
            tasks[id] = Task { @MainActor in
                do {
                    var saved = try await engine.run()
                    // Only the adaptive ramp learns anything about the server.
                    if adaptive { HostMemory.remember(engine.bestConnections, for: item.url) }
                    if replace != nil { saved = try FileReplacer.replace(target, with: saved, keepBackup: keepBackup) }
                    self.finished(id, at: saved, remote: engine.info)
                } catch {
                    self.stopped(id, error: error)
                }
            }

        case .media:
            jobs[id] = .media(nil)
            items[index].status = .fetching
            items[index].phaseNote = "Looking up the video…"
            let oldFile = item.replace != nil ? item.savedPath : nil
            tasks[id] = Task { @MainActor in
                do {
                    // The Add dialog's answer if it is recent enough, else a new lookup.
                    let info = try await MediaLookup.shared.info(for: item.url)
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
                    var saved = try await job.run()
                    // Redownload: the pipeline saved under a free name ("Title (1).mp4"); put it in place of the old file.
                    if let old = oldFile, old != saved, old.pathExtension == saved.pathExtension,
                       FileManager.default.fileExists(atPath: old.path) {
                        saved = try FileReplacer.replace(old, with: saved, keepBackup: false)
                    }
                    self.finished(id, at: saved, remote: nil)
                } catch is CancellationError {
                    self.stopped(id, error: HaulError.paused)
                } catch {
                    if (error as? HaulError) != .paused { await MediaLookup.shared.forget(item.url) }   // trying again asks again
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
        countForQuota(id, received: p.received)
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
            countForQuota(id, received: p.received)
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

    /// `pumpLater`: called from `start` (inside `pump`), so the queue is pumped on the next turn instead.
    private func finished(_ id: UUID, at saved: URL, remote: RemoteInfo?, pumpLater: Bool = false) {
        jobs[id] = nil
        tasks[id] = nil
        itemLimiters[id] = nil
        lastReceived[id] = nil
        var afterCompletion = false
        if let i = indexOf(id) {
            let replaced = items[i].replace
            items[i].replace = nil
            items[i].status = .completed
            items[i].error = nil
            items[i].savedPath = saved
            items[i].fileName = saved.lastPathComponent
            items[i].completed = Date()
            items[i].speed = 0
            items[i].eta = nil
            items[i].connections = 0
            items[i].phaseNote = nil
            resetRetries(i)
            if let remote {
                items[i].etag = remote.etag
                items[i].lastModified = remote.lastModified
            }
            if let size = try? FileManager.default.attributesOfItem(atPath: saved.path)[.size] as? Int64 {
                items[i].total = size
                items[i].received = size
            }
            FileMarks.mark(saved, from: items[i].url, referrer: items[i].headers["Referer"])
            if replaced == .syncUpdate, var sync = items[i].sync {
                sync.lastChanged = Date()
                sync.lastResult = "Updated to the new version"
                sync.lastCheckFailed = false
                items[i].sync = sync
                notify(title: "File updated", body: saved.lastPathComponent)
            } else {
                // Sync updates (often at night) don't count towards a queue's "when done".
                whenDone.completed(queue: items[i].queueKey)
                afterCompletion = true
                Feedback.completed(items[i])
                if !Prefs.d.bool(forKey: Prefs.showCompleteDialog) {
                    notify(title: "Download complete", body: saved.lastPathComponent)
                }
            }
            Antivirus.scanIfEnabled(saved, itemID: id)
        }
        updateTotalSpeed()
        changed()
        pumpAfter(afterCompletion, later: pumpLater)
    }

    private func pumpAfter(_ afterCompletion: Bool, later: Bool) {
        guard later else { return pump(afterCompletion: afterCompletion) }
        Task { @MainActor in DownloadStore.shared.pump(afterCompletion: afterCompletion) }
    }

    /// The antivirus check's verdict on a finished file (nil = fine).
    func antivirusResult(_ id: UUID, problem: String?) {
        guard let i = indexOf(id), items[i].status == .completed else { return }
        items[i].error = problem
        changed()
    }

    private func stopped(_ id: UUID, error: Error, pumpLater: Bool = false) {
        jobs[id] = nil
        tasks[id] = nil
        itemLimiters[id] = nil
        lastReceived[id] = nil
        var failedForGood = false
        if let i = indexOf(id) {
            items[i].speed = 0
            items[i].eta = nil
            items[i].connections = 0
            items[i].phaseNote = nil
            let status = items[i].status
            if status == .paused || status == .queued || status == .scheduled
                || (error as? HaulError) == .paused || (error as? HaulError) == .cancelled {
                // Quitting/quota set queued and "Stop queue" scheduled, so they start again; otherwise the user paused it.
                if status != .queued && status != .scheduled { items[i].status = .paused }
            } else {
                items[i].status = .failed
                items[i].error = error.localizedDescription
                let queue = queues.queue(items[i].queueKey) ?? queues.main
                let tries = items[i].retryCount ?? 0
                if RetryPolicy.isRetryable(error), tries < queue.retryCount {
                    // Tried again by itself after a while ("Retrying in 25 s (2/5)").
                    items[i].retryCount = tries + 1
                    items[i].retryAt = Date().addingTimeInterval(TimeInterval(max(1, queue.retryDelaySeconds)))
                } else {
                    items[i].retryAt = nil
                    if items[i].replace == .syncUpdate {
                        // The old file stays as it was: drop the new version's files and go back to "completed", so
                        // the next check tries again (the item would otherwise stay failed and never be checked).
                        restoreAfterFailedSyncUpdate(i, error: error)
                        Feedback.failed()
                        notify(title: "Update failed", body: "\(items[i].displayName): \(error.localizedDescription)")
                    } else {
                        whenDone.completed(queue: items[i].queueKey)   // a queue that ends with failures is still done
                        failedForGood = true
                        Feedback.failed()
                        notify(title: "Download failed", body: "\(items[i].displayName): \(error.localizedDescription)")
                    }
                }
            }
        }
        updateTotalSpeed()
        changed()
        pumpAfter(failedForGood, later: pumpLater)
    }

    /// A sync update that failed for good: its partial (or finished but unplaced) new version is deleted and the item
    /// is the completed download it was, with the failure noted in its sync line.
    private func restoreAfterFailedSyncUpdate(_ i: Int, error: Error) {
        deletePartialFiles(of: items[i])   // the update file and its .haul/.haul-state, never the old file
        items[i].replace = nil
        items[i].status = .completed
        items[i].error = nil
        items[i].segments = []
        resetRetries(i)
        if let saved = items[i].savedPath, let size = try? FileManager.default.attributesOfItem(atPath: saved.path)[.size] as? Int64 {
            items[i].total = size
            items[i].received = size
        }
        if var sync = items[i].sync {
            sync.lastResult = "New version found, but updating the file failed: \(error.localizedDescription)"
            sync.lastCheckFailed = true
            items[i].sync = sync
        }
    }

    /// A notification (when Settings › notify on complete is on). Also used by grabber projects.
    func notify(title: String, body: String) {
        guard Prefs.d.bool(forKey: Prefs.notifyOnComplete), Bundle.main.bundleIdentifier != nil else { return }
        let content = UNMutableNotificationContent()
        content.title = title
        content.body = body
        UNUserNotificationCenter.current().add(UNNotificationRequest(identifier: UUID().uuidString, content: content, trigger: nil))
    }

    private func indexOf(_ id: UUID) -> Int? { items.firstIndex { $0.id == id } }

    func item(_ id: UUID) -> DownloadItem? { items.first { $0.id == id } }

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
        guard FileManager.default.fileExists(atPath: storeURL.path) else { return }
        // Item by item: one unreadable entry (a newer Haul's, a damaged file) doesn't lose the whole list. Whatever
        // couldn't be read is kept in downloads.json.bad before anything is saved over it.
        guard let data = try? Data(contentsOf: storeURL), let decoded = LossyArray.decode(DownloadItem.self, from: data, decoder: decoder) else {
            keepUnreadableList()
            return
        }
        if decoded.failed > 0 { keepUnreadableList() }
        var loaded = decoded.items
        for i in loaded.indices where loaded[i].status.isActive {
            loaded[i].status = .queued   // was running when the app quit: carry on
        }
        for i in loaded.indices {
            // A queue deleted while Haul wasn't running (or a list from a newer Haul): back to the main queue.
            if let q = loaded[i].queueID, QueueStore.shared.queue(q) == nil { loaded[i].queueID = nil }
            // Waiting to retry when Haul quit: try again shortly.
            if loaded[i].waitingToRetry, let at = loaded[i].retryAt, at < Date() { loaded[i].retryAt = Date().addingTimeInterval(5) }
        }
        items = loaded
        // Links an older Haul saved with user:password in them: move the passwords to the Keychain.
        if loaded.contains(where: { $0.url.password(percentEncoded: false) != nil }) {
            Task { @MainActor [weak self] in self?.moveLinkPasswordsToKeychain() }
        }
    }

    /// Copies downloads.json to downloads.json.bad (or .bad-2, .bad-3… when that exists) before it's saved over.
    private func keepUnreadableList() {
        let fm = FileManager.default
        var copy = storeURL.appendingPathExtension("bad")
        var n = 2
        while fm.fileExists(atPath: copy.path) {
            copy = storeURL.deletingLastPathComponent().appendingPathComponent(storeURL.lastPathComponent + ".bad-\(n)")
            n += 1
        }
        try? fm.copyItem(at: storeURL, to: copy)
    }

    private func moveLinkPasswordsToKeychain() {
        var changed = false
        var failed = false
        for i in items.indices where items[i].url.password(percentEncoded: false) != nil && !items[i].status.isActive {
            // If the Keychain refuses, the link keeps its password (it still downloads) and the user is told.
            guard let stored = try? NetworkSettings.shared.storableLink(items[i].url) else { failed = true; continue }
            items[i].url = stored
            changed = true
        }
        if changed { saveNow() }
        if failed { NetworkSettings.reportKeychainFailure() }
    }
}

/// Puts a completed new version in place of the old file in one step (the old one optionally kept as
/// "name (previous).ext"). If the old file is gone, the new one simply takes its name.
enum FileReplacer {
    static func replace(_ target: URL, with downloaded: URL, keepBackup: Bool) throws -> URL {
        let fm = FileManager.default
        guard downloaded.standardizedFileURL != target.standardizedFileURL else { return target }
        do {
            try fm.createDirectory(at: target.deletingLastPathComponent(), withIntermediateDirectories: true)
            if fm.fileExists(atPath: target.path) {
                if keepBackup {
                    let base = target.deletingPathExtension().lastPathComponent
                    let ext = target.pathExtension
                    let backup = target.deletingLastPathComponent()
                        .appendingPathComponent(ext.isEmpty ? "\(base) (previous)" : "\(base) (previous).\(ext)")
                    try? fm.removeItem(at: backup)
                    try fm.copyItem(at: target, to: backup)
                }
                _ = try fm.replaceItemAt(target, withItemAt: downloaded)
            } else {
                try fm.moveItem(at: downloaded, to: target)
            }
            return target
        } catch {
            throw HaulError.io("the new version is ready as “\(downloaded.lastPathComponent)”, but “\(target.lastPathComponent)” couldn't be replaced (\(error.localizedDescription)).")
        }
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
