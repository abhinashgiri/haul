import Foundation

/// Downloads one file over several connections at once.
///
/// How it stays fast:
/// - The file is split into ranges, each fetched on its **own URLSession** so every range gets
///   its own TCP connection (a shared session would multiplex them over one HTTP/2 connection).
/// - **Dynamic re-splitting**: when a connection finishes its range it takes over the back half
///   of the largest range still in progress, so every connection stays busy until the end.
/// - Bytes are written straight into a pre-sized file with `pwrite`; there is no merge step.
/// - Progress is saved every second, so a paused, crashed or interrupted download resumes.
///
/// All mutable state lives on one serial queue; URLSession delegate callbacks are delivered there.
/// ftp:// links use the same segments, re-splitting, resume state, limits and ramp; only fetching a range differs
/// (each worker keeps a logged-in FTP control connection and sends REST + RETR per range, see the FTP section).
public final class SegmentedDownload: NSObject, URLSessionDataDelegate, @unchecked Sendable {
    public struct Options: Sendable {
        public var connections = 8
        /// Ranges are never split below twice this size.
        public var minSegmentSize: Int64 = 512 * 1024
        /// Failed attempts a single connection may make before it is retired.
        public var maxRetries = 8
        public var headers: [String: String] = [:]
        /// Bytes per second, or nil for no limit. This download only.
        public var speedLimit: Int64?
        /// Limiters shared with other downloads or streams (for example one per-download limit for
        /// the video and audio of one video, and a total limit for all downloads). The download
        /// goes no faster than the strictest of these and `speedLimit`.
        public var limiters: [SpeedLimiter] = []
        /// Caps connections to this server across all downloads that share the gate. nil = no cap.
        public var connectionGate: ConnectionGate?
        public var timeout: TimeInterval = 30
        /// Start with one connection and add more only while they make the download faster.
        /// Protects against servers that slow down or block clients opening many connections.
        /// false = open all `connections` at once (still fewer if the server objects).
        public var adaptive = true
        /// Largest byte range asked for in one request. Some servers (YouTube) throttle large
        /// requests, so ranges are fetched in pieces of at most this size. nil = no cap.
        public var maxRequestSize: Int64?
        /// Matches saved progress to this key instead of the URL, for links that expire and
        /// change between sessions (video sites). Size must still match.
        public var resumeKey: String?
        /// HTTP statuses that mean "this link is no longer good" (403/410 for signed links): with one connection left
        /// and refused twice in a row, the download stops (keeping its data) instead of trying for minutes.
        public var refusedStatuses: Set<Int> = []
        /// With `adaptive`, the connection count to start at (for example what worked last time
        /// on this site). The engine still backs off if the server objects.
        public var startConnections: Int?
        /// Proxy, site logins (HTTP Basic/Digest and FTP) and user agent. Defaults to `NetworkConfig.current`
        /// at the time the options are made.
        public var network: NetworkConfig = .current
        public init() {}
    }

    public let url: URL
    public let destination: URL
    public let options: Options
    /// Called on an internal queue about four times a second, and once more at the end.
    public var onProgress: (@Sendable (DownloadProgress) -> Void)?
    public private(set) var info: RemoteInfo?
    /// The connection count that worked best, for remembering per site. Read after `run()`.
    public var bestConnections: Int { queue.sync { ramp.learned } }

    public var partURL: URL { destination.appendingPathExtension("haul") }
    var stateURL: URL { destination.appendingPathExtension("haul-state") }

    private let queue = DispatchQueue(label: "haul.download", qos: .userInitiated)
    private let delegateQueue = OperationQueue()

    private var fd: Int32 = -1
    private var segments: [Segment] = []
    private var workers: [Worker] = []
    private var rangeMode = true
    private var finished = false
    private var continuation: CheckedContinuation<URL, Error>?
    private var timer: DispatchSourceTimer?
    private var ticks = 0
    private var lastError: Error?

    // Speed measurement
    private var lastSampleBytes: Int64 = 0
    private var lastSampleTime = DispatchTime.now()
    private var smoothedSpeed: Double = 0

    // Adaptive connection count
    private var level = 1                 // connections we want right now
    private var ramp = ConnectionRamp()   // decisions; its maxLevel is the ceiling
    private var nextWorkerID = 0
    private static var now: Double { Double(DispatchTime.now().uptimeNanoseconds) / 1e9 }

    // The server asked to wait (429/503): no requests before quietUntil, then one goes ahead and the others follow
    // once it is answered.
    private var quietUntil = 0.0
    private var refusals = 0              // waits in a row without an answer
    private var refusedAt: Double?        // when the last such wait began after things went well
    private weak var scout: Worker?

