import Foundation

/// A file the grabber found.
public struct GrabbedFile: Equatable, Sendable {
    public var url: URL
    /// Name to save as (from the server when sizes were checked, else from the address).
    public var fileName: String
    /// The page it was found on (send it as the referrer when it is downloaded).
    public var foundOn: URL
    public var source: LinkSource
    /// The link's text or the image's alt text, if any.
    public var linkText: String?
    /// Bytes, when the server said.
    public var size: Int64?
    public var mimeType: String?
    public var fileExtension: String { FileTypes.extensionOf(fileName) }

    /// As an entry for `LinkEntry` based adding (the page goes as referrer).
    public var linkEntry: LinkEntry {
        LinkEntry(url: url.absoluteString, fileName: fileName, referrer: foundOn.absoluteString, size: size)
    }
}

public enum GrabberPhase: Sendable { case readingPages, checkingSizes, done }

/// Progress for the window: how far the grab is.
public struct GrabberProgress: Sendable {
    public var phase: GrabberPhase
    public var pagesRead: Int
    public var pagesWaiting: Int
    public var filesFound: Int
    /// The address being read, if any.
    public var current: String?
}

/// What a grab found.
public struct GrabberResult: Sendable {
    public var files: [GrabbedFile] = []
    public var pagesRead = 0
    /// Pages not read because the site's robots.txt asks crawlers not to.
    public var blockedByRobots = 0
    /// Files left out by the size filter.
    public var filteredBySize = 0
    /// Plain-language notes: pages that failed, limits reached.
    public var notes: [String] = []
    /// The task was cancelled; `files` holds what was found so far.
    public var cancelled = false
}

public enum GrabberError: Error, LocalizedError, Equatable {
    case notWebStartPage
    case timedOut

    public var errorDescription: String? {
        switch self {
        case .notWebStartPage: return "The start page must be an http:// or https:// address."
        case .timedOut: return "The server didn't answer in time."
        }
    }
}

/// IDM's Grabber (port of the Windows `SiteGrabber`): reads a site's pages from a start page (to a chosen depth) and
/// lists the files they link to or show, filtered by type, address pattern and size. Polite: a few pages at a time,
/// a pause between requests to one server, robots.txt respected (optional), limits on pages and files.
/// Cancel the calling Task to stop: `run` then returns what was found so far (`cancelled` = true).
/// Nothing is downloaded here; the caller adds the chosen files (e.g. `GrabbedFile.linkEntry`) to a queue.
public final class SiteGrabber: @unchecked Sendable {
    private let o: GrabberOptions
    private let fetcher: PageFetcher
    private let startURL: URL
    private let startSite: String
    private let startOrigin: String
    private let startFolder: String
    private let lock = NSLock()
    private var robots: [String: Task<Robots, Never>] = [:]
    private var robotsDone: [String: Robots] = [:]
    private var nextRequest: [String: Date] = [:]
    private var notes: [String] = []
    private var pagesRead = 0, pagesWaiting = 0, filesFound = 0, blocked = 0

    /// User-Agent sent when the options give none (robots.txt groups for "Haul" apply).
    public static let defaultUserAgent = NetworkConfig.defaultUserAgent

    /// Throws `GrabberError.notWebStartPage` unless the start page is http(s). `fetcher`: default URLSession.
    public init(options: GrabberOptions, fetcher: PageFetcher? = nil) throws {
        guard LinkDetection.isHTTP(options.startURL) else { throw GrabberError.notWebStartPage }
        var opts = options
        opts.parallel = min(max(options.parallel, 1), 8)
        opts.depth = min(max(options.depth, 0), 50)
        opts.maxPages = max(1, options.maxPages)
        opts.maxFiles = max(1, options.maxFiles)
        opts.extensions = Set(options.extensions.map { $0.lowercased() })
        o = opts
        self.fetcher = fetcher ?? URLSessionPageFetcher(timeout: options.requestTimeout)
        startURL = WebLink.parse(options.startURL.absoluteString) ?? options.startURL
        startSite = Self.site(startURL)
        startOrigin = Self.origin(startURL)
        let path = WebLink.path(startURL)
        startFolder = String(path[...(path.lastIndex(of: "/") ?? path.startIndex)])
    }

