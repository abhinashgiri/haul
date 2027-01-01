import Darwin
import Foundation

/// Finds the helper programs (yt-dlp, ffmpeg, deno) Haul relies on.
///
/// Search order: Haul's own copy in Application Support, then the copy shipped inside
/// the app bundle, then Homebrew and the system PATH. yt-dlp has its own rules: `YtDlpStore`.
public enum Tools {
    /// Tests: programs to use instead of the real ones, for the current task and its children.
    @TaskLocal static var overrides: [String: URL] = [:]

    /// ~/Library/Application Support/Haul. HAUL_SUPPORT_DIR puts it elsewhere (tests, trying a build).
    public static var supportDirectory: URL {
        if let other = ProcessInfo.processInfo.environment["HAUL_SUPPORT_DIR"], !other.isEmpty {
            return URL(fileURLWithPath: other, isDirectory: true)
        }
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        return base.appendingPathComponent("Haul", isDirectory: true)
    }

    public static var binDirectory: URL { supportDirectory.appendingPathComponent("bin", isDirectory: true) }

    /// Folders inside Haul.app that hold bundled helpers: Resources/bin for the app itself, and the
    /// same folder found from Contents/Helpers for the command-line tool shipped next to it.
    static var bundledDirectories: [URL] {
        var dirs: [URL] = []
        if let resources = Bundle.main.resourceURL { dirs.append(resources.appendingPathComponent("bin")) }
        if let exe = Bundle.main.executableURL?.resolvingSymlinksInPath() {
            dirs.append(exe.deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("Resources/bin"))
        }
        return dirs
    }

    /// Set HAUL_BUNDLED_ONLY=1 to ignore Homebrew and PATH, as on a Mac that has only Haul installed.
    static var bundledOnly: Bool { ProcessInfo.processInfo.environment["HAUL_BUNDLED_ONLY"] == "1" }

    public static func find(_ name: String) -> URL? {
        if let override = overrides[name] { return override }
        if name == "yt-dlp" { return YtDlpStore.shared.resolve()?.executable }
        let own = [binDirectory] + bundledDirectories
        return own.map { $0.appendingPathComponent(name) }.first(where: isProgram) ?? findOutside(name)
    }

    /// Homebrew's or the PATH's copy.
    static func findOutside(_ name: String) -> URL? {
        guard !bundledOnly else { return nil }
        let path = (ProcessInfo.processInfo.environment["PATH"] ?? "").split(separator: ":").map(String.init)
        return (["/opt/homebrew/bin", "/usr/local/bin"] + path)
            .map { URL(fileURLWithPath: $0).appendingPathComponent(name) }.first(where: isProgram)
    }

    /// An executable file (a folder is "executable" too).
    static func isProgram(_ url: URL) -> Bool {
        var isFolder: ObjCBool = false
        return FileManager.default.fileExists(atPath: url.path, isDirectory: &isFolder) && !isFolder.boolValue
            && FileManager.default.isExecutableFile(atPath: url.path)
    }

    /// yt-dlp, held so that an update doesn't replace it while it runs. Release the lease when the program has ended.
    static func ytdlp() async throws -> YtDlpStore.Lease {
        if let override = overrides["yt-dlp"] {
            return YtDlpStore.Lease(copy: .init(kind: .external, executable: override, version: nil), lock: nil)
        }
        return try await YtDlpStore.shared.lease()
    }

    public static func require(_ name: String) throws -> URL {
        guard let url = find(name) else { throw HaulError.tool("\(name) was not found. Reinstall Haul or run: brew install \(name)") }
        return url
    }

    /// Haul's addition to yt-dlp (repo folder YtDlpPlugin), which remembers YouTube's prepared player script so that only
    /// the first lookup after YouTube changes it is slow. HAUL_YTDLP_PLUGIN gives another folder (trying a build).
    static var ytdlpPlugin: URL? {
        var folders = bundledDirectories.map { $0.deletingLastPathComponent().appendingPathComponent("YtDlpPlugin", isDirectory: true) }
        if let other = ProcessInfo.processInfo.environment["HAUL_YTDLP_PLUGIN"], !other.isEmpty {
            folders = [URL(fileURLWithPath: other, isDirectory: true)]
        }
        return folders.first { FileManager.default.fileExists(atPath: $0.appendingPathComponent("haul").path) }
    }

