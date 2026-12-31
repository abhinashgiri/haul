import Darwin
import Foundation

/// Haul's copies of yt-dlp, and which one to run.
///
/// yt-dlp is kept **unpacked** (`yt-dlp_macos` + `_internal/`): the official one-file program unpacks itself on every
/// start, which costs 6 to 14 seconds each time.
///
/// Folder layout (`root` = ~/Library/Application Support/Haul/bin/ytdlp):
///
///     current.json              {"version": "2026.12.12"}: the version in use; replaced atomically
///     2026.12.12/               one folder per version: yt-dlp_macos, _internal/, verified.json
///     .staging-<uuid>/          an update being downloaded, unpacked and checked (never run by lookups)
///     .trash-<uuid>/            an old version being deleted
///     legacy.json               the version of the old one-file copy (`bin/yt-dlp`), so it is asked only once
///     locks/<name>.lock         empty files for flock(): "<version>", "bundled", "legacy", "update"
///
/// A version folder counts only when it has `verified.json`, written after its checksum was right and it started.
/// The copy inside Haul.app (Resources/yt-dlp, with a VERSION file) is used where it is, not copied.
///
/// Every run holds a shared lock on its copy (`lease`). Switching versions and deleting one need the exclusive lock,
/// so neither happens while a lookup or download (of this or another Haul process) uses it.
public final class YtDlpStore: @unchecked Sendable {
    public static let program = "yt-dlp_macos"

    public struct Copy: Equatable, Sendable {
        public enum Kind: Sendable { case own, bundled, legacy, external }
        public var kind: Kind
        public var executable: URL
        /// nil when not known (Homebrew's, or an old one-file copy that hasn't been asked yet).
        public var version: String?

        var lockName: String? {
            switch kind {
            case .own: return version
            case .bundled: return "bundled"
            case .legacy: return "legacy"
            case .external: return nil
            }
        }
    }

    /// The right to run one copy: it isn't replaced or deleted until this is released (or let go of).
    public final class Lease: @unchecked Sendable {
        public let copy: Copy
        public var executable: URL { copy.executable }
        private var lock: FileLock?
        init(copy: Copy, lock: FileLock?) { self.copy = copy; self.lock = lock }
        public func release() { lock?.unlock() }
    }

    public let root: URL
    /// The one-file copy earlier versions of Haul kept (and which updated itself).
    public let legacy: URL
    let bundled: [URL]
    private let external: @Sendable () -> URL?
    private let state = NSLock()
    private var broken: Set<URL> = []

    public init(root: URL, legacy: URL, bundled: [URL], external: @escaping @Sendable () -> URL? = { nil }) {
        self.root = root
        self.legacy = legacy
        self.bundled = bundled
        self.external = external
    }

    public static let shared = YtDlpStore(
        root: Tools.binDirectory.appendingPathComponent("ytdlp", isDirectory: true),
        legacy: Tools.binDirectory.appendingPathComponent("yt-dlp"),
        bundled: Tools.bundledDirectories.map { $0.deletingLastPathComponent().appendingPathComponent("yt-dlp", isDirectory: true) },
        external: { Tools.findOutside("yt-dlp") })

    // MARK: Which copy

    /// The newest unpacked copy (Haul's own or the app's; the app's when equal). The old one-file copy only when it is
    /// known to be newer than both, or when there is nothing else. Then Homebrew's and the PATH.
    public func resolve() -> Copy? {
        var best: Copy?
        for candidate in [bundledCopy(), currentCopy()].compactMap({ $0 }) {
            if best == nil || Self.isNewer(candidate.version, than: best?.version) { best = candidate }
        }
        if let old = legacyCopy(), best == nil || Self.isNewer(old.version, than: best?.version) { best = old }
        return best ?? external().map { Copy(kind: .external, executable: $0, version: nil) }
    }

    func bundledCopy() -> Copy? {
        for folder in bundled {
            let program = folder.appendingPathComponent(Self.program)
            guard isUsable(program) else { continue }
            let version = (try? String(contentsOf: folder.appendingPathComponent("VERSION"), encoding: .utf8))?
                .trimmingCharacters(in: .whitespacesAndNewlines)
            return Copy(kind: .bundled, executable: program, version: version)
        }
        return nil
    }

