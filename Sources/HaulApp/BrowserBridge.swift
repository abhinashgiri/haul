import AppKit
import Foundation
import Network

/// A tiny local web server the browser extension talks to (only on this Mac, port 17823).
///
/// Only browser extensions may use it: requests must carry an extension Origin
/// (chrome-extension://, moz-extension://, safari-web-extension://). Web pages always send their
/// own Origin and cannot fake it, so a website cannot trigger downloads through Haul.
final class BrowserBridge: @unchecked Sendable {
    static let shared = BrowserBridge()
    static let port: UInt16 = 17823

    private var listener: NWListener?
    private let queue = DispatchQueue(label: "haul.bridge")
    private(set) var isRunning = false

    struct AddRequest: Decodable {
        var url: String
        var filename: String?
        var referrer: String?
        var cookies: String?
        var userAgent: String?
        var pageTitle: String?
        var direct: Bool?          // true: start without showing the dialog
    }

    /// Most bytes one request may have (headers and body); larger requests get 413.
    static let maxRequestBytes = 2 * 1024 * 1024   // like Haul for Windows: "all links on this page" can be big
    /// Most links one /links request may carry; more are dropped (the extension sends no more than this).
    static let maxLinks = 5000
    static let maxLinkText = 300

    /// One link from a page: its http(s) address and the link's text (or alt/title), if any.
    struct PageLink: Equatable {
        var url: String
        var text: String?
    }

    /// "Download all links on this page" (`POST /links`, same JSON as Haul for Windows):
    /// `{links: [{url, text?} | "url", …], pageUrl?, pageTitle?, referrer?, cookies?, userAgent?}`. Links are http(s)
    /// only, without repeats, at most `maxLinks`. Cookies/userAgent/referrer are the page's, for the links picked.
    struct LinksRequest: Equatable {
        var links: [PageLink]
        var pageURL: String?
        var pageTitle: String?
        var referrer: String?
        var cookies: String?
        var userAgent: String?
    }

    /// Reads the /links JSON (port of the Windows `ParseLinks`). Nil when it isn't an object with a "links" array
    /// holding at least one usable link, or when a page field isn't a string. Entries that aren't http(s) links are
    /// skipped; repeats are dropped (first text wins); texts are trimmed, whitespace collapsed, cut to 300 characters.
    static func parseLinks(_ body: Data) -> LinksRequest? {
        guard let root = try? JSONSerialization.jsonObject(with: body) as? [String: Any],
              let array = root["links"] as? [Any] else { return nil }
        // Missing, null or "" → nil; any other non-string → a bad request.
        func text(_ name: String) throws -> String? {
            guard let v = root[name], !(v is NSNull) else { return nil }
            guard let s = v as? String else { throw CocoaError(.coderInvalidValue) }
            return s.isEmpty ? nil : s
        }
        var seen = Set<String>()
        var links: [PageLink] = []
        for entry in array {
            if links.count >= maxLinks { break }
            var url: String?
            var label: String?
            if let s = entry as? String { url = s }
            else if let o = entry as? [String: Any] {
                url = o["url"] as? String
                label = cleanText(o["text"] as? String)
            } else { continue }
            guard let u = url, isWebURL(u), seen.insert(u).inserted else { continue }
            links.append(PageLink(url: u, text: label))
        }
        guard !links.isEmpty else { return nil }
        do {
            let page = try text("pageUrl")
            return LinksRequest(links: links, pageURL: page.flatMap { isWebURL($0) ? $0 : nil }, pageTitle: try text("pageTitle"),
                                referrer: try text("referrer"), cookies: try text("cookies"), userAgent: try text("userAgent"))
        } catch {
            return nil
        }
    }

    static func isWebURL(_ text: String) -> Bool {
        guard let u = URL(string: text), let scheme = u.scheme?.lowercased(), scheme == "http" || scheme == "https",
              let host = u.host, !host.isEmpty else { return false }
        return true
    }