    /// The prepared player scripts. Run as scripts, so only this user may read or write the folder (the plugin sees to it).
    static var playerCache: URL { supportDirectory.appendingPathComponent("Player cache", isDirectory: true) }

    /// Contents/Helpers/haul-js: macOS' JavaScript engine as a small program, for that plugin.
    static var fastJavaScript: URL? {
        guard let exe = Bundle.main.executableURL?.resolvingSymlinksInPath() else { return nil }
        let folder = exe.deletingLastPathComponent()
        return [folder, folder.deletingLastPathComponent().appendingPathComponent("Helpers")]
            .map { $0.appendingPathComponent("haul-js") }.first(where: isProgram)
    }

    /// Options every yt-dlp run gets. YouTube needs a JavaScript engine: Haul ships QuickJS, which its plugin uses. Without
    /// the plugin Deno goes first when it is installed (yt-dlp's own preference); with it Deno is only the reserve.
    public static var ytdlpBaseArguments: [String] {
        var args: [String] = []
        let hasDeno = find("deno") != nil
        if let qjs = find("qjs") {
            if !hasDeno { args += ["--no-js-runtimes"] }
            if !hasDeno || ytdlpPlugin != nil { args += ["--js-runtimes", "quickjs:\(qjs.path)"] }
            if let plugin = ytdlpPlugin { args += ["--plugin-dirs", plugin.path] }
        }
        if let ffmpeg = find("ffmpeg") { args += ["--ffmpeg-location", ffmpeg.deletingLastPathComponent().path] }
        return args
    }

    /// `ytdlpBaseArguments` plus the network settings (proxy, user agent; see `NetworkConfig.ytdlpArguments`).
    public static func ytdlpArguments(network: NetworkConfig = .current) -> [String] {
        ytdlpBaseArguments + network.ytdlpArguments()
    }

    /// PATH for child processes, so yt-dlp can find deno and ffmpeg next to it.
    static var childEnvironment: [String: String] {
        var env = ProcessInfo.processInfo.environment
        var dirs = [binDirectory.path] + bundledDirectories.map(\.path)
        if bundledOnly {
            dirs += ["/usr/bin", "/bin"]
        } else {
            dirs += ["/opt/homebrew/bin", "/usr/local/bin", env["PATH"] ?? "/usr/bin:/bin"]
        }
        env["PATH"] = dirs.joined(separator: ":")
        env["HAUL_PLAYER_CACHE"] = playerCache.path
        env["HAUL_JSC"] = fastJavaScript?.path
        return env
    }
}

/// Runs a helper program. Output is read while the program runs, so large output cannot block it.
public final class ChildProcess: @unchecked Sendable {
    public struct Result: Sendable {
        public var status: Int32
        public var stdout: Data
        public var stderr: String
    }

    private let process = Process()
    private let input: Data?
    private let lock = NSLock()
    private var stopped = false

    /// `input` is given to the program on its standard input (never written to disk).
    public init(_ executable: URL, _ arguments: [String], input: Data? = nil) {
        self.input = input
        process.executableURL = executable
        process.arguments = arguments
        process.environment = Tools.childEnvironment
    }

    /// Stops the program and the programs it started (yt-dlp runs QuickJS and ffmpeg). Before `run`: it won't start.
    public func terminate() {
        lock.lock(); defer { lock.unlock() }
        stopped = true
        guard process.isRunning else { return }
        let pid = process.processIdentifier
        let helpers = Self.descendants(of: pid)
        process.terminate()
        helpers.forEach { kill($0, SIGTERM) }
        // Still there after 2 s: no more asking.
        DispatchQueue.global().asyncAfter(deadline: .now() + 2) { [process] in
            if process.isRunning { kill(pid, SIGKILL) }
        }
    }

    private static func descendants(of pid: pid_t) -> [pid_t] {
        var found: [pid_t] = [], next = [pid]
        while let parent = next.popLast(), found.count < 256 {
            var children = [pid_t](repeating: 0, count: 64)
            let n = proc_listchildpids(parent, &children, Int32(children.count * MemoryLayout<pid_t>.size))
            guard n > 0 else { continue }
            let some = children.prefix(Int(min(n, 64))).filter { $0 > 0 }
            found += some
            next += some
        }
        return found
    }

