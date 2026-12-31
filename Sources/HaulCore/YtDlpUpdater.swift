import CryptoKit
import Foundation

/// Updates Haul's unpacked yt-dlp (`YtDlpStore`) from its official releases on GitHub: newest version, download the zip
/// and SHA2-256SUMS, compare, unpack into a new folder, start it once, then switch. The copy in use is never changed;
/// whatever goes wrong, or if Haul quits half-way, it stays.
public struct YtDlpUpdater: Sendable {
    public enum Outcome: Equatable, Sendable {
        case upToDate(String)
        case updated(String)
        /// Downloaded and checked; Haul switches to it when the running lookups and downloads are done.
        case waiting(String)
        /// Another update is running (in this or another Haul process).
        case busy
        /// yt-dlp comes from Homebrew or the PATH.
        case managedElsewhere
        case failed(String)

        public var message: String {
            switch self {
            case .upToDate(let v): return "yt-dlp is up to date (\(v))."
            case .updated(let v): return "Updated yt-dlp to \(v)."
            case .waiting(let v): return "yt-dlp \(v) is ready. Haul switches to it when the running video downloads are done."
            case .busy: return "yt-dlp is already being updated."
            case .managedElsewhere: return "yt-dlp is managed outside Haul (for example by Homebrew)."
            case .failed(let why): return "yt-dlp was not updated: \(why)"
            }
        }
    }

    public static let officialReleases = URL(string: "https://github.com/yt-dlp/yt-dlp/releases")!
    static let asset = "yt-dlp_macos.zip"
    static let maxZipBytes: Int64 = 300_000_000
    static let maxUnpackedBytes: Int64 = 1_000_000_000

    let store: YtDlpStore
    let releases: URL
    let network: NetworkConfig
    let startTimeout: TimeInterval

    public init(store: YtDlpStore = .shared, releases: URL = officialReleases, network: NetworkConfig = .current,
                startTimeout: TimeInterval = 180) {
        self.store = store
        self.releases = releases
        self.network = network
        self.startTimeout = startTimeout
    }

    public func update() async -> Outcome {
        if store.resolve()?.kind == .external { return .managedElsewhere }
        do {
            try store.createRoot()
            // One update at a time, also across processes; the lock goes away with the process that holds it.
            guard case .locked(let lock) = FileLock.exclusive(store.lockURL("update")) else { return .busy }
            defer { lock.unlock() }
            store.removeLeftovers()

            let newest = try await newestVersion()
            if let waiting = store.waitingVersion(), !YtDlpStore.isNewer(newest, than: waiting) {
                return try activate(waiting)
            }
            if let present = store.resolve(), present.kind != .legacy, !YtDlpStore.isNewer(newest, than: present.version) {
                store.cleanUp()
                return .upToDate(present.version ?? newest)
            }
            if store.ownCopy(newest) == nil { try await install(newest) }
            return try activate(newest)
        } catch {
            return .failed(error.localizedDescription)
        }
    }

    private func activate(_ version: String) throws -> Outcome {
        guard try store.switchNow(to: version) else {
            let store = store
            Task.detached(priority: .utility) { await store.switchWhenIdle() }
            return .waiting(version)
        }
        store.cleanUp()
        return .updated(version)
    }

    // MARK: Steps

    /// releases/latest leads to releases/tag/<version> (no GitHub API, so no hourly limit).
    func newestVersion() async throws -> String {
        let (_, response) = try await fetch(releases.appendingPathComponent("latest"))
        let version = response.url?.lastPathComponent ?? ""
        guard YtDlpStore.isVersion(version) else { throw HaulError.tool("GitHub's answer names no version.") }
        return version
    }