    // Speed limit (token buckets, see SpeedLimiter)
    private let limiters: [SpeedLimiter]
    private var throttled = false
    /// More connections were wanted but the per-server cap had none free.
    private var waitingForGate = false

    private final class Worker {
        let id: Int
        var session: URLSession!
        var task: URLSessionDataTask?
        var segmentIndex: Int?
        var requestEnd: Int64 = 0
        var failures = 0
        var holdsGateSlot = false
        /// FTP: the logged-in control connection (kept between ranges) and the running transfer.
        var ftp: FTPSession?
        var ftpTask: Task<Void, Never>?
        var ftpRun = 0
        /// A request or FTP transfer is running.
        var busy: Bool { task != nil || ftpTask != nil }
        /// Stops whatever is running; `closeFTP` also logs out of the FTP server.
        func cancelWork(closeFTP: Bool) {
            task?.cancel()
            task = nil
            if let running = ftpTask {
                // A transfer stopped mid-way leaves the control connection in an unknown state: log in afresh next time.
                ftp?.broken = true
                running.cancel()
            }
            ftpTask = nil
            ftpRun = 0
            if closeFTP {
                ftp?.close()
                ftp = nil
            }
        }
        /// Has received data (the ramp measures a level once all its connections flow).
        var gotBytes = false
        /// Data since this connection last broke off, and how often in a row it broke off before bringing much. One that
        /// never brought anything counts double: most likely the server doesn't take it.
        var bytesSinceDrop: Int64 = 0
        var shortDrops = 0
        /// Holds its range until the server takes requests again (see `waitForServer`).
        var waiting = false
        init(id: Int) { self.id = id }
    }

    public init(url: URL, destination: URL, options: Options = Options()) {
        self.url = url
        self.destination = destination
        self.options = options
        self.limiters = (options.speedLimit.map { [SpeedLimiter(bytesPerSecond: $0)] } ?? []) + options.limiters
        super.init()
        delegateQueue.maxConcurrentOperationCount = 1
        delegateQueue.underlyingQueue = queue
    }

    // MARK: - Public control

