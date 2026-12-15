import Foundation
@testable import HaulCore

/// In-memory version of windows/tests/grabber/siteserver.py (same site folder, same made-up files from sizes.txt,
/// same content types, Range support, /download.php, request log and concurrency count), served to the grabber as a
/// `PageFetcher` on "127.0.0.1:8000" and "localhost:8000" (two sites to the grabber). No sockets.
final class FakeSite: PageFetcher, @unchecked Sendable {
    static let port = 8000
    let root: URL
    let sizes: [String: Int]
    let noHead: Bool
    let delay: TimeInterval
    private let lock = NSLock()
    private var requests: [String] = []
    private var active = 0
    private var maxActive = 0

    /// windows/tests/grabber (found from this file, through the scratch package's symlinks).
    static var grabberFolder: URL {
        URL(fileURLWithPath: #filePath).resolvingSymlinksInPath()
            .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("windows/tests/grabber")
    }

    /// The test site (`root` nil), or another folder without made-up files.
    init(root: URL? = nil, noHead: Bool = false, delay: TimeInterval = 0) {
        self.root = root ?? Self.grabberFolder.appendingPathComponent("site")
        var sizes: [String: Int] = [:]
        if root == nil, let text = try? String(contentsOf: Self.grabberFolder.appendingPathComponent("sizes.txt"), encoding: .utf8) {
            for line in text.components(separatedBy: "\n") {
                let t = line.trimmingCharacters(in: .whitespacesAndNewlines)
                if t.isEmpty || t.hasPrefix("#") { continue }
                if let space = t.lastIndex(of: " "), let n = Int(t[t.index(after: space)...]) { sizes[String(t[..<space])] = n }
            }
        }
        self.sizes = sizes
        self.noHead = noHead
        self.delay = delay
    }

    func url(_ path: String = "") -> URL { URL(string: "http://127.0.0.1:\(Self.port)/\(path)")! }
    func otherSiteURL(_ path: String = "") -> URL { URL(string: "http://localhost:\(Self.port)/\(path)")! }

    var log: [String] { lock.lock(); defer { lock.unlock() }; return requests }
    var maxConcurrent: Int { lock.lock(); defer { lock.unlock() }; return maxActive }

    private func begin(_ line: String) {
        lock.lock()
        requests.append(line)
        active += 1
        maxActive = max(maxActive, active)
        lock.unlock()
    }

    private func end() { lock.lock(); active -= 1; lock.unlock() }

    func fetch(_ request: GrabberRequest) async throws -> GrabberResponse {
        let host = WebLink.host(request.url)
        guard ["127.0.0.1", "localhost"].contains(host), request.url.port == Self.port else {
            throw URLError(.cannotConnectToHost)
        }
        let rawPath = WebLink.path(request.url) + WebLink.query(request.url)
        let hasCookie = request.headers.keys.contains { $0.lowercased() == "cookie" }
        begin("\(request.method.rawValue) \(host):\(Self.port) \(rawPath)" + (hasCookie ? " [cookie]" : ""))
        defer { end() }
        if delay > 0 { try await Task.sleep(nanoseconds: UInt64(delay * 1_000_000_000)) }
        var r = serve(request)
        if request.method == .head { r.body = Data() } else if r.body.count > request.maxBytes { r.body = r.body.prefix(request.maxBytes) }
        return r
    }

    private func serve(_ request: GrabberRequest) -> GrabberResponse {
        let url = request.url
        if request.method == .head && noHead { return GrabberResponse(status: 405, headers: ["Allow": "GET", "Content-Length": "0"], finalURL: url) }
        let path = WebLink.unescape(WebLink.path(url))
        let query = WebLink.query(url).dropFirst()
        func q(_ key: String) -> String? {
            for part in query.split(separator: "&") where part.hasPrefix(key + "=") { return WebLink.unescape(String(part.dropFirst(key.count + 1))) }
            return nil
        }
        if path == "/download.php" {
            let name = (q("f") ?? "").split(separator: "/").last.map(String.init) ?? ""
            guard let data = content("files/" + name) else { return send(404, "text/plain", Data("not found".utf8), request) }
            return send(200, "application/octet-stream", data, request, extra: ["Content-Disposition": "attachment; filename=\"\(name)\""])
        }
        if path == "/redirect" {
            return GrabberResponse(status: 302, headers: ["Location": q("to") ?? "/"], finalURL: url)
        }
        var rel = (path as NSString).standardizingPath
        while rel.hasPrefix("/") { rel.removeFirst() }
        if rel.isEmpty || rel == "." { rel = "index.html" }
        if rel.hasPrefix("..") { return send(404, "text/plain", Data("not found".utf8), request) }
        var isDir: ObjCBool = false
        if FileManager.default.fileExists(atPath: root.appendingPathComponent(rel).path, isDirectory: &isDir), isDir.boolValue {
            rel += "/index.html"
        }
        guard var data = content(rel) else {
            return send(404, "text/html", Data("<html><body>Not found</body></html>".utf8), request)
        }
        var type = Self.types[(rel as NSString).pathExtension.lowercased()] ?? "application/octet-stream"
        if type.hasPrefix("text/") { type += "; charset=utf-8" }
        if rel.hasSuffix(".html") {
            data = Data(String(decoding: data, as: UTF8.self).replacingOccurrences(of: "__PORT__", with: "\(Self.port)").utf8)
        }
        return send(200, type, data, request, ranges: !type.hasPrefix("text/"))
    }

    private static let types = ["html": "text/html", "txt": "text/plain", "css": "text/css", "jpg": "image/jpeg", "png": "image/png",
                                "webp": "image/webp", "ico": "image/x-icon", "zip": "application/zip", "pdf": "application/pdf",
                                "7z": "application/x-7z-compressed", "mp4": "video/mp4", "mp3": "audio/mpeg"]

    private func content(_ rel: String) -> Data? {
        if let n = sizes[rel] { return Data((0..<n).map { UInt8(($0 * 31 + 7) % 256) }) }
        return try? Data(contentsOf: root.appendingPathComponent(rel))
    }

    private func send(_ status: Int, _ type: String, _ data: Data, _ request: GrabberRequest,
                      extra: [String: String] = [:], ranges: Bool = false) -> GrabberResponse {
        var status = status
        var start = 0, end = data.count - 1
        if ranges, status == 200, !data.isEmpty, let rng = request.headers.first(where: { $0.key.lowercased() == "range" })?.value,
           rng.hasPrefix("bytes=") {
            let parts = rng.dropFirst(6).split(separator: "-", omittingEmptySubsequences: false)
            if let a = Int(parts[0]) {
                start = a
                end = parts.count > 1 && !parts[1].isEmpty ? min(Int(parts[1]) ?? end, data.count - 1) : data.count - 1
                status = 206
            }
        }
        let body = data.isEmpty ? Data() : data.subdata(in: start..<(end + 1))
        var headers = ["Content-Type": type, "Content-Length": "\(body.count)"]
        if ranges { headers["Accept-Ranges"] = "bytes" }
        if status == 206 { headers["Content-Range"] = "bytes \(start)-\(end)/\(data.count)" }
        for (k, v) in extra { headers[k] = v }
        return GrabberResponse(status: status, headers: headers, finalURL: request.url, body: body)
    }
}

/// The app's download list, in memory (stands in for the Windows tests' DownloadStore).
final class FakeDownloadList: GrabberDownloadList, @unchecked Sendable {
    struct Item: Equatable {
        var entry: LinkEntry
        var target: GrabberAddTarget
    }
    private let lock = NSLock()
    private var stored: [Item] = []
    /// Links for which adding fails (tests).
    var failing: (LinkEntry) -> Bool = { _ in false }

