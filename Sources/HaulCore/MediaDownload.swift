import Foundation

/// Downloads a video (or its audio) from YouTube and the other sites yt-dlp supports.
///
/// yt-dlp works out the real stream addresses. When those are plain files (YouTube's are), Haul's
/// own multi-connection engine downloads the video and audio streams at the same time, and
/// ffmpeg joins them without re-encoding. Streamed formats (HLS) are handed to yt-dlp itself.
public final class MediaDownload: @unchecked Sendable {
    public enum Phase: String, Sendable { case downloading, merging, converting }

    public struct Progress: Sendable {
        public var phase: Phase
        public var received: Int64
        public var total: Int64?
        public var bytesPerSecond: Double
        public var connections: Int
        public var fraction: Double? {
            guard let total, total > 0 else { return nil }
            return min(1, Double(received) / Double(total))
        }
        public var eta: TimeInterval? {
            guard let total, bytesPerSecond > 1 else { return nil }
            return Double(max(0, total - received)) / bytesPerSecond
        }
    }

    public let info: MediaInfo
    public let option: QualityOption
    public let directory: URL
    public let connections: Int
    /// Connection count to start each stream at (learned from earlier downloads from the same site).
    public var startConnections: Int?
    /// false = open all connections at once instead of ramping up (see SegmentedDownload.Options.adaptive).
    public var adaptive = true
    /// Speed limits for this video. Its video and audio streams share each limiter, so together they
    /// stay within the limit (when one stream finishes, the other gets the whole allowance).
    public var limiters: [SpeedLimiter] = []
    /// Caps connections per server across downloads. nil = no cap.
    public var connectionGate: ConnectionGate?
    /// Proxy, logins and user agent for the stream downloads and yt-dlp.
    public var network: NetworkConfig = .current
    public var onProgress: (@Sendable (Progress) -> Void)?

    private let lock = NSLock()
    private func locked<T>(_ body: () throws -> T) rethrows -> T {
        lock.lock(); defer { lock.unlock() }
        return try body()
    }
    private var engines: [SegmentedDownload] = []
    private var child: ChildProcess?
    private var streamProgress: [Int: DownloadProgress] = [:]
    private var paused = false

    public init(info: MediaInfo, option: QualityOption, directory: URL, connections: Int = 8) {
        self.info = info
        self.option = option
        self.directory = directory
        self.connections = connections
    }

    // MARK: - Looking up a page

    /// Asks yt-dlp what is on a page. Throws if the page has no video yt-dlp understands.
    public static func fetchInfo(url: URL, cookiesFromBrowser: String? = nil,
                                 network: NetworkConfig = .current) async throws -> MediaInfo {
        let ytdlp = try Tools.require("yt-dlp")
        var args = Tools.ytdlpArguments(network: network) + ["--dump-json", "--no-playlist", "--no-warnings", "--no-progress"]
        if let browser = cookiesFromBrowser { args += ["--cookies-from-browser", browser] }
        args.append(url.absoluteString)
        let result = try await ChildProcess(ytdlp, args).run()
        guard result.status == 0, let line = result.stdout.split(separator: 10).first else {
            throw HaulError.tool(cleanError(result.stderr) ?? "No video found on this page.")
        }
        do {
            return try JSONDecoder().decode(MediaInfo.self, from: Data(line))
        } catch {
            throw HaulError.tool("Could not read the video details: \(error.localizedDescription)")
        }
    }

    /// Lists the videos in a playlist or channel without looking each one up.
    public static func fetchPlaylist(url: URL, network: NetworkConfig = .current) async throws -> (title: String, entries: [(id: String, title: String, url: String)]) {
        let ytdlp = try Tools.require("yt-dlp")
        let result = try await ChildProcess(ytdlp, Tools.ytdlpArguments(network: network) + ["--flat-playlist", "--dump-single-json", "--no-warnings", url.absoluteString]).run()
        guard result.status == 0,
              let json = try? JSONSerialization.jsonObject(with: result.stdout) as? [String: Any] else {
            throw HaulError.tool(cleanError(result.stderr) ?? "Could not read the playlist.")
        }
        let entries = (json["entries"] as? [[String: Any]] ?? []).compactMap { e -> (String, String, String)? in
            guard let id = e["id"] as? String else { return nil }
            let link = (e["url"] as? String).flatMap { $0.hasPrefix("http") ? $0 : nil }
                ?? "https://www.youtube.com/watch?v=\(id)"
            return (id, e["title"] as? String ?? id, link)
        }
        return (json["title"] as? String ?? "Playlist", entries.map { (id: $0.0, title: $0.1, url: $0.2) })
    }