    /// What current.json points at; if it is damaged, the newest verified version. No current.json: nothing yet (an
    /// update may be waiting for its turn, see `waitingVersion`).
    func currentCopy() -> Copy? {
        guard let data = try? Data(contentsOf: root.appendingPathComponent("current.json")) else { return nil }
        if let named = try? JSONDecoder().decode(VersionFile.self, from: data), let copy = ownCopy(named.version) { return copy }
        return ownVersions().compactMap(ownCopy).first
    }

    func ownCopy(_ version: String) -> Copy? {
        guard Self.isVersion(version) else { return nil }
        let folder = root.appendingPathComponent(version, isDirectory: true)
        let program = folder.appendingPathComponent(Self.program)
        guard FileManager.default.fileExists(atPath: folder.appendingPathComponent("verified.json").path),
              isUsable(program) else { return nil }
        return Copy(kind: .own, executable: program, version: version)
    }

    /// Names of the version folders, newest first (verified or not).
    func ownVersions() -> [String] {
        ((try? FileManager.default.contentsOfDirectory(atPath: root.path)) ?? [])
            .filter(Self.isVersion).sorted { Self.isNewer($0, than: $1) }
    }

    func legacyCopy() -> Copy? {
        guard isUsable(legacy) else { return nil }
        return Copy(kind: .legacy, executable: legacy, version: knownLegacyVersion())
    }

    private func isUsable(_ program: URL) -> Bool {
        state.lock()
        let bad = broken.contains(program)
        state.unlock()
        return !bad && Tools.isProgram(program)
    }

    /// A copy that doesn't start isn't chosen again until Haul restarts.
    func markBroken(_ copy: Copy) {
        state.lock()
        broken.insert(copy.executable)
        state.unlock()
    }

    /// A new copy was put in this place: judge it afresh.
    func forgetBroken(_ program: URL) {
        state.lock()
        broken.remove(program)
        state.unlock()
    }

    // MARK: Versions

    struct VersionFile: Codable { var version: String }
    struct VerifiedFile: Codable { var version: String; var sha256: String }
    private struct LegacyFile: Codable { var version: String; var size: Int64; var modified: Double }

    /// "2026.12.12" or "2026.12.12.1": digits and dots only, so it is also a safe folder name.
    static func isVersion(_ s: String) -> Bool {
        let parts = s.split(separator: ".", omittingEmptySubsequences: false)
        return (3...4).contains(parts.count) && parts.allSatisfy { (1...8).contains($0.count) && $0.allSatisfy { $0.isASCII && $0.isNumber } }
    }

    /// Compared number by number. An unknown version is older than any known one.
    static func isNewer(_ a: String?, than b: String?) -> Bool {
        guard let a, isVersion(a) else { return false }
        guard let b, isVersion(b) else { return true }
        var x = a.split(separator: ".").map { Int($0) ?? 0 }, y = b.split(separator: ".").map { Int($0) ?? 0 }
        while x.count < y.count { x.append(0) }
        while y.count < x.count { y.append(0) }
        return y.lexicographicallyPrecedes(x)
    }

    private func legacyStamp() -> (size: Int64, modified: Double)? {
        guard let a = try? FileManager.default.attributesOfItem(atPath: legacy.path),
              let size = a[.size] as? Int64, let date = a[.modificationDate] as? Date else { return nil }
        return (size, date.timeIntervalSince1970.rounded())
    }

    private func knownLegacyVersion() -> String? {
        guard let stamp = legacyStamp(), let data = try? Data(contentsOf: root.appendingPathComponent("legacy.json")),
              let known = try? JSONDecoder().decode(LegacyFile.self, from: data),
              known.size == stamp.size, known.modified == stamp.modified else { return nil }
        return known.version
    }

    /// Asks the old one-file copy for its version (slow, so the answer is kept).
    func learnLegacyVersion() async {
        guard let copy = legacyCopy(), copy.version == nil, let stamp = legacyStamp() else { return }
        guard let lease = await lease(copy) else { return }
        defer { lease.release() }
        guard let version = await Self.reportedVersion(copy.executable) else { return }
        let file = LegacyFile(version: version, size: stamp.size, modified: stamp.modified)
        try? JSONEncoder().encode(file).write(to: root.appendingPathComponent("legacy.json"), options: .atomic)
    }