    var items: [Item] { lock.lock(); defer { lock.unlock() }; return stored }

    func insert(_ url: String, target: GrabberAddTarget = GrabberAddTarget(start: false)) {
        lock.lock()
        stored.append(Item(entry: LinkEntry(url: url), target: target))
        lock.unlock()
    }

    func removeAll() { lock.lock(); stored.removeAll(); lock.unlock() }

    func existingURLs() async -> Set<String> { Set(items.map(\.entry.url)) }

    func add(_ links: [LinkEntry], to target: GrabberAddTarget) async -> [String] { addNow(links, to: target) }

    private func addNow(_ links: [LinkEntry], to target: GrabberAddTarget) -> [String] {
        lock.lock()
        defer { lock.unlock() }
        var added: [String] = []
        for l in links where !failing(l) && !stored.contains(where: { $0.entry.url == l.url }) {
            stored.append(Item(entry: l, target: target))
            added.append(l.url)
        }
        return added
    }
}

/// A clock the test moves by hand.
final class FakeClock: @unchecked Sendable {
    private let lock = NSLock()
    private var current: Date
    init(_ start: Date) { current = start }
    var now: Date { lock.lock(); defer { lock.unlock() }; return current }
    func advance(_ seconds: TimeInterval) { lock.lock(); current += seconds; lock.unlock() }
}