    private struct PageTask {
        var url: URL
        var referrer: URL?
        var depth: Int
        var external: Bool
    }

    /// What one page gave: more pages and files, in the order they appear.
    private final class PageOutcome {
        var pages: [(url: URL, external: Bool)] = []
        var files: [GrabbedFile] = []
    }

    private final class Slots<T>: @unchecked Sendable {
        private let lock = NSLock()
        private var items: [T?]
        init(_ count: Int) { items = Array(repeating: nil, count: count) }
        subscript(i: Int) -> T? {
            get { lock.lock(); defer { lock.unlock() }; return items[i] }
            set { lock.lock(); items[i] = newValue; lock.unlock() }
        }
        var all: [T?] { lock.lock(); defer { lock.unlock() }; return items }
    }

    private func locked<R>(_ body: () -> R) -> R {
        lock.lock()
        defer { lock.unlock() }
        return body()
    }

    /// Runs the grab. `progress` is called from background tasks.
    public func run(progress: (@Sendable (GrabberProgress) -> Void)? = nil) async -> GrabberResult {
        var files: [GrabbedFile] = []
        var fileSeen = Set<String>()
        let start = WebLink.withoutFragment(startURL)
        var pageSeen: Set<String> = [start.absoluteString]
        let referrer = o.referrer.flatMap { WebLink.parse($0) }
        var frontier = [PageTask(url: start, referrer: referrer, depth: 0, external: false)]
        var cancelled = false
        var sizeFiltered = 0
        var pagesSkipped = 0

        func merge(_ level: [PageTask], _ results: [PageOutcome?], _ next: inout [PageTask], follow: Bool) -> Bool {
            for (i, result) in results.enumerated() {
                guard let outcome = result else { continue }
                for f in outcome.files {
                    guard fileSeen.insert(f.url.absoluteString).inserted else { continue }
                    files.append(f)
                    locked { filesFound = files.count }
                    // Without a size filter every file counts, so the file limit can stop the grab right here.
                    if !o.needsSizes && files.count >= o.maxFiles { return true }
                }
                guard follow else { continue }
                for (url, external) in outcome.pages where pageSeen.insert(url.absoluteString).inserted {
                    next.append(PageTask(url: url, referrer: level[i].url, depth: level[i].depth + 1, external: external))
                }
            }
            return false
        }

        while !frontier.isEmpty {
            let budget = o.maxPages - locked { pagesRead }
            if budget <= 0 { pagesSkipped += frontier.count; break }
            let level = Array(frontier.prefix(budget))
            pagesSkipped += frontier.count - level.count
            frontier = []
            locked { pagesWaiting = level.count }
            let outcomes = Slots<PageOutcome>(level.count)
            await forEachParallel(level.count, max: o.parallel) { index in
                let task = level[index]
                progress?(self.snapshot(.readingPages, current: task.url.absoluteString))
                outcomes[index] = await self.readPage(task, isStart: task.depth == 0 && !task.external)
                self.locked { self.pagesWaiting -= 1 }
                progress?(self.snapshot(.readingPages, current: nil))
            }
            if Task.isCancelled {
                // Keep what the finished pages of this level found.
                var none: [PageTask] = []
                _ = merge(level, outcomes.all, &none, follow: false)
                cancelled = true
                break
            }
            let full = merge(level, outcomes.all, &frontier, follow: true)
            if full {
                note("Stopped at \(o.maxFiles) files (the file limit).")
                frontier.removeAll()
            }
            // A size filter can drop files later; still don't let the list grow without end.
            if o.needsSizes && files.count >= max(o.maxFiles * 4, 2000) {
                note("Stopped reading pages after finding \(files.count) files.")
                frontier.removeAll()
            }
        }

        if !cancelled && o.needsSizes && !files.isEmpty {
            let checked = await checkSizes(files, progress: progress)
            if Task.isCancelled {
                cancelled = true
            } else {
                var kept: [GrabbedFile] = []
                for case let f? in checked {
                    if let size = f.size, size < (o.minSize ?? .min) || size > (o.maxSize ?? .max) { sizeFiltered += 1; continue }
                    if kept.count >= o.maxFiles { note("Kept the first \(o.maxFiles) files (the file limit)."); break }
                    kept.append(f)
                }
                files = kept
            }
        }
        if files.count > o.maxFiles { files = Array(files.prefix(o.maxFiles)) }

        let (read, blockedCount) = locked { (pagesRead, blocked) }
        if pagesSkipped > 0 { note("Stopped after \(o.maxPages) pages (the page limit); \(pagesSkipped) more page(s) were not read.") }
        if blockedCount > 0 { note("\(blockedCount) page(s) were skipped because the site's robots.txt asks programs not to read them.") }
        progress?(GrabberProgress(phase: .done, pagesRead: read, pagesWaiting: 0, filesFound: files.count, current: nil))
        var seenNotes = Set<String>()
        let distinctNotes = locked { notes }.filter { seenNotes.insert($0).inserted }
        return GrabberResult(files: files, pagesRead: read, blockedByRobots: blockedCount, filteredBySize: sizeFiltered,
                             notes: distinctNotes, cancelled: cancelled)
    }