    private func install(_ version: String) async throws {
        let fm = FileManager.default
        if let free = try? store.root.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey])
            .volumeAvailableCapacityForImportantUsage, free > 0, free < 500_000_000 {
            throw HaulError.io("less than 500 MB of disk space is free.")
        }
        let folder = releases.appendingPathComponent("download/\(version)")
        let (sums, _) = try await fetch(folder.appendingPathComponent("SHA2-256SUMS"))
        guard let expected = Self.checksum(of: Self.asset, in: String(decoding: sums, as: UTF8.self)) else {
            throw HaulError.tool("the release has no checksum for \(Self.asset).")
        }

        let staging = store.root.appendingPathComponent(".staging-\(UUID().uuidString)", isDirectory: true)
        try fm.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: staging) }
        let zip = staging.appendingPathComponent("download.zip")
        try await download(folder.appendingPathComponent(Self.asset), to: zip)
        guard try Self.sha256(of: zip) == expected else {
            throw HaulError.tool("the download doesn't match its checksum.")
        }

        let unpacked = staging.appendingPathComponent("unpacked", isDirectory: true)
        try await Self.unpack(zip, to: unpacked)
        let program = unpacked.appendingPathComponent(YtDlpStore.program)
        guard Tools.isProgram(program) else { throw HaulError.tool("the download has no \(YtDlpStore.program).") }
        guard await YtDlpStore.reportedVersion(program, timeout: startTimeout) == version else {
            try Task.checkCancellation()
            throw HaulError.tool("the new version \(version) doesn't start on this Mac.")
        }
        try JSONEncoder().encode(YtDlpStore.VerifiedFile(version: version, sha256: expected))
            .write(to: unpacked.appendingPathComponent("verified.json"), options: .atomic)

        let final = store.root.appendingPathComponent(version, isDirectory: true)
        if fm.fileExists(atPath: final.path) { store.discard(final) }   // incomplete, or it would have been used
        try fm.moveItem(at: unpacked, to: final)
        store.forgetBroken(final.appendingPathComponent(YtDlpStore.program))
    }

    /// The line "<sha256>  <name>" of SHA2-256SUMS.
    static func checksum(of name: String, in sums: String) -> String? {
        for line in sums.split(whereSeparator: \.isNewline) {
            let parts = line.split(separator: " ", omittingEmptySubsequences: true)
            guard parts.count == 2, parts[1] == name || parts[1] == "*" + name else { continue }
            let hash = parts[0].lowercased()
            return hash.count == 64 && hash.allSatisfy(\.isHexDigit) ? hash : nil
        }
        return nil
    }

    static func sha256(of file: URL) throws -> String {
        let handle = try FileHandle(forReadingFrom: file)
        defer { try? handle.close() }
        var hash = SHA256()
        while let data = try handle.read(upToCount: 1 << 20), !data.isEmpty { hash.update(data: data) }
        return hash.finalize().map { String(format: "%02x", $0) }.joined()
    }

    // MARK: Unpacking

    /// Unpacks into the new folder `target`, keeping permissions and symbolic links. Refuses the whole archive when an
    /// entry would land outside the folder (absolute or ".." paths, or a link that leads out of it).
    static func unpack(_ zip: URL, to target: URL) async throws {
        let size = (try FileManager.default.attributesOfItem(atPath: zip.path)[.size] as? Int64) ?? 0
        let listing = try await ZipPreview.list(reader: LocalFileReader(file: zip), size: size)
        guard listing.canPreview, !listing.entries.isEmpty else { throw HaulError.tool(listing.problem ?? "the archive is empty.") }
        try checkNames(listing.entries)
        try FileManager.default.createDirectory(at: target, withIntermediateDirectories: true)
        // Info-ZIP creates symbolic links last, so no entry can be written through one.
        let result = try await ChildProcess(URL(fileURLWithPath: "/usr/bin/unzip"), ["-qq", "-o", zip.path, "-d", target.path]).run(timeout: 300)
        guard result.status == 0 else { throw HaulError.tool("unpacking failed (\(result.status)).") }
        try checkLinks(in: target)
    }

    static func checkNames(_ entries: [ZipEntry]) throws {
        var seen: Set<String> = []
        for entry in entries {
            let name = entry.name
            let parts = name.split(separator: "/", omittingEmptySubsequences: false)
            let inside = !name.isEmpty && !name.hasPrefix("/") && !name.contains("\\") && !name.contains("\0")
                && !name.unicodeScalars.contains { $0.value < 32 }
                && !parts.contains("..") && !parts.contains(".") && !parts.dropLast().contains("")
            guard inside else { throw HaulError.tool("the archive has an entry outside its folder.") }
            guard !entry.isEncrypted, seen.insert(name.lowercased()).inserted else { throw HaulError.tool("the archive is damaged.") }
        }
        guard ZipPreview.unpackedSize(entries) <= maxUnpackedBytes else { throw HaulError.tool("the archive is too big.") }
    }

    /// Every symbolic link must be relative and lead to something inside; only files, folders and links are allowed.
    static func checkLinks(in folder: URL) throws {
        let fm = FileManager.default
        let base = folder.resolvingSymlinksInPath().path
        guard let all = fm.enumerator(at: folder, includingPropertiesForKeys: nil) else { throw HaulError.tool("unpacking failed.") }
        for case let url as URL in all {
            let type = try fm.attributesOfItem(atPath: url.path)[.type] as? FileAttributeType
            switch type {
            case .typeRegular?, .typeDirectory?: continue
            case .typeSymbolicLink?:
                let to = try fm.destinationOfSymbolicLink(atPath: url.path)
                let real = url.resolvingSymlinksInPath().path
                guard !to.hasPrefix("/"), real == base || real.hasPrefix(base + "/") else {
                    throw HaulError.tool("the archive has a link that leads outside its folder.")
                }
            default: throw HaulError.tool("the archive has an entry that is not a file.")
            }
        }
    }

    // MARK: Network

    private func session(for url: URL) -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 30
        config.timeoutIntervalForResource = 1800
        config.urlCache = nil
        network.apply(to: config, for: url)
        return URLSession(configuration: config)
    }

    private func check(_ response: URLResponse) throws {
        guard let http = response as? HTTPURLResponse else { throw HaulError.notHTTP }
        guard http.statusCode == 200 else { throw HaulError.badStatus(http.statusCode) }
        // An https address must not have led to an unencrypted one.
        guard releases.scheme != "https" || http.url?.scheme == "https" else { throw HaulError.network("The connection is not secure.") }
    }

    private func fetch(_ url: URL) async throws -> (Data, URLResponse) {
        let session = session(for: url)
        defer { session.finishTasksAndInvalidate() }
        var request = URLRequest(url: url)
        network.prepare(&request)
        let (data, response) = try await session.data(for: request, delegate: NetworkAuthDelegate(network: network, link: nil))
        try check(response)
        return (data, response)
    }

    private func download(_ url: URL, to file: URL) async throws {
        let session = session(for: url)
        defer { session.finishTasksAndInvalidate() }
        var request = URLRequest(url: url)
        network.prepare(&request)
        let (temporary, response) = try await session.download(for: request, delegate: NetworkAuthDelegate(network: network, link: nil))
        defer { try? FileManager.default.removeItem(at: temporary) }
        try check(response)
        let size = (try FileManager.default.attributesOfItem(atPath: temporary.path)[.size] as? Int64) ?? 0
        guard size <= Self.maxZipBytes else { throw HaulError.tool("the download is too big.") }
        try FileManager.default.moveItem(at: temporary, to: file)
    }
}

/// `RangedReader` over a file on disk.
struct LocalFileReader: RangedReader {
    let file: URL
    func read(offset: Int64, count: Int) async throws -> Data {
        let handle = try FileHandle(forReadingFrom: file)
        defer { try? handle.close() }
        try handle.seek(toOffset: UInt64(offset))
        let data = try handle.read(upToCount: count) ?? Data()
        guard data.count == count else { throw HaulError.prematureEnd }
        return data
    }
}