    static func cleanText(_ text: String?) -> String? {
        guard let text else { return nil }
        var out = ""
        var space = false
        for ch in text.trimmingCharacters(in: .whitespacesAndNewlines) {
            if ch.isWhitespace || ch.unicodeScalars.allSatisfy({ CharacterSet.controlCharacters.contains($0) }) { space = true; continue }
            if space && !out.isEmpty { out.append(" ") }
            space = false
            out.append(ch)
            if out.count >= maxLinkText { break }
        }
        return out.isEmpty ? nil : out
    }

    func start() {
        guard listener == nil else { return }
        do {
            let params = NWParameters.tcp
            params.requiredLocalEndpoint = NWEndpoint.hostPort(host: .ipv4(.loopback), port: NWEndpoint.Port(rawValue: Self.port)!)
            params.allowLocalEndpointReuse = true
            let listener = try NWListener(using: params)
            listener.newConnectionHandler = { [weak self] connection in self?.handle(connection) }
            listener.stateUpdateHandler = { [weak self] state in
                if case .ready = state { self?.isRunning = true }
                if case .failed = state { self?.isRunning = false }
            }
            listener.start(queue: queue)
            self.listener = listener
        } catch {
            NSLog("Haul: browser bridge could not start: \(error)")
        }
    }

    func stop() {
        listener?.cancel()
        listener = nil
        isRunning = false
    }

    // MARK: - HTTP

    private func handle(_ connection: NWConnection) {
        connection.start(queue: queue)
        receive(connection, buffer: Data())
    }

