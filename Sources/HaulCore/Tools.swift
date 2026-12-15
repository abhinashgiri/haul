import Foundation

/// Finds the helper programs (yt-dlp, ffmpeg, deno) Haul relies on.
///
/// Search order: Haul's own updatable copy in Application Support, then the copy shipped inside
/// the app bundle, then Homebrew and the system PATH.
public enum Tools {
    public static var supportDirectory: URL {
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
        var candidates: [URL] = [binDirectory.appendingPathComponent(name)]
        candidates += bundledDirectories.map { $0.appendingPathComponent(name) }
        if !bundledOnly {
            for dir in ["/opt/homebrew/bin", "/usr/local/bin"] {
                candidates.append(URL(fileURLWithPath: dir).appendingPathComponent(name))
            }
            for dir in (ProcessInfo.processInfo.environment["PATH"] ?? "").split(separator: ":") {
                candidates.append(URL(fileURLWithPath: String(dir)).appendingPathComponent(name))
            }
        }
        return candidates.first { FileManager.default.isExecutableFile(atPath: $0.path) }
    }

    public static func require(_ name: String) throws -> URL {
        guard let url = find(name) else { throw HaulError.tool("\(name) was not found. Reinstall Haul or run: brew install \(name)") }
        return url
    }

    /// Options every yt-dlp run gets. YouTube needs a JavaScript engine: yt-dlp prefers Deno,
    /// but Haul ships the much smaller QuickJS, used whenever Deno is not installed.
    public static var ytdlpBaseArguments: [String] {
        var args: [String] = []
        if find("deno") == nil, let qjs = find("qjs") {
            args += ["--no-js-runtimes", "--js-runtimes", "quickjs:\(qjs.path)"]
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
    private let lock = NSLock()

    public init(_ executable: URL, _ arguments: [String]) {
        process.executableURL = executable
        process.arguments = arguments
        process.environment = Tools.childEnvironment
    }

    public func terminate() {
        lock.lock(); defer { lock.unlock() }
        if process.isRunning { process.terminate() }
    }

    /// `onLine` receives stdout line by line, for progress parsing.
    public func run(onLine: (@Sendable (String) -> Void)? = nil) async throws -> Result {
        let out = Pipe(), err = Pipe()
        process.standardOutput = out
        process.standardError = err
        process.standardInput = FileHandle.nullDevice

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
                do {
                    try process.run()
                } catch {
                    cont.resume(throwing: HaulError.tool("Could not start \(process.executableURL?.lastPathComponent ?? "tool"): \(error.localizedDescription)"))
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