    private func snapshot(_ phase: GrabberPhase, current: String?) -> GrabberProgress {
        locked { GrabberProgress(phase: phase, pagesRead: pagesRead, pagesWaiting: pagesWaiting, filesFound: filesFound, current: current) }
    }

    private func note(_ text: String) { locked { notes.append(text) } }

    /// Runs `body` for 0..<count with at most `max` at a time; stops starting new ones when cancelled.
    private func forEachParallel(_ count: Int, max: Int, _ body: @escaping @Sendable (Int) async -> Void) async {
        await withTaskGroup(of: Void.self) { group in
            var next = 0
            while next < Swift.min(max, count) {
                let i = next
                group.addTask { await body(i) }
                next += 1
            }
            while await group.next() != nil {
                if next < count && !Task.isCancelled {
                    let i = next
                    group.addTask { await body(i) }
                    next += 1
                }
            }
        }
    }

    // MARK: Reading a page

    private func readPage(_ task: PageTask, isStart: Bool) async -> PageOutcome? {
        let url = task.url
        // The start page is the user's own request (like opening it in a browser); robots.txt governs the rest.
        if !isStart && o.respectRobots, !(await robotsFor(url)).isAllowed(url) {
            locked { blocked += 1 }
            return nil
        }
        locked { pagesRead += 1 }
        do {
            try await waitTurn(url)
            var headers = self.headers(url, referrer: task.referrer)
            headers["Accept"] = "text/html,application/xhtml+xml;q=0.9,*/*;q=0.5"
            let response = try await fetch(GrabberRequest(url: url, method: .get, headers: headers, maxBytes: o.maxPageBytes))
            guard (200..<300).contains(response.status) else {
                note("\(Self.short(url)): the server answered \(response.status) \(response.reason).")
                return nil
            }
            let final = WebLink.parse(response.finalURL.absoluteString).map(WebLink.withoutFragment) ?? url
            let mime = response.mimeType
            let outcome = PageOutcome()
            if let mime, !Self.isHTML(mime) {
                // A "page" address that turned out to be a file (e.g. download.php?id=3).
                var name = response.dispositionFilename ?? ""
                if name.isEmpty { name = Self.lastPathComponent(final) }
                addFileIfWanted(outcome, final, FileNames.sanitize(name.isEmpty ? WebLink.host(final) : name), foundOn: task.referrer ?? final,
                                .anchor, text: nil, size: response.contentLength, mime: mime)
                return outcome
            }
            if mime == nil && !Self.looksLikeHTML(response.body) { return outcome }
            let page = HtmlLinks.parse(Self.decode(response.body, charset: response.charset))
            collectLinks(outcome, page: final, links: page, task: task)
            return outcome
        } catch {
            if Task.isCancelled { return nil }
            note("\(Self.short(url)): \(error.localizedDescription)")
            return nil
        }
    }