    /// What `--version` prints, or nil if the program doesn't start, fails or takes longer than `timeout`. The first
    /// start of a new copy is slow (macOS checks each of its files once), hence the long default.
    static func reportedVersion(_ program: URL, timeout: TimeInterval = 180) async -> String? {
        guard let result = try? await ChildProcess(program, ["--version"]).run(timeout: timeout), result.status == 0 else { return nil }
        let text = String(decoding: result.stdout, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
        return isVersion(text) ? text : nil
    }

    // MARK: Using a copy

    /// The copy to run now, protected from being replaced until the lease is released.
    public func lease() async throws -> Lease {
        for _ in 0..<200 {
            guard let copy = resolve() else {
                throw HaulError.tool("yt-dlp was not found. Reinstall Haul or run: brew install yt-dlp")
            }
            if let lease = await lease(copy, tries: 1) {
                // A switch may have happened between choosing and locking.
                if resolve() == copy { return lease }
                lease.release()
            } else {
                try await Task.sleep(nanoseconds: 25_000_000)   // being switched or deleted right now
            }
        }
        throw HaulError.tool("yt-dlp is being updated. Try again in a moment.")
    }

    private func lease(_ copy: Copy, tries: Int = 40) async -> Lease? {
        guard let name = copy.lockName, FileManager.default.fileExists(atPath: root.path) else {
            return Lease(copy: copy, lock: nil)   // nothing here ever replaces it
        }
        for attempt in 0..<tries {
            if attempt > 0 { try? await Task.sleep(nanoseconds: 25_000_000) }
            switch FileLock.shared(lockURL(name)) {
            case .locked(let lock): return Lease(copy: copy, lock: lock)
            case .busy: continue
            case .unavailable: return Lease(copy: copy, lock: nil)
            }
        }
        return nil
    }

    func lockURL(_ name: String) -> URL { root.appendingPathComponent("locks/\(name).lock") }

    func createRoot() throws {
        try FileManager.default.createDirectory(at: root.appendingPathComponent("locks"), withIntermediateDirectories: true)
    }

    // MARK: Switching and cleaning up

    /// Makes `version` the one in use, if nothing is using the present one. false = in use, try again later.
    func switchNow(to version: String) throws -> Bool {
        guard ownCopy(version) != nil else { throw HaulError.tool("yt-dlp \(version) is not complete.") }
        let present = resolve()
        if present?.kind == .own, present?.version == version, currentFileNames(version) { return true }
        var lock: FileLock?
        if let name = present?.lockName {
            switch FileLock.exclusive(lockURL(name)) {
            case .locked(let l): lock = l
            case .busy: return false
            case .unavailable: throw HaulError.io("Haul can't write to \(root.path).")
            }
        }
        defer { lock?.unlock() }
        try JSONEncoder().encode(VersionFile(version: version))
            .write(to: root.appendingPathComponent("current.json"), options: .atomic)
        return true
    }

    private func currentFileNames(_ version: String) -> Bool {
        guard let data = try? Data(contentsOf: root.appendingPathComponent("current.json")) else { return false }
        return (try? JSONDecoder().decode(VersionFile.self, from: data))?.version == version
    }

    /// A finished update that isn't in use yet.
    func waitingVersion() -> String? {
        let present = resolve()
        return ownVersions().first { ownCopy($0) != nil && Self.replaces($0, present) }
    }

    /// Newer than the present copy; the same version is enough to replace the slow one-file copy.
    private static func replaces(_ version: String, _ present: Copy?) -> Bool {
        isNewer(version, than: present?.version) || present?.kind == .legacy && version == present?.version
    }

    /// Waits until nothing uses the present copy, then switches to the newest finished update (if any).
    func switchWhenIdle(poll: TimeInterval = 1) async {
        while let version = waitingVersion() {
            if (try? switchNow(to: version)) != false { break }
            do { try await Task.sleep(nanoseconds: UInt64(poll * 1e9)) } catch { return }
        }
        cleanUp()
    }

    /// Deletes what is no longer needed and not in use: versions other than the present one (and a newer one waiting),
    /// and the old one-file copy once an unpacked copy is at least as new. Something in use stays for next time.
    func cleanUp() {
        guard let present = resolve(), present.kind != .external else { return }
        for version in ownVersions() {
            if present.kind == .own, present.version == version { continue }
            if ownCopy(version) != nil, Self.replaces(version, present) { continue }
            guard case .locked(let lock) = FileLock.exclusive(lockURL(version)) else { continue }
            // Renamed first: half a deleted folder must never look like a version.
            discard(root.appendingPathComponent(version))
            try? FileManager.default.removeItem(at: lockURL(version))
            lock.unlock()
        }
        if present.kind != .own, currentCopy() == nil {
            try? FileManager.default.removeItem(at: root.appendingPathComponent("current.json"))   // names a deleted version
        }
        if present.kind != .legacy, let old = legacyCopy(), let version = old.version,
           !Self.isNewer(version, than: present.version),
           case .locked(let lock) = FileLock.exclusive(lockURL("legacy")) {
            try? FileManager.default.removeItem(at: legacy)
            try? FileManager.default.removeItem(at: root.appendingPathComponent("legacy.json"))
            lock.unlock()
        }
    }

    func discard(_ folder: URL) {
        let trash = root.appendingPathComponent(".trash-\(UUID().uuidString)")
        guard (try? FileManager.default.moveItem(at: folder, to: trash)) != nil else { return }
        try? FileManager.default.removeItem(at: trash)
    }

    /// Leftovers of an interrupted update or deletion. Only while holding the update lock.
    func removeLeftovers() {
        for name in (try? FileManager.default.contentsOfDirectory(atPath: root.path)) ?? []
            where name.hasPrefix(".staging-") || name.hasPrefix(".trash-") {
            try? FileManager.default.removeItem(at: root.appendingPathComponent(name))
        }
    }

    /// At launch, in the background: finishes an update that was waiting, moves on from the old one-file copy, and
    /// starts the chosen copy once, so macOS' first check of its files (6 s) isn't part of the user's first lookup.
    /// Returns false when no copy that starts was found, or only the old one-file copy is new enough (update now).
    public func prepare() async -> Bool {
        do { try createRoot() } catch { return resolve() != nil }
        if case .locked(let lock) = FileLock.exclusive(lockURL("update")) {
            removeLeftovers()
            lock.unlock()
        }
        if let version = waitingVersion() { _ = try? switchNow(to: version) }
        for _ in 0..<4 {
            guard let lease = try? await lease() else { return false }
            let copy = lease.copy
            if copy.kind == .external { return true }
            let starts = await Self.reportedVersion(copy.executable) != nil
            lease.release()
            if starts { break }
            if Task.isCancelled { return true }
            markBroken(copy)
        }
        await learnLegacyVersion()
        cleanUp()
        guard let copy = resolve() else { return false }
        return copy.kind != .legacy
    }
}

/// An advisory lock on a file (flock), held until `unlock` or until the process ends, however it ends.
final class FileLock: @unchecked Sendable {
    enum Outcome { case locked(FileLock), busy, unavailable }
    private let guardLock = NSLock()
    private var fd: Int32

    private init(fd: Int32) { self.fd = fd }
    deinit { unlock() }

    static func shared(_ url: URL) -> Outcome { take(url, LOCK_SH) }
    static func exclusive(_ url: URL) -> Outcome { take(url, LOCK_EX) }

    private static func take(_ url: URL, _ mode: Int32) -> Outcome {
        let fd = open(url.path, O_RDWR | O_CREAT | O_CLOEXEC, 0o644)
        guard fd >= 0 else { return .unavailable }
        guard flock(fd, mode | LOCK_NB) == 0 else {
            let code = errno
            close(fd)
            return code == EWOULDBLOCK ? .busy : .unavailable
        }
        // The file may have been deleted (with its version) between opening and locking it.
        var mine = stat(), present = stat()
        guard fstat(fd, &mine) == 0, stat(url.path, &present) == 0, mine.st_ino == present.st_ino else {
            close(fd)
            return .busy
        }
        return .locked(FileLock(fd: fd))
    }

    func unlock() {
        guardLock.lock(); defer { guardLock.unlock() }
        if fd >= 0 { close(fd); fd = -1 }
    }
}
