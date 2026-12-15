import Foundation
import HaulCore

/// The synchronization queue (IDM's "periodic synchronization", same rules as Haul for Windows). Every file marked
/// "Keep this file up to date" is checked on its interval with one cheap request (the first-byte probe): its ETag,
/// else its Last-Modified date, else its size is compared with what was downloaded. When it changed, the store queues
/// the new version, which downloads like any other and replaces the file in one step when complete.
@MainActor
final class SyncChecker: ObservableObject {
    static let shared = SyncChecker()

    /// Items being checked right now (for "Checking…" in the list).
    @Published private(set) var busy = Set<UUID>()
    private var timer: Timer?
    private var ticking = false

    func start() {
        guard timer == nil else { return }
        let t = Timer(timeInterval: 60, repeats: true) { _ in
            Task { @MainActor in await SyncChecker.shared.tick() }
        }
        RunLoop.main.add(t, forMode: .common)
        timer = t
        Task { @MainActor in
            try? await Task.sleep(nanoseconds: 10_000_000_000)   // let the app settle first
            await tick()
        }
    }

    /// Finished files kept up to date that aren't already updating.
    static func isEligible(_ item: DownloadItem) -> Bool {
        item.keepsInSync && item.kind == .file && item.status == .completed && item.replace == nil
    }

    /// Checks every eligible item whose time has come (nothing when Settings › Synchronization is off).
    func tick() async {
        guard !ticking, Prefs.d.bool(forKey: Prefs.syncEnabled) else { return }
        ticking = true
        defer { ticking = false }
        let interval = Prefs.d.integer(forKey: Prefs.syncIntervalMinutes)
        let now = Date()
        for item in DownloadStore.shared.items where Self.isEligible(item) && Self.isDue(item, defaultMinutes: interval, now: now) {
            await check(item)
        }
    }

    /// "Check for a New Version Now" (works even when not due, or when sync is switched off in Settings).
    func checkNow(_ ids: Set<UUID>) {
        Task { @MainActor in
            for item in DownloadStore.shared.items where ids.contains(item.id) && Self.isEligible(item) { await check(item) }
        }
    }

    private func check(_ item: DownloadItem) async {
        guard !busy.contains(item.id) else { return }
        busy.insert(item.id)
        defer { busy.remove(item.id) }
        var verdict: SyncCheckVerdict
        var result: String
        var remote: RemoteInfo?
        do {
            let info = try await Prober.probe(url: item.url, headers: item.headers, timeout: 60)
            remote = info
            let exists = item.savedPath.map { FileManager.default.fileExists(atPath: $0.path) } ?? false
            let state = SyncState(fileName: item.fileName, etag: item.etag, lastModified: item.lastModified, size: item.total)
            (verdict, result) = SyncRules.compare(state, SyncRemote(info), fileExists: exists)
        } catch {
            (verdict, result) = (.failed, "Check failed: " + error.localizedDescription)
        }
        DownloadStore.shared.applySyncCheck(item.id, verdict: verdict, result: result, remote: remote)
    }

    /// Due when its own interval (or Settings') has passed since the last check (or since it finished).
    static func isDue(_ item: DownloadItem, defaultMinutes: Int, now: Date) -> Bool {
        guard let next = nextCheck(item, defaultMinutes: defaultMinutes) else { return false }
        return now >= next
    }

    static func nextCheck(_ item: DownloadItem, defaultMinutes: Int) -> Date? {
        guard item.keepsInSync else { return nil }
        let since = item.sync?.lastChecked ?? item.completed ?? item.added
        let minutes = item.sync?.intervalMinutes ?? defaultMinutes
        return since.addingTimeInterval(TimeInterval(max(1, minutes) * 60))
    }
}