    private func collectLinks(_ outcome: PageOutcome, page: URL, links: HtmlPageLinks, task: PageTask) {
        for link in links.links {
            guard let url = HtmlLinks.resolve(page: page, baseHref: links.baseHref, link.url) else { continue }
            if UrlPatterns.any(o.exclude, url.absoluteString) { continue }
            let ext = FileTypes.fileExtension(url)
            let pageLike = (link.source == .anchor || link.source == .frame) && !LinkDetection.isFTP(url) && FileTypes.pageExtensions.contains(ext)
            if !pageLike {
                if link.source == .stylesheet && !o.extensions.contains("css") { continue }
                let name = Self.lastPathComponent(url)
                addFileIfWanted(outcome, url, FileNames.sanitize(name.isEmpty ? WebLink.host(url) : name), foundOn: page,
                                link.source, text: link.text, size: nil, mime: nil)
                continue
            }
            // A page. Pages on an external page are not followed ("one level").
            if task.external { continue }
            if inScope(url) {
                if task.depth + 1 <= o.depth { outcome.pages.append((url, false)) }
            } else if o.externalPagesOneLevel && Self.site(url) != startSite {
                outcome.pages.append((url, true))
            }
        }
    }

    private func addFileIfWanted(_ outcome: PageOutcome, _ url: URL, _ name: String, foundOn: URL, _ source: LinkSource,
                                 text: String?, size: Int64?, mime: String?) {
        if !o.filesFromOtherSites && Self.site(url) != startSite { return }
        var ext = FileTypes.extensionOf(name)
        if ext.isEmpty { ext = FileTypes.fileExtension(url) }
        if !o.extensions.isEmpty && !o.extensions.contains(ext) { return }
        if !o.include.isEmpty && !UrlPatterns.any(o.include, url.absoluteString) { return }
        if UrlPatterns.any(o.exclude, url.absoluteString) { return }
        outcome.files.append(GrabbedFile(url: url, fileName: name, foundOn: foundOn, source: source, linkText: text, size: size, mimeType: mime))
    }

    private func inScope(_ url: URL) -> Bool {
        if Self.site(url) != startSite { return false }
        return o.scope != .sameFolder || WebLink.path(url).hasPrefix(startFolder)
    }

    /// "https://example.com:8443": scheme, host and port (the default port left out), as browsers scope cookies by.
    public static func origin(_ url: URL) -> String {
        let scheme = url.scheme?.lowercased() ?? ""
        var s = scheme + "://" + (URLComponents(url: url, resolvingAgainstBaseURL: true)?.percentEncodedHost ?? "").lowercased()
        if let port = url.port, WebLink.defaultPorts[scheme] != port { s += ":\(port)" }
        return s
    }

    /// "www.example.com" and "example.com" are one site (for which pages to visit; not for cookies).
    static func site(_ url: URL) -> String {
        let host = WebLink.host(url)
        return host.hasPrefix("www.") ? String(host.dropFirst(4)) : host
    }

    /// The last path part, unescaped ("dir" for ".../dir/", "" for "/").
    static func lastPathComponent(_ url: URL) -> String {
        var path = Substring(WebLink.path(url))
        while path.hasSuffix("/") { path = path.dropLast() }
        let last = path.lastIndex(of: "/").map { path[path.index(after: $0)...] } ?? path
        return WebLink.unescape(String(last))
    }

    private static func isHTML(_ mime: String) -> Bool { mime == "text/html" || mime == "application/xhtml+xml" }

