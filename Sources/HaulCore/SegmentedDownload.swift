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
        /// With `adaptive`, the connection count to start at (for example what worked last time
        /// on this site). The engine still backs off if the server objects.
        public var startConnections: Int?
        public init() {}
    }

    public let url: URL
    public let destination: URL
    public let options: Options
    /// Called on an internal queue about four times a second, and once more at the end.
    public var onProgress: (@Sendable (DownloadProgress) -> Void)?
    public private(set) var info: RemoteInfo?
    /// The connection count that worked best, for remembering per site. Read after `run()`.
    public var bestConnections: Int { queue.sync { learnedLevel } }
    private var learnedLevel = 1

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
    private var maxLevel = 1              // ceiling, lowered when the server pushes back
    private var nextWorkerID = 0
    private var probeStart: (time: DispatchTime, bytes: Int64)?
    private var probeReadyAt = DispatchTime.now()
    private var baseline: (level: Int, speed: Double)?
    private var holdUntil: DispatchTime?
    private var holdSeconds: Double = 10

    // Speed limit (token buckets, see SpeedLimiter)
    private let limiters: [SpeedLimiter]
    private var throttled = false
    /// A limiter held the download back since the last adaptive measurement, so that measurement
    /// says nothing about whether more connections would help.
    private var limitedSinceProbe = false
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
            info = try await Prober.probe(url: url, headers: options.headers, timeout: options.timeout)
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
        maxLevel = rangeMode ? max(1, options.connections) : 1
        setLevel(options.adaptive ? (options.startConnections ?? 1) : maxLevel)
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
        return URLSession(configuration: config, delegate: self, delegateQueue: delegateQueue)
    }

    // MARK: - Scheduling

    private func assignWork(_ worker: Worker) {
        guard !finished else { return }
        if let index = nextSegment() {
            startRequest(worker, segment: index)
        } else {
            worker.segmentIndex = nil
            worker.task = nil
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
        worker.segmentIndex = index
        var request = URLRequest(url: info.finalURL)
        for (key, value) in options.headers { request.setValue(value, forHTTPHeaderField: key) }
        request.setValue("identity", forHTTPHeaderField: "Accept-Encoding")
        if rangeMode {
            let segment = segments[index]
            var end = segment.end
            var cap = options.maxRequestSize.flatMap { $0 > 0 ? $0 : nil }
            if let paced = pacedRequestSize { cap = min(cap ?? .max, paced) }
            if let cap { end = min(end, segment.position + cap - 1) }
            worker.requestEnd = end
            request.setValue("bytes=\(segment.position)-\(end)", forHTTPHeaderField: "Range")
            if let validator = info.ifRangeValidator {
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

    public func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse,
                           completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        guard !finished, let worker = worker(for: dataTask), let index = worker.segmentIndex,
              let http = response as? HTTPURLResponse else {
            completionHandler(.cancel)
            return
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
            case 200:
                completionHandler(.cancel)
                // Either If-Range failed (file changed) or the server dropped range support.
                return stop(with: .failure(HaulError.serverIgnoredRange), keepPartial: false)
            default:
                completionHandler(.cancel)
                return retry(worker, error: HaulError.badStatus(http.statusCode))
            }
        } else if !(200..<300).contains(http.statusCode) {
            completionHandler(.cancel)
            return retry(worker, error: HaulError.badStatus(http.statusCode))
        }
        completionHandler(.allow)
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
        applySpeedLimit(adding: count)

        if rangeMode && segments[index].isDone {
            // This range is finished (possibly early, because another connection took its tail).
            worker.task = nil
            dataTask.cancel()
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

    // MARK: - Errors and retries

    private func retry(_ worker: Worker, error: Error) {
        guard !finished else { return }
        lastError = error
        worker.task?.cancel()
        worker.task = nil
        worker.failures += 1

        if workers.count > 1 {
            // Other connections are still working, so this is most likely the server limiting how
            // many connections it accepts. Drop this one and stop growing past what works.
            maxLevel = max(1, workers.count - 1)
            learnedLevel = min(learnedLevel, maxLevel)
            level = min(level, maxLevel)
            baseline = nil
            holdUntil = .now() + holdSeconds
            holdSeconds = min(120, holdSeconds * 2)
            probeStart = nil
            retire(worker)
            return
        }
        if worker.failures > options.maxRetries {
            return stop(with: .failure(error), keepPartial: true)
        }

        let delay = min(30, 0.5 * pow(2, Double(worker.failures - 1)))
        let index = worker.segmentIndex
        queue.asyncAfter(deadline: .now() + delay) { [weak self, weak worker] in
            guard let self, let worker, !self.finished, self.workers.contains(where: { $0 === worker }),
                  worker.task == nil, worker.segmentIndex == index, let index else { return }
            if !self.rangeMode {
                // No range support: the only way to retry is from the beginning.
                self.segments[index].received = 0
                ftruncate(self.fd, 0)
            }
            if self.segments[index].isDone { self.assignWork(worker) } else { self.startRequest(worker, segment: index) }
        }
    }

    // MARK: - Adaptive connections

    private func setLevel(_ target: Int) {
        level = max(1, min(target, maxLevel))
        growWorkers()
        if waitingForGate, options.adaptive {
            // The per-server cap allows fewer; measure what we actually have.
            level = max(1, workers.count)
        }
        while workers.count > level, let newest = workers.last { retire(newest) }
        // Measure the new level once its connections have had a moment to get going.
        probeReadyAt = .now() + 0.25
        probeStart = nil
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
        worker.session = makeSession()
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
        worker.task?.cancel()
        worker.task = nil
        worker.segmentIndex = nil
        worker.session?.invalidateAndCancel()
        releaseGateSlot(worker)
        workers.removeAll { $0 === worker }
        if workers.isEmpty, !finished, !segments.allSatisfy(\.isDone) {
            // Always keep at least one connection going.
            let fresh = addWorker(force: true)!
            fresh.failures = worker.failures
            let delay = min(30, 0.5 * pow(2, Double(max(0, worker.failures - 1))))
            queue.asyncAfter(deadline: .now() + delay) { [weak self] in
                guard let self, !self.finished, fresh.task == nil else { return }
                self.assignWork(fresh)
            }
            return
        }
        for idle in workers where idle.task == nil && idle.segmentIndex == nil { assignWork(idle) }
    }

    /// Doubles the connection count while each doubling makes the download meaningfully faster;
    /// goes back to the previous count when it does not, and tries again later.
    private func evaluateLevel() {
        guard options.adaptive, rangeMode, !throttled else { return }
        let now = DispatchTime.now()
        if limitedSinceProbe {
            // The speed limit, not the connection count, is what holds the download back:
            // more connections would not help, so don't add any.
            limitedSinceProbe = false
            probeStart = nil
            return
        }
        if let holdUntil, now < holdUntil { return }
        guard now >= probeReadyAt else { return }
        guard let start = probeStart else {
            probeStart = (now, receivedBytes)
            return
        }
        let seconds = Double(now.uptimeNanoseconds - start.time.uptimeNanoseconds) / 1e9
        guard seconds >= 0.7 else { return }
        let speed = Double(receivedBytes - start.bytes) / seconds
        probeStart = nil

        if let base = baseline, level > base.level, speed < base.speed * 1.15 {
            // More connections did not help (or made it worse): go back and wait before retrying.
            setLevel(base.level)
            learnedLevel = base.level
            holdUntil = now + holdSeconds
            holdSeconds = min(120, holdSeconds * 2)
            baseline = nil
            return
        }
        holdUntil = nil
        baseline = (level, speed)
        learnedLevel = level
        if level < maxLevel { setLevel(level * 2) }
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
        limitedSinceProbe = true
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
        let owned = Set(workers.compactMap { $0.task == nil ? nil : $0.segmentIndex })
        let snapshot = DownloadProgress(
            received: receivedBytes,
            total: info?.size,
            bytesPerSecond: smoothedSpeed,
            activeConnections: workers.filter { $0.task != nil }.count,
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
        if state.etag == nil, let old = state.lastModified, let new = info.lastModified, old != new { return nil }
        return state.segments
    }

    private func saveState() {
        guard rangeMode, let info, !segments.isEmpty else { return }
        let state = PersistedState(url: info.originalURL, key: options.resumeKey, size: info.size, etag: info.etag,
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
            worker.task?.cancel()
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