    /// Like `run`, but stops the program and throws when it takes longer than `timeout`.
    func run(timeout: TimeInterval) async throws -> Result {
        try await withThrowingTaskGroup(of: Result?.self) { group in
            group.addTask { try await self.run() }
            group.addTask {
                try await Task.sleep(nanoseconds: UInt64(timeout * 1e9))
                return nil
            }
            defer { group.cancelAll() }
            guard let first = try await group.next(), let result = first else {
                throw HaulError.tool("\(process.executableURL?.lastPathComponent ?? "The program") did not finish in time.")
            }
            return result
        }
    }

    /// `onLine` receives stdout line by line, for progress parsing. Throws `CancellationError` if stopped before it started.
    public func run(onLine: (@Sendable (String) -> Void)? = nil) async throws -> Result {
        let out = Pipe(), err = Pipe()
        process.standardOutput = out
        process.standardError = err
        let feed = input == nil ? nil : Pipe()
        process.standardInput = feed ?? FileHandle.nullDevice

        let collected = Collected()
        out.fileHandleForReading.readabilityHandler = { handle in
            let data = handle.availableData
            guard !data.isEmpty else { return }
            collected.appendOut(data, onLine: onLine)
        }
        err.fileHandleForReading.readabilityHandler = { handle in
            let data = handle.availableData
            guard !data.isEmpty else { return }
            collected.appendErr(data)
        }

        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Result, Error>) in
                process.terminationHandler = { p in
                    out.fileHandleForReading.readabilityHandler = nil
                    err.fileHandleForReading.readabilityHandler = nil
                    // Pick up anything still buffered.
                    collected.appendOut(out.fileHandleForReading.readDataToEndOfFile(), onLine: onLine)
                    collected.appendErr(err.fileHandleForReading.readDataToEndOfFile())
                    collected.flush(onLine: onLine)
                    cont.resume(returning: Result(status: p.terminationStatus, stdout: collected.out,
                                                  stderr: String(decoding: collected.err, as: UTF8.self)))
                }
                // Started under the lock, so a `terminate` either comes first (nothing starts) or finds it running.
                lock.lock()
                let failure: Error?
                if stopped {
                    failure = CancellationError()
                } else {
                    do { try process.run(); failure = nil } catch {
                        failure = HaulError.tool("Could not start \(process.executableURL?.lastPathComponent ?? "tool"): \(error.localizedDescription)")
                    }
                }
                lock.unlock()
                if let failure {
                    out.fileHandleForReading.readabilityHandler = nil
                    err.fileHandleForReading.readabilityHandler = nil
                    return cont.resume(throwing: failure)
                }
                if let feed, let input {
                    // A program that stops reading must not take Haul down with a SIGPIPE.
                    _ = fcntl(feed.fileHandleForWriting.fileDescriptor, F_SETNOSIGPIPE, 1)
                    DispatchQueue.global(qos: .userInitiated).async {
                        try? feed.fileHandleForWriting.write(contentsOf: input)
                        try? feed.fileHandleForWriting.close()
                    }
                }
            }
        } onCancel: {
            self.terminate()
        }
    }

    private final class Collected: @unchecked Sendable {
        private let lock = NSLock()
        var out = Data()
        var err = Data()
        private var partial = Data()

        func appendOut(_ data: Data, onLine: (@Sendable (String) -> Void)?) {
            guard !data.isEmpty else { return }
            lock.lock()
            out.append(data)
            var lines: [String] = []
            if onLine != nil {
                partial.append(data)
                while let nl = partial.firstIndex(where: { $0 == 10 || $0 == 13 }) {
                    lines.append(String(decoding: partial[partial.startIndex..<nl], as: UTF8.self))
                    partial.removeSubrange(partial.startIndex...nl)
                }
            }
            lock.unlock()
            lines.filter { !$0.isEmpty }.forEach { onLine?($0) }
        }

        func appendErr(_ data: Data) {
            lock.lock(); err.append(data); lock.unlock()
        }

        func flush(onLine: (@Sendable (String) -> Void)?) {
            lock.lock()
            let rest = String(decoding: partial, as: UTF8.self)
            partial.removeAll()
            lock.unlock()
            if !rest.isEmpty { onLine?(rest) }
        }
    }
}