    private static func ascii(_ data: Data, _ limit: Int) -> String {
        String(decoding: data.prefix(limit).map { $0 < 128 ? $0 : 63 }, as: UTF8.self)
    }

    private static func looksLikeHTML(_ body: Data) -> Bool {
        let head = ascii(body, 512).trimmingCharacters(in: CharacterSet(charactersIn: " \r\n\t\u{FEFF}")).lowercased()
        return head.hasPrefix("<!doctype html") || head.hasPrefix("<html") || head.contains("<a ") || head.contains("<body")
    }

    /// Text from the header's charset, else a <meta charset> near the top, else UTF-8.
    static func decode(_ body: Data, charset: String?) -> String {
        guard let raw = charset ?? metaCharset(body) else { return String(decoding: body, as: UTF8.self) }
        let name = raw.trimmingCharacters(in: .whitespacesAndNewlines).trimmingCharacters(in: CharacterSet(charactersIn: "\"'"))
        var encoding: String.Encoding?
        let cf = CFStringConvertIANACharSetNameToEncoding(name as CFString)
        if cf != kCFStringEncodingInvalidId { encoding = String.Encoding(rawValue: CFStringConvertEncodingToNSStringEncoding(cf)) }
        let lower = name.lowercased()
        if encoding == nil, lower.hasPrefix("windows-125") || lower.hasPrefix("iso-8859") || lower == "latin1" || lower == "cp1252" {
            encoding = .isoLatin1
        }
        guard let encoding, encoding != .utf8 else { return String(decoding: body, as: UTF8.self) }
        return String(data: body, encoding: encoding) ?? String(decoding: body, as: UTF8.self)
    }