    static func cleanError(_ stderr: String) -> String? {
        let line = stderr.split(separator: "\n").last { $0.contains("ERROR") } ?? stderr.split(separator: "\n").last
        guard let line else { return nil }
        return line.replacingOccurrences(of: "ERROR: ", with: "")
            .replacingOccurrences(of: #"\[[a-z:]+\] [\w-]+: "#, with: "", options: .regularExpression)
    }

    // MARK: - Control

    public func pause() {
        let (engines, child) = locked { () -> ([SegmentedDownload], ChildProcess?) in
            paused = true
            return (self.engines, self.child)
        }
        engines.forEach { $0.pause() }
        child?.terminate()
    }

    // MARK: - Running

    public func run() async throws -> URL {
        let work = directory.appendingPathComponent(".haul-media", isDirectory: true)
            .appendingPathComponent(Prober.sanitizeFilename("\(info.id)-\(option.id)"), isDirectory: true)
        try FileManager.default.createDirectory(at: work, withIntermediateDirectories: true)

        let streams = [option.video, option.audio].compactMap { $0 }
        let produced: URL
        if !streams.isEmpty, streams.allSatisfy(\.isDirectHTTP) {
            do {
                produced = try await runDirect(streams: streams, work: work)
            } catch let error as HaulError where error == .paused || error == .cancelled {
                throw error
            } catch {
                // The direct links were refused (expired, or the site wants extra checks).
                // yt-dlp knows the site's tricks, so let it try.
                produced = try await runWithYTDLP(work: work)
            }
        } else {
            produced = try await runWithYTDLP(work: work)
        }

        let target = uniqueDestination(for: finalName())
        try FileManager.default.moveItem(at: produced, to: target)
        try? FileManager.default.removeItem(at: work)
        if (try? FileManager.default.contentsOfDirectory(atPath: work.deletingLastPathComponent().path))?.isEmpty == true {
            try? FileManager.default.removeItem(at: work.deletingLastPathComponent())
        }
        return target
    }

    private func runDirect(streams: [MediaFormat], work: URL) async throws -> URL {
        let files: [URL] = try await withThrowingTaskGroup(of: (Int, URL).self) { group in
            for (index, format) in streams.enumerated() {
                guard let link = format.url.flatMap(URL.init(string:)) else { throw HaulError.tool("Missing stream address.") }
                var options = SegmentedDownload.Options()
                // The video stream is the big one; give it most of the connections.
                options.connections = index == 0 && streams.count > 1 ? connections : max(2, connections / 2)
                options.headers = format.http_headers ?? [:]
                options.maxRequestSize = format.downloader_options?.http_chunk_size
                options.resumeKey = "\(info.id)-\(format.format_id)"
                options.startConnections = startConnections
                options.adaptive = adaptive
                options.limiters = limiters
                options.connectionGate = connectionGate
                options.network = network
                let engine = SegmentedDownload(
                    url: link, destination: work.appendingPathComponent("stream\(index).\(format.ext)"), options: options)
                engine.onProgress = { [weak self] p in self?.update(stream: index, progress: p) }
                let stopped = locked { () -> Bool in
                    if paused { return true }
                    engines.append(engine)
                    return false
                }
                if stopped { throw HaulError.paused }
                group.addTask { (index, try await engine.run()) }
            }
            var results: [Int: URL] = [:]
            do {
                for try await (index, url) in group { results[index] = url }
            } catch {
                // One stream failing stops the others but keeps their progress for later.
                let all = locked { engines }
                all.forEach { $0.pause() }
                throw error
            }
            return streams.indices.map { results[$0]! }
        }
        locked { engines.removeAll() }
        return try await finish(files: files, work: work)
    }

    private func update(stream index: Int, progress: DownloadProgress) {
        let all = locked { () -> [DownloadProgress] in
            streamProgress[index] = progress
            return Array(streamProgress.values)
        }
        let totals = all.compactMap(\.total)
        onProgress?(Progress(
            phase: .downloading,
            received: all.reduce(0) { $0 + $1.received },
            total: totals.count == all.count ? totals.reduce(0, +) : option.estimatedSize,
            bytesPerSecond: all.reduce(0) { $0 + $1.bytesPerSecond },
            connections: all.reduce(0) { $0 + $1.activeConnections }))
    }

    /// Joins video and audio, or prepares an audio-only file, using ffmpeg without re-encoding
    /// (except MP3, which has to be encoded).
    private func finish(files: [URL], work: URL) async throws -> URL {
        let ffmpeg = try Tools.require("ffmpeg")
        let output = work.appendingPathComponent("output.\(option.fileExtension)")
        try? FileManager.default.removeItem(at: output)
        var args = ["-y", "-v", "error", "-nostdin"]
        for file in files { args += ["-i", file.path] }

        switch option.kind {
        case .video:
            onProgress?(Progress(phase: .merging, received: 0, total: nil, bytesPerSecond: 0, connections: 0))
            if files.count == 2 {
                args += ["-map", "0:v:0", "-map", "1:a:0"]
            }
            args += ["-c", "copy", "-movflags", "+faststart"]
            if option.video?.codecFamily == "H.264" || option.video?.codecFamily == "HEVC" {
                args += ["-tag:v", option.video?.codecFamily == "HEVC" ? "hvc1" : "avc1"]
            }
        case .audioM4A:
            onProgress?(Progress(phase: .merging, received: 0, total: nil, bytesPerSecond: 0, connections: 0))
            args += ["-vn", "-c", "copy"]
            if option.fileExtension == "m4a" { args += ["-movflags", "+faststart"] }
        case .audioMP3:
            onProgress?(Progress(phase: .converting, received: 0, total: nil, bytesPerSecond: 0, connections: 0))
            args += ["-vn", "-c:a", "libmp3lame", "-q:a", "0"]
        }
        if let title = info.title { args += ["-metadata", "title=\(title)"] }
        if let artist = info.uploader { args += ["-metadata", "artist=\(artist)"] }
        args.append(output.path)

        let child = ChildProcess(ffmpeg, args)
        locked { self.child = child }
        let result = try await child.run()
        let wasPaused = locked { () -> Bool in self.child = nil; return paused }
        if wasPaused { throw HaulError.paused }
        guard result.status == 0 else {
            throw HaulError.tool("Joining the video and audio failed: \(result.stderr.split(separator: "\n").last ?? "")")
        }
        return output
    }

    private func runWithYTDLP(work: URL) async throws -> URL {
        let ytdlp = try Tools.require("yt-dlp")
        guard let page = info.webpage_url else { throw HaulError.tool("No page address to give yt-dlp.") }
        // yt-dlp can't share our limiters, so it gets the strictest limit as it stands now.
        // Its --limit-rate applies to each parallel fragment download separately, so with a
        // limit it downloads one fragment at a time to keep the total within the limit.
        let limit = limiters.map(\.bytesPerSecond).filter { $0 > 0 }.min()
        let parallel = limit == nil ? max(1, connections) : 1
        var args = Tools.ytdlpArguments(network: network) + ["--no-playlist", "--no-warnings", "--newline", "--no-mtime",
                    "-N", String(parallel),
                    "-P", work.path, "-o", "output.%(ext)s",
                    "--progress-template",
                    "download:HAUL %(progress.downloaded_bytes)s %(progress.total_bytes)s %(progress.total_bytes_estimate)s %(progress.speed)s"]
        switch option.kind {
        case .video:
            let ids = [option.video, option.audio].compactMap { $0?.format_id }.joined(separator: "+")
            args += ["-f", ids.isEmpty ? "bv*+ba/b" : ids, "--merge-output-format", "mp4"]
        case .audioM4A:
            args += ["-f", option.audio?.format_id ?? "ba", "-x", "--audio-format", "m4a"]
        case .audioMP3:
            args += ["-f", option.audio?.format_id ?? "ba", "-x", "--audio-format", "mp3", "--audio-quality", "0"]
        }
        if let limit { args += ["--limit-rate", String(limit)] }
        args.append(page)

        let child = ChildProcess(ytdlp, args)
        locked { self.child = child }
        let result = try await child.run { [weak self] line in
            guard let self, line.hasPrefix("HAUL ") else { return }
            let parts = line.split(separator: " ").map(String.init)
            guard parts.count >= 5 else { return }
            let received = Int64(Double(parts[1]) ?? 0)
            let total = Double(parts[2]).map(Int64.init) ?? Double(parts[3]).map(Int64.init)
            self.onProgress?(Progress(phase: .downloading, received: received, total: total,
                                      bytesPerSecond: Double(parts[4]) ?? 0, connections: parallel))
        }
        let wasPaused = locked { () -> Bool in self.child = nil; return paused }
        if wasPaused { throw HaulError.paused }
        guard result.status == 0 else {
            throw HaulError.tool(Self.cleanError(result.stderr) ?? "yt-dlp failed.")
        }
        let made = (try? FileManager.default.contentsOfDirectory(at: work, includingPropertiesForKeys: nil)) ?? []
        guard let output = made.first(where: { $0.lastPathComponent.hasPrefix("output.") && !$0.pathExtension.hasSuffix("part") }) else {
            throw HaulError.tool("yt-dlp finished but no file was produced.")
        }
        return output
    }

    // MARK: - Names

    func finalName() -> String {
        let title = Prober.sanitizeFilename(info.displayTitle)
        if option.kind == .video { return "\(title) [\(option.id)].\(option.fileExtension)" }
        return "\(title).\(option.fileExtension)"
    }

    private func uniqueDestination(for name: String) -> URL {
        let fm = FileManager.default
        let first = directory.appendingPathComponent(name)
        var target = first
        var n = 1
        while fm.fileExists(atPath: target.path) {
            let base = first.deletingPathExtension().lastPathComponent
            target = directory.appendingPathComponent("\(base) (\(n)).\(first.pathExtension)")
            n += 1
        }
        return target
    }
}