    /// Downloads the file and returns where it was saved. Throws `HaulError.paused` after `pause()`.
    /// Pass `info` to skip probing when the caller already probed.
    public func run(info knownInfo: RemoteInfo? = nil) async throws -> URL {
        let info: RemoteInfo
        if let knownInfo { info = knownInfo } else {
            info = try await Prober.probe(url: url, headers: options.headers, timeout: options.timeout, network: options.network)
        }
        self.info = info
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (cont: CheckedContinuation<URL, Error>) in
                queue.async { self.begin(info: info, continuation: cont) }
            }
        } onCancel: {
            self.pause()
        }
    }

    /// Stops the download and keeps the partial file so `run()` can resume it later.
    public func pause() {
        queue.async { self.stop(with: .failure(HaulError.paused), keepPartial: true) }
    }

    /// Stops the download and deletes the partial file.
    public func cancel() {
        queue.async { self.stop(with: .failure(HaulError.cancelled), keepPartial: false) }
    }

    // MARK: - Start

    private func begin(info: RemoteInfo, continuation: CheckedContinuation<URL, Error>) {
        guard !finished else {
            // Paused or cancelled while the server was still being probed.
            return continuation.resume(throwing: lastError ?? HaulError.paused)
        }
        self.continuation = continuation
        let fm = FileManager.default
        do {
            try fm.createDirectory(at: destination.deletingLastPathComponent(), withIntermediateDirectories: true)
        } catch {
            return stop(with: .failure(HaulError.io(error.localizedDescription)), keepPartial: false)
        }

        rangeMode = info.acceptsRanges && info.size != nil
        let resumed = rangeMode ? loadState(matching: info) : nil
        if resumed == nil { try? fm.removeItem(at: partURL) }

        fd = open(partURL.path, O_RDWR | O_CREAT, 0o644)
        guard fd >= 0 else {
            return stop(with: .failure(HaulError.io(String(cString: strerror(errno)))), keepPartial: false)
        }

        if let size = info.size {
            if size == 0 { return complete() }
            if rangeMode, ftruncate(fd, size) != 0 {
                return stop(with: .failure(HaulError.io(String(cString: strerror(errno)))), keepPartial: false)
            }
        }

        if let resumed {
            segments = resumed
        } else if rangeMode, let size = info.size {
            segments = Self.split(size: size, parts: options.connections, minSize: options.minSegmentSize)
        } else {
            ftruncate(fd, 0)
            segments = [Segment(start: 0, end: info.size.map { $0 - 1 } ?? .max, received: 0)]
        }

        if segments.allSatisfy(\.isDone) { return complete() }

        lastSampleBytes = receivedBytes
        ramp.maxLevel = rangeMode ? max(1, options.connections) : 1
        setLevel(options.adaptive ? (options.startConnections ?? 1) : ramp.maxLevel)
        startTimer()
    }

    static func split(size: Int64, parts: Int, minSize: Int64) -> [Segment] {
        let n = Int64(max(1, min(Int64(parts), size / max(1, minSize))))
        let chunk = size / n
        return (0..<n).map { i in
            let start = i * chunk
            let end = i == n - 1 ? size - 1 : start + chunk - 1
            return Segment(start: start, end: end, received: 0)
        }
    }

    private func makeSession() -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = options.timeout
        config.timeoutIntervalForResource = 7 * 24 * 3600
        config.httpMaximumConnectionsPerHost = 1
        config.urlCache = nil
        config.requestCachePolicy = .reloadIgnoringLocalAndRemoteCacheData
        options.network.apply(to: config, for: info?.finalURL ?? url)
        return URLSession(configuration: config, delegate: self, delegateQueue: delegateQueue)
    }

    // MARK: - Scheduling

    private func assignWork(_ worker: Worker) {
        guard !finished else { return }
        if let index = nextSegment() {
            startRequest(worker, segment: index)
        } else {
            worker.segmentIndex = nil
            worker.cancelWork(closeFTP: false)
            checkCompletion()
        }
    }

    /// An unowned unfinished range if there is one; otherwise split the largest range in progress.
    private func nextSegment() -> Int? {
        let owned = Set(workers.compactMap(\.segmentIndex))
        if let free = segments.indices.first(where: { !segments[$0].isDone && !owned.contains($0) }) {
            return free
        }
        guard rangeMode else { return nil }

        var best: Int?
        var bestRemaining: Int64 = 0
        for index in owned where !segments[index].isDone && segments[index].remaining > bestRemaining {
            best = index
            bestRemaining = segments[index].remaining
        }
        guard let best, bestRemaining >= 2 * options.minSegmentSize else { return nil }

        let middle = segments[best].position + bestRemaining / 2
        segments.append(Segment(start: middle, end: segments[best].end, received: 0))
        segments[best].end = middle - 1
        return segments.count - 1
    }

    private func startRequest(_ worker: Worker, segment index: Int) {
        guard let info else { return }
        if isFTP { return startFTP(worker, segment: index) }
        worker.segmentIndex = index
        worker.waiting = refusals > 0 && (Self.now < quietUntil || (scout != nil && scout !== worker))
        if worker.waiting { return }
        if refusals > 0 { scout = worker }
        var request = URLRequest(url: info.finalURL)
        for (key, value) in options.headers { request.setValue(value, forHTTPHeaderField: key) }
        if let ua = info.userAgent { request.setValue(ua, forHTTPHeaderField: "User-Agent") }
        options.network.prepare(&request)
        request.setValue("identity", forHTTPHeaderField: "Accept-Encoding")
        if rangeMode {
            let segment = segments[index]
            var end = segment.end
            var cap = options.maxRequestSize.flatMap { $0 > 0 ? $0 : nil }
            if let paced = pacedRequestSize { cap = min(cap ?? .max, paced) }
            if let cap { end = min(end, segment.position + cap - 1) }
            worker.requestEnd = end
            request.setValue("bytes=\(segment.position)-\(end)", forHTTPHeaderField: "Range")
            let validator = options.network.ignoreModifiedTimeOnResume
                ? info.etag.flatMap { $0.hasPrefix("W/") ? nil : $0 } : info.ifRangeValidator
            if let validator {
                request.setValue(validator, forHTTPHeaderField: "If-Range")
            }
        }
        let task = worker.session.dataTask(with: request)
        task.taskDescription = String(worker.id)
        worker.task = task
        // While throttled it stays suspended; the end of the pause resumes every worker's task.
        if !throttled { task.resume() }
    }

    /// Under a speed limit, ask for pieces of about half a second's worth of data. A paused
    /// connection otherwise keeps filling the network buffers (megabytes, even on one connection),
    /// which then arrive in one burst and stall the download for seconds while the limit catches up.
    private var pacedRequestSize: Int64? {
        guard let rate = limiters.map(\.bytesPerSecond).filter({ $0 > 0 }).min() else { return nil }
        let perWorker = rate / Int64(2 * max(1, workers.count))
        return min(16 << 20, max(128 << 10, perWorker))
    }

    private func worker(for task: URLSessionTask) -> Worker? {
        guard let id = task.taskDescription.flatMap(Int.init) else { return nil }
        return workers.first { $0.id == id && $0.task === task }
    }

    // MARK: - URLSession delegate (runs on `queue`)

    public func urlSession(_ session: URLSession, task: URLSessionTask, didReceive challenge: URLAuthenticationChallenge,
                           completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        let (disposition, credential) = options.network.answer(challenge, task: task, link: url)
        completionHandler(disposition, credential)
    }

    public func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                           newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(options.network.redirected(request))
    }

    public func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse,
                           completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        guard !finished, let worker = worker(for: dataTask), let index = worker.segmentIndex,
              let http = response as? HTTPURLResponse else {
            completionHandler(.cancel)
            return
        }

        if http.statusCode == 429 || http.statusCode == 503 {
            completionHandler(.cancel)
            let wait = RetryAfter.seconds(http.value(forHTTPHeaderField: "Retry-After"))
            return retry(worker, error: HaulError.badStatus(http.statusCode), refused: true, retryAfter: wait)
        }
        if rangeMode {
            switch http.statusCode {
            case 206:
                let expected = segments[index].position
                let contentRange = http.value(forHTTPHeaderField: "Content-Range") ?? ""
                guard Prober.parseContentRangeStart(contentRange) == expected else {
                    completionHandler(.cancel)
                    return stop(with: .failure(HaulError.unexpectedRange(expected: expected, got: contentRange)),
                                keepPartial: true)
                }
            case 401, 407:
                // The login is missing or wrong; retrying won't change that.
                completionHandler(.cancel)
                return stop(with: .failure(HaulError.badStatus(http.statusCode)), keepPartial: true)
            case 200:
                completionHandler(.cancel)
                // Either If-Range failed (file changed) or the server dropped range support.
                return stop(with: .failure(HaulError.serverIgnoredRange), keepPartial: false)
            default:
                completionHandler(.cancel)
                return retry(worker, error: HaulError.badStatus(http.statusCode))
            }
        } else if http.statusCode == 401 || http.statusCode == 407 {
            completionHandler(.cancel)
            return stop(with: .failure(HaulError.badStatus(http.statusCode)), keepPartial: false)
        } else if !(200..<300).contains(http.statusCode) {
            completionHandler(.cancel)
            return retry(worker, error: HaulError.badStatus(http.statusCode))
        }
        completionHandler(.allow)
        if refusals > 0 {
            refusals = 0
            scout = nil
            sendWaiting()
        }
    }

    public func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        guard !finished, let worker = worker(for: dataTask), let index = worker.segmentIndex else { return }

        let position = segments[index].position
        var count = Int64(data.count)
        if segments[index].end != .max {
            count = min(count, segments[index].end - position + 1)
        }
        guard count > 0 else { return }

        do {
            try write(data, count: Int(count), at: position)
        } catch {
            return stop(with: .failure(error), keepPartial: true)
        }
        segments[index].received += count
        worker.failures = 0
        worker.gotBytes = true
        worker.bytesSinceDrop += count
        applySpeedLimit(adding: count)

        if rangeMode && segments[index].isDone {
            // This range is finished (possibly early, because another connection took its tail).
            worker.task = nil
            dataTask.cancel()
            if segments[index].end < worker.requestEnd, ramp.wasPushedBack {
                // The server was still sending. It counts connections, so let it notice that this one ended before
                // the next one comes, or it refuses that as one too many.
                worker.segmentIndex = nil
                queue.asyncAfter(deadline: .now() + 0.1) { [weak self, weak worker] in
                    guard let self, let worker, self.workers.contains(where: { $0 === worker }),
                          !worker.busy, worker.segmentIndex == nil else { return }
                    self.assignWork(worker)
                }
                return checkCompletion()
            }
            assignWork(worker)
        }
    }

    public func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        guard !finished, let worker = worker(for: task), let index = worker.segmentIndex else { return }
        worker.task = nil

        if let error {
            if (error as NSError).code == NSURLErrorCancelled { return }
            return retry(worker, error: HaulError.network(error.localizedDescription))
        }
        transferEnded(worker, segment: index)
    }

    /// A request or FTP transfer reached the end of its data.
    private func transferEnded(_ worker: Worker, segment index: Int) {
        if rangeMode {
            if segments[index].isDone {
                assignWork(worker)
            } else if segments[index].position > worker.requestEnd {
                startRequest(worker, segment: index)   // next piece of a capped range
            } else {
                retry(worker, error: HaulError.prematureEnd)
            }
        } else {
            let got = segments[index].position
            if let size = info?.size, got != size { return retry(worker, error: HaulError.prematureEnd) }
            segments[index].end = got - 1
            complete()
        }
    }

    // MARK: - FTP

    private var isFTP: Bool { ["ftp", "ftps"].contains((info?.finalURL ?? url).scheme?.lowercased() ?? "") }
    private var nextFTPRun = 0

    private enum FTPStep { case keepReading, segmentDone, stop }
    private enum FTPEnd { case bodyEnded, segmentDone, failed(Error) }

    /// Fetches one range over FTP: REST <start> + RETR on a new passive data connection, on the worker's own
    /// control connection. FTP can't ask for an end, so the transfer is stopped when the range is done (the data
    /// connection is reset and the control connection resynchronised), except for the file's last range, which
    /// reads to the end so the server confirms the transfer. Runs in a Task; all engine state is touched on `queue`.
    private func startFTP(_ worker: Worker, segment index: Int) {
        guard let info else { return }
        worker.segmentIndex = index
        nextFTPRun += 1
        let run = nextFTPRun
        worker.ftpRun = run
        let start = rangeMode ? segments[index].position : 0
        let session = worker.ftp
        let target = info.finalURL
        worker.ftpTask = Task { [weak self, weak worker] in
            guard let self, let worker else { return }
            await self.runFTP(worker, run: run, session: session, target: target, start: start, index: index)
        }
    }

    private func onQueue<T>(_ body: @escaping () -> T) async -> T {
        await withCheckedContinuation { cont in queue.async { cont.resume(returning: body()) } }
    }

    private func isCurrent(_ worker: Worker, run: Int) -> Bool {
        !finished && worker.ftpRun == run && workers.contains { $0 === worker }
    }

    private func runFTP(_ worker: Worker, run: Int, session existing: FTPSession?, target: URL, start: Int64, index: Int) async {
        var session = existing
        do {
            let path = try FTPParse.path(of: target)
            if session == nil || session!.broken {
                session?.close()
                let fresh = try await FTPSession.open(url: target, network: options.network, link: url, timeout: options.timeout)
                let keep = await onQueue { () -> Bool in
                    guard self.isCurrent(worker, run: run) else { return false }
                    worker.ftp = fresh
                    return true
                }
                if !keep { fresh.close(); return }
                session = fresh
            }
            guard let session else { return }
            let data = try await session.retrieve(path, offset: start)
            while true {
                let chunk = try await data.receive(max: 256 * 1024, timeout: options.timeout)
                if chunk.isEmpty {
                    try await session.finishTransfer()
                    await onQueue { self.ftpEnded(worker, run: run, index: index, .bodyEnded) }
                    return
                }
                switch await onQueue({ self.ftpReceived(worker, run: run, index: index, chunk) }) {
                case .stop:
                    data.close(reset: true)
                    return
                case .segmentDone:
                    await session.abortTransfer()
                    await onQueue { self.ftpEnded(worker, run: run, index: index, .segmentDone) }
                    return
                case .keepReading:
                    // Under a speed limit: hold off reading while throttled (the server stops when buffers fill).
                    while await onQueue({ self.throttled && self.isCurrent(worker, run: run) }) {
                        try await Task.sleep(nanoseconds: 20_000_000)
                    }
                }
            }
        } catch {
            if Task.isCancelled { return }
            session?.close()
            await onQueue { self.ftpEnded(worker, run: run, index: index, .failed(error)) }
        }
    }

    /// Writes FTP data like `didReceive data` does for HTTP (on `queue`).
    private func ftpReceived(_ worker: Worker, run: Int, index: Int, _ data: Data) -> FTPStep {
        guard isCurrent(worker, run: run), worker.segmentIndex == index else { return .stop }
        let position = segments[index].position
        var count = Int64(data.count)
        if segments[index].end != .max { count = max(0, min(count, segments[index].end - position + 1)) }
        if count > 0 {
            do {
                try write(data, count: Int(count), at: position)
            } catch {
                stop(with: .failure(error), keepPartial: true)
                return .stop
            }
            segments[index].received += count
            worker.failures = 0
            worker.gotBytes = true
            worker.bytesSinceDrop += count
            applySpeedLimit(adding: count)
        }
        guard rangeMode, segments[index].isDone else { return .keepReading }
        // The file's last range: the next read should be the end of the data; let the server confirm it.
        if let size = info?.size, segments[index].end >= size - 1, count == Int64(data.count) { return .keepReading }
        return .segmentDone
    }

    private func ftpEnded(_ worker: Worker, run: Int, index: Int, _ end: FTPEnd) {
        guard isCurrent(worker, run: run) else { return }
        worker.ftpTask = nil
        worker.ftpRun = 0
        switch end {
        case .bodyEnded:
            transferEnded(worker, segment: index)
        case .segmentDone:
            assignWork(worker)
        case .failed(let error):
            worker.ftp?.close()
            worker.ftp = nil
            let converted = FTPProber.engineError(error)
            // A wrong password or a missing file won't get better by retrying. With other connections working,
            // a refused login is most likely the server's per-user connection limit, which retry handles.
            if let ftpError = error as? FTPError, ftpError.isPermanent, workers.count <= 1 {
                return stop(with: .failure(converted), keepPartial: true)
            }
            retry(worker, error: converted)
        }
    }

    // MARK: - Errors and retries

    /// `refused`: the server answered 429 or 503, with `retryAfter` seconds to wait if it said so.
    private func retry(_ worker: Worker, error: Error, refused: Bool = false, retryAfter: Double? = nil) {
        guard !finished else { return }
        lastError = error
        worker.cancelWork(closeFTP: false)
        worker.failures += 1

        if refused {
            let now = Self.now
            let othersRun = workers.contains { $0 !== worker && $0.busy }
            // A connection that worked until now: too many requests, or a bad moment. Wait, keep the connection. Not
            // twice within 10 s while others run: then it is the connection count after all.
            let firstTime = now < quietUntil || refusedAt.map { now - $0 > 10 } ?? true
            if !othersRun || (worker.gotBytes && firstTime) {
                return waitForServer(worker, error: error, retryAfter: retryAfter)
            }
            if refusals > 0 { keepQuiet(retryAfter) }   // others wait already: don't send them right after this one
        } else if workers.count > 1, wasDropped(error) {
            // A good connection that broke off says nothing about the connection count: go on where it stopped. One
            // that hardly brought anything twice in a row, or nothing at all, may be one the server finds too many.
            let wentWell = worker.bytesSinceDrop >= options.minSegmentSize
            worker.bytesSinceDrop = 0
            worker.shortDrops = wentWell ? 0 : worker.shortDrops + (worker.gotBytes ? 1 : 2)
            if worker.shortDrops <= 1 { return sendAgain(worker, after: wentWell ? 0 : 0.5) }
        }

        if workers.count > 1 {
            // Other connections are still working, so this is most likely the server limiting how
            // many connections it accepts. Drop this one and stop growing past what works.
            ramp.serverPushedBack(now: Self.now, workers: workers.count, retryAfter: min(retryAfter ?? 0, RetryAfter.longest))
            level = min(level, ramp.maxLevel)
            retire(worker)
            return
        }
        if case HaulError.badStatus(let code) = error, options.refusedStatuses.contains(code), worker.failures >= 2 {
            return stop(with: .failure(error), keepPartial: true)
        }
        if worker.failures > options.maxRetries {
            return stop(with: .failure(error), keepPartial: true)
        }

        sendAgain(worker, after: Self.backoff(worker.failures))
    }

    private static func backoff(_ failures: Int) -> Double { min(30, 0.5 * pow(2, Double(max(0, failures - 1)))) }

    /// The connection broke, rather than the server answering with an error.
    private func wasDropped(_ error: Error) -> Bool {
        switch error {
        case HaulError.network, HaulError.prematureEnd: return true
        default: return false
        }
    }

    /// Nothing is asked from the server until the time it named (else a growing backoff) is over.
    private func waitForServer(_ worker: Worker, error: Error, retryAfter: Double?) {
        keepQuiet(retryAfter)
        if refusals > options.maxRetries { return stop(with: .failure(error), keepPartial: true) }
        if scout === worker { scout = nil }
        worker.waiting = true
    }

    private func keepQuiet(_ retryAfter: Double?) {
        let now = Self.now
        if now >= quietUntil {
            // Requests refused together count once.
            if refusals == 0 { refusedAt = now }
            refusals += 1
        }
        let wait = retryAfter.map { min($0, RetryAfter.longest) } ?? 0
        quietUntil = max(quietUntil, now + (wait > 0 ? wait : Self.backoff(refusals)))
        queue.asyncAfter(deadline: .now() + (quietUntil - now) + 0.01) { [weak self] in self?.sendWaiting() }
    }

    private func sendWaiting() {
        for worker in workers where worker.waiting && !finished { resend(worker) }
    }

    /// Repeats the worker's request from where its range stands.
    private func resend(_ worker: Worker) {
        worker.waiting = false
        guard let index = worker.segmentIndex else { return }
        if !rangeMode {
            // No range support: the only way to retry is from the beginning.
            segments[index].received = 0
            ftruncate(fd, 0)
        }
        if segments[index].isDone { assignWork(worker) } else { startRequest(worker, segment: index) }
    }

    private func sendAgain(_ worker: Worker, after delay: Double) {
        let index = worker.segmentIndex
        queue.asyncAfter(deadline: .now() + delay) { [weak self, weak worker] in
            guard let self, let worker, !self.finished, self.workers.contains(where: { $0 === worker }),
                  !worker.busy, worker.segmentIndex == index else { return }
            self.resend(worker)
        }
    }

    // MARK: - Adaptive connections

    private func setLevel(_ target: Int) {
        level = max(1, min(target, ramp.maxLevel))
        growWorkers()
        if waitingForGate, options.adaptive {
            // The per-server cap allows fewer; measure what we actually have.
            level = max(1, workers.count)
        }
        while workers.count > level, let newest = workers.last { retire(newest) }
        // Measure the new level once its connections get going (see ConnectionRamp).
        ramp.levelSet(now: Self.now, level: level)
    }

    /// Opens connections until there are `level` of them, as far as the per-server cap allows.
    private func growWorkers() {
        waitingForGate = false
        while workers.count < level, !finished {
            guard let worker = addWorker(force: workers.isEmpty) else {
                waitingForGate = true
                break
            }
            assignWork(worker)
            if worker.segmentIndex == nil {
                // Nothing left worth splitting; no point opening more connections.
                retire(worker)
                break
            }
        }
    }

    /// A new connection, or nil when the per-server cap is reached. `force` = take a slot even
    /// over the cap (every download keeps at least one connection).
    private func addWorker(force: Bool) -> Worker? {
        if let gate = options.connectionGate, !gate.acquire(host: url.host, force: force) { return nil }
        let worker = Worker(id: nextWorkerID)
        nextWorkerID += 1
        if !isFTP { worker.session = makeSession() }
        worker.holdsGateSlot = options.connectionGate != nil
        workers.append(worker)
        return worker
    }

    private func releaseGateSlot(_ worker: Worker) {
        guard worker.holdsGateSlot else { return }
        worker.holdsGateSlot = false
        options.connectionGate?.release(host: url.host)
    }

    private func retire(_ worker: Worker) {
        worker.cancelWork(closeFTP: true)
        worker.segmentIndex = nil
        worker.session?.invalidateAndCancel()
        releaseGateSlot(worker)
        workers.removeAll { $0 === worker }
        if scout === worker {
            scout = nil
            sendWaiting()
        }
        if workers.isEmpty, !finished, !segments.allSatisfy(\.isDone) {
            // Always keep at least one connection going.
            let fresh = addWorker(force: true)!
            fresh.failures = worker.failures
            queue.asyncAfter(deadline: .now() + Self.backoff(worker.failures)) { [weak self] in
                guard let self, !self.finished, !fresh.busy else { return }
                self.assignWork(fresh)
            }
            return
        }
        for idle in workers where !idle.busy && idle.segmentIndex == nil { assignWork(idle) }
    }

    /// Doubles the connection count while that helps (decisions in `ConnectionRamp`).
    private func evaluateLevel() {
        guard options.adaptive, rangeMode, !throttled else { return }
        if refusals > 0 { return ramp.limitedBySpeedLimit() }   // waiting for the server
        if let target = ramp.evaluate(now: Self.now, received: receivedBytes,
                                      allFlowing: workers.allSatisfy(\.gotBytes)) {
            setLevel(target)
        }
    }

    // MARK: - Writing

    private func write(_ data: Data, count: Int, at offset: Int64) throws {
        var written = 0
        for region in data.regions {
            guard written < count else { break }
            let length = min(region.count, count - written)
            try region.withUnsafeBytes { raw in
                var done = 0
                while done < length {
                    let result = pwrite(fd, raw.baseAddress! + done, length - done, offset + Int64(written + done))
                    if result < 0 {
                        if errno == EINTR { continue }
                        throw HaulError.io(String(cString: strerror(errno)))
                    }
                    done += result
                }
            }
            written += length
        }
    }

    // MARK: - Speed limit

    private func applySpeedLimit(adding count: Int64) {
        guard !limiters.isEmpty else { return }
        // Every limiter must count the bytes, so no short-circuiting here.
        var wait: TimeInterval = 0
        for limiter in limiters { wait = max(wait, limiter.consume(count)) }
        guard wait > 0 else { return }
        ramp.limitedBySpeedLimit()
        guard !throttled else { return }
        throttled = true
        workers.forEach { $0.task?.suspend() }
        queue.asyncAfter(deadline: .now() + wait) { [weak self] in
            guard let self, !self.finished else { return }
            self.throttled = false
            self.workers.forEach { $0.task?.resume() }
        }
    }

    // MARK: - Progress, state, completion

    private var receivedBytes: Int64 { segments.reduce(0) { $0 + $1.received } }

    private func startTimer() {
        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + 0.25, repeating: 0.25)
        timer.setEventHandler { [weak self] in
            guard let self, !self.finished else { return }
            self.ticks += 1
            self.sampleSpeed()
            self.emitProgress()
            self.evaluateLevel()
            if self.ticks % 4 == 0 {
                self.saveState()
                // Fixed connection count: pick up server slots other downloads have freed.
                if self.waitingForGate, !self.options.adaptive { self.growWorkers() }
            }
        }
        timer.resume()
        self.timer = timer
    }

    private func sampleSpeed() {
        let now = DispatchTime.now()
        let dt = Double(now.uptimeNanoseconds - lastSampleTime.uptimeNanoseconds) / 1e9
        guard dt > 0 else { return }
        let bytes = receivedBytes
        let instant = Double(bytes - lastSampleBytes) / dt
        smoothedSpeed = smoothedSpeed == 0 ? instant : 0.3 * instant + 0.7 * smoothedSpeed
        lastSampleBytes = bytes
        lastSampleTime = now
    }

    private func emitProgress() {
        let owned = Set(workers.compactMap { $0.busy ? $0.segmentIndex : nil })
        let snapshot = DownloadProgress(
            received: receivedBytes,
            total: info?.size,
            bytesPerSecond: smoothedSpeed,
            activeConnections: workers.filter(\.busy).count,
            segments: segments.enumerated().map { index, s in
                SegmentSnapshot(start: s.start, end: s.end, received: s.received, active: owned.contains(index))
            }
        )
        onProgress?(snapshot)
    }

    private func loadState(matching info: RemoteInfo) -> [Segment]? {
        guard FileManager.default.fileExists(atPath: partURL.path),
              let data = try? Data(contentsOf: stateURL),
              let state = try? JSONDecoder().decode(PersistedState.self, from: data),
              state.size == info.size else { return nil }
        if let key = options.resumeKey { return state.key == key ? state.segments : nil }
        guard state.url == info.originalURL else { return nil }
        if let old = state.etag, let new = info.etag, old != new { return nil }
        if state.etag == nil, !options.network.ignoreModifiedTimeOnResume, let old = state.lastModified, let new = info.lastModified, old != new { return nil }
        return state.segments
    }

    private func saveState() {
        guard rangeMode, let info, !segments.isEmpty else { return }
        // With a key the link isn't needed to resume, and it can be signed: only its server is noted.
        var link = info.originalURL
        if options.resumeKey != nil, var parts = URLComponents(url: link, resolvingAgainstBaseURL: false) {
            (parts.user, parts.password, parts.path, parts.query, parts.fragment) = (nil, nil, "/", nil, nil)
            link = parts.url ?? URL(fileURLWithPath: "/")
        }
        let state = PersistedState(url: link, key: options.resumeKey, size: info.size, etag: info.etag,
                                   lastModified: info.lastModified, segments: segments)
        if let data = try? JSONEncoder().encode(state) {
            try? data.write(to: stateURL, options: .atomic)
        }
    }

    private func checkCompletion() {
        guard rangeMode, !finished, segments.allSatisfy(\.isDone) else { return }
        complete()
    }

    private func complete() {
        guard !finished else { return }
        sampleSpeed()
        emitProgress()
        teardown()

        let fm = FileManager.default
        var target = destination
        var n = 1
        while fm.fileExists(atPath: target.path) {
            let base = destination.deletingPathExtension().lastPathComponent
            let ext = destination.pathExtension
            target = destination.deletingLastPathComponent()
                .appendingPathComponent(ext.isEmpty ? "\(base) (\(n))" : "\(base) (\(n)).\(ext)")
            n += 1
        }
        do {
            if !fm.fileExists(atPath: partURL.path) { fm.createFile(atPath: partURL.path, contents: nil) }
            try fm.moveItem(at: partURL, to: target)
            try? fm.removeItem(at: stateURL)
            finish(.success(target))
        } catch {
            finish(.failure(HaulError.io(error.localizedDescription)))
        }
    }

    private func stop(with result: Result<URL, Error>, keepPartial: Bool) {
        guard !finished else { return }
        if case .failure(let error) = result { lastError = error }
        if keepPartial { saveState() }
        emitProgress()
        teardown()
        if !keepPartial {
            try? FileManager.default.removeItem(at: partURL)
            try? FileManager.default.removeItem(at: stateURL)
        }
        finish(result)
    }

    private func teardown() {
        finished = true
        timer?.cancel()
        timer = nil
        for worker in workers {
            worker.cancelWork(closeFTP: true)
            worker.session?.invalidateAndCancel()
            releaseGateSlot(worker)
        }
        workers.removeAll()
        if fd >= 0 { close(fd); fd = -1 }
    }

    private func finish(_ result: Result<URL, Error>) {
        finished = true
        let cont = continuation
        continuation = nil
        cont?.resume(with: result)
    }
}