    private static func metaCharset(_ body: Data) -> String? {
        let head = ascii(body, 2048)
        guard let re = try? NSRegularExpression(pattern: #"<meta[^>]+charset\s*=\s*["']?([A-Za-z0-9_\-]+)"#, options: .caseInsensitive),
              let m = re.firstMatch(in: head, range: NSRange(head.startIndex..., in: head)),
              let r = Range(m.range(at: 1), in: head) else { return nil }
        return String(head[r])
    }

    // MARK: Sizes

    private func checkSizes(_ files: [GrabbedFile], progress: (@Sendable (GrabberProgress) -> Void)?) async -> [GrabbedFile?] {
        let result = Slots<GrabbedFile>(files.count)
        let done = Slots<Int>(1)
        done[0] = 0
        await forEachParallel(files.count, max: o.parallel) { i in
            let f = files[i]
            if f.size != nil && !self.o.lookUpSizes { result[i] = f } else { result[i] = await self.checkSize(f) }
            let n = self.locked { () -> Int in
                let v = (done[0] ?? 0) + 1
                done[0] = v
                return v
            }
            progress?(GrabberProgress(phase: .checkingSizes, pagesRead: self.locked { self.pagesRead }, pagesWaiting: files.count - n,
                                      filesFound: files.count, current: f.url.absoluteString))
        }
        let all = result.all
        let missing = all.filter { $0 == nil }.count
        if missing > 0 && !Task.isCancelled { note("\(missing) file(s) were left out because the server says they don't exist.") }
        return all
    }

    /// HEAD, then a 1-byte ranged GET if HEAD doesn't tell. Nil when the file is gone (404/410).
    private func checkSize(_ file: GrabbedFile) async -> GrabbedFile? {
        if LinkDetection.isFTP(file.url) { return file }   // the grabber only speaks HTTP; the size shows once it downloads
        if o.respectRobots, !(await robotsFor(file.url)).isAllowed(file.url) { return file }
        do {
            for head in [true, false] {
                try await waitTurn(file.url)
                var headers = self.headers(file.url, referrer: file.foundOn)
                if !head { headers["Range"] = "bytes=0-0" }
                let response = try await fetch(GrabberRequest(url: file.url, method: head ? .head : .get, headers: headers, maxBytes: 0))
                let status = response.status
                if !head && (status == 404 || status == 410) { return nil }
                let size: Int64?
                switch status {
                case 206: size = response.contentRangeTotal
                case 200..<300: size = response.contentLength
                default: size = nil
                }
                guard (200..<300).contains(status), let size else {
                    if head { continue }
                    return file
                }
                var copy = file
                if let dn = response.dispositionFilename, !dn.isEmpty { copy.fileName = FileNames.sanitize(dn) }
                copy.size = size
                copy.mimeType = response.mimeType ?? file.mimeType
                return copy
            }
            return file
        } catch {
            return file   // size unknown (or cancelled): keep it, the user decides
        }
    }

    // MARK: Politeness

    private func robotsFor(_ url: URL) async -> Robots {
        let key = Self.origin(url)
        let task: Task<Robots, Never> = locked {
            if let t = robots[key] { return t }
            let t = Task { await self.loadRobots(key) }
            robots[key] = t
            return t
        }
        return await task.value
    }

    private func loadRobots(_ origin: String) async -> Robots {
        var result = Robots.allowAll
        if let url = URL(string: origin + "/robots.txt") {
            do {
                try await waitTurn(url)
                let response = try await fetch(GrabberRequest(url: url, method: .get, headers: headers(url, referrer: nil), maxBytes: 512 * 1024))
                if (200..<300).contains(response.status) {
                    result = Robots.parse(String(decoding: response.body, as: UTF8.self), userAgent: o.userAgent ?? Self.defaultUserAgent)
                }
            } catch {
                result = .allowAll   // no robots.txt: everything is allowed
            }
        }
        locked { robotsDone[origin] = result }
        return result
    }

    /// Spaces the starts of requests to one server by the per-host delay (or the site's Crawl-delay, up to 10 s).
    private func waitTurn(_ url: URL) async throws {
        let host = WebLink.host(url)
        let wait: TimeInterval = locked {
            var delay = o.perHostDelay
            if o.respectRobots && WebLink.path(url) != "/robots.txt", let crawl = robotsDone[Self.origin(url)]?.crawlDelay {
                delay = min(10, max(delay, crawl))
            }
            let now = Date()
            let start = nextRequest[host].map { $0 > now ? $0 : now } ?? now
            nextRequest[host] = start.addingTimeInterval(delay)
            return start.timeIntervalSince(now)
        }
        if wait > 0 { try await Task.sleep(nanoseconds: UInt64(wait * 1_000_000_000)) }
        try Task.checkCancellation()
    }

    /// The request with the per-request timeout.
    private func fetch(_ request: GrabberRequest) async throws -> GrabberResponse {
        let fetcher = self.fetcher
        let timeout = o.requestTimeout
        return try await withThrowingTaskGroup(of: GrabberResponse?.self) { group in
            group.addTask { try await fetcher.fetch(request) }
            group.addTask {
                try await Task.sleep(nanoseconds: UInt64(max(0, timeout) * 1_000_000_000))
                return nil
            }
            defer { group.cancelAll() }
            guard let first = try await group.next(), let response = first else { throw GrabberError.timedOut }
            return response
        }
    }

    private func headers(_ url: URL, referrer: URL?) -> [String: String] {
        var h: [String: String] = [:]
        h["User-Agent"] = (o.userAgent?.isEmpty == false ? o.userAgent : nil) ?? Self.defaultUserAgent
        if let referrer { h["Referer"] = referrer.absoluteString }
        // Cookies belong to the start page's origin only (same scheme, host and port): never to other servers,
        // and never from an https page to plain http on the same host.
        if let cookies = o.cookies, !cookies.isEmpty, Self.origin(url) == startOrigin { h["Cookie"] = cookies }
        return h
    }

    private static func short(_ url: URL) -> String {
        let s = url.absoluteString
        return s.count <= 90 ? s : String(s.prefix(87)) + "…"
    }
}