    private func receive(_ connection: NWConnection, buffer: Data) {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 256 * 1024) { [weak self] data, _, done, error in
            guard let self else { return }
            var buffer = buffer
            if let data { buffer.append(data) }
            if let declared = HTTPRequest.declaredLength(buffer), declared > Self.maxRequestBytes {
                // Too large: say so (the extension tells the user to pick fewer links) instead of just hanging up.
                let origin = HTTPRequest.origin(buffer)
                let allowed = origin.map(Self.isExtensionOrigin) == true
                self.send(connection, status: allowed ? 413 : 403,
                          body: allowed ? #"{"error":"request too large"}"# : #"{"error":"only the Haul browser extension may use this"}"#,
                          origin: allowed ? origin : nil, unread: true)
            } else if let request = HTTPRequest(buffer) {
                self.respond(to: request, on: connection)
            } else if done || error != nil || buffer.count > Self.maxRequestBytes {
                connection.cancel()
            } else {
                self.receive(connection, buffer: buffer)
            }
        }
    }

    private func respond(to request: HTTPRequest, on connection: NWConnection) {
        let origin = request.headers["origin"] ?? ""
        guard Self.isExtensionOrigin(origin) else {
            return send(connection, status: 403, body: #"{"error":"only the Haul browser extension may use this"}"#, origin: nil)
        }
        switch (request.method, request.path) {
        case ("OPTIONS", _):
            send(connection, status: 204, body: "", origin: origin)
        case ("GET", "/ping"), ("POST", "/ping"):
            ExtensionStatus.noteContact()
            let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "dev"
            send(connection, status: 200, body: #"{"app":"Haul","version":"\#(version)"}"#, origin: origin)
        case ("POST", "/add"):
            guard let add = try? JSONDecoder().decode(AddRequest.self, from: request.body),
                  let url = URL(string: add.url), ["http", "https"].contains(url.scheme?.lowercased() ?? "") else {
                return send(connection, status: 400, body: #"{"error":"bad request"}"#, origin: origin)
            }
            var headers: [String: String] = [:]
            if let c = add.cookies, !c.isEmpty { headers["Cookie"] = c }
            if let r = add.referrer, !r.isEmpty { headers["Referer"] = r }
            if let ua = add.userAgent, !ua.isEmpty { headers["User-Agent"] = ua }
            DispatchQueue.main.async {
                AppActions.receivedFromBrowser(url: url, headers: headers, filename: add.filename, direct: add.direct ?? false)
            }
            send(connection, status: 200, body: #"{"ok":true}"#, origin: origin)
        case ("POST", "/links"):
            guard let links = Self.parseLinks(request.body) else {
                return send(connection, status: 400, body: #"{"error":"bad request"}"#, origin: origin)
            }
            DispatchQueue.main.async {
                MainActor.assumeIsolated { TaskWindows.showPageLinks(links) }
            }
            send(connection, status: 200, body: #"{"ok":true,"count":\#(links.links.count)}"#, origin: origin)
        default:
            send(connection, status: 404, body: #"{"error":"not found"}"#, origin: origin)
        }
    }

    static func isExtensionOrigin(_ origin: String) -> Bool {
        ["chrome-extension://", "moz-extension://", "safari-web-extension://"].contains { origin.hasPrefix($0) }
    }

    /// `unread`: the client is still sending. Closing now would reset the connection and it would never see the answer,
    /// so the rest is read and dropped first (at most 3 s and 8 MB).
    private func send(_ connection: NWConnection, status: Int, body: String, origin: String?, unread: Bool = false) {
        let reason = HTTPURLResponse.localizedString(forStatusCode: status).capitalized
        var head = "HTTP/1.1 \(status) \(reason)\r\n"
        head += "Content-Type: application/json\r\nContent-Length: \(body.utf8.count)\r\nConnection: close\r\n"
        if let origin {
            head += "Access-Control-Allow-Origin: \(origin)\r\n"
            head += "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\nAccess-Control-Allow-Headers: Content-Type\r\n"
            head += "Access-Control-Allow-Private-Network: true\r\n"
        }
        let answer = Data((head + "\r\n" + body).utf8)
        guard unread else {
            return connection.send(content: answer, completion: .contentProcessed { _ in connection.cancel() })
        }
        connection.send(content: answer, contentContext: .finalMessage, isComplete: true, completion: .contentProcessed { _ in })
        queue.asyncAfter(deadline: .now() + 3) { connection.cancel() }
        drain(connection, left: 8 * 1024 * 1024)
    }

    private func drain(_ connection: NWConnection, left: Int) {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 256 * 1024) { [weak self] data, _, done, error in
            let left = left - (data?.count ?? 0)
            if done || error != nil || left <= 0 { connection.cancel() } else { self?.drain(connection, left: left) }
        }
    }
}

/// Minimal HTTP/1.1 request parser: returns nil until the full request has arrived.
struct HTTPRequest {
    var method: String
    var path: String
    var headers: [String: String]
    var body: Data

    init?(_ data: Data) {
        guard let end = data.range(of: Data("\r\n\r\n".utf8)) else { return nil }
        let head = String(decoding: data[..<end.lowerBound], as: UTF8.self)
        var lines = head.components(separatedBy: "\r\n")
        let first = lines.removeFirst().split(separator: " ")
        guard first.count >= 2 else { return nil }
        method = String(first[0])
        path = String(first[1].split(separator: "?").first ?? "")
        headers = [:]
        for line in lines {
            guard let colon = line.firstIndex(of: ":") else { continue }
            headers[line[..<colon].lowercased()] = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
        }
        let length = Int(headers["content-length"] ?? "0") ?? 0
        let bodyStart = end.upperBound
        guard data.count - bodyStart >= length else { return nil }
        body = data[bodyStart..<(bodyStart + length)]
    }

    /// The Content-Length of a request whose headers have arrived (nil before that).
    static func declaredLength(_ data: Data) -> Int? {
        header("content-length", in: data).flatMap { Int($0) }
    }

    /// The Origin header of a request whose headers have arrived.
    static func origin(_ data: Data) -> String? { header("origin", in: data) }

    private static func header(_ name: String, in data: Data) -> String? {
        guard let end = data.range(of: Data("\r\n\r\n".utf8)) else { return nil }
        for line in String(decoding: data[..<end.lowerBound], as: UTF8.self).components(separatedBy: "\r\n").dropFirst() {
            guard let colon = line.firstIndex(of: ":"), line[..<colon].lowercased() == name else { continue }
            return line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
        }
        return nil
    }
}
