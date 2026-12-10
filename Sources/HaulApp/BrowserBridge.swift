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
            if let request = HTTPRequest(buffer) {
                self.respond(to: request, on: connection)
            } else if done || error != nil || buffer.count > 1_000_000 {
                connection.cancel()
            } else {
                self.receive(connection, buffer: buffer)
            }
        }
    }

    private func respond(to request: HTTPRequest, on connection: NWConnection) {
        let origin = request.headers["origin"] ?? ""
        let fromExtension = ["chrome-extension://", "moz-extension://", "safari-web-extension://"].contains { origin.hasPrefix($0) }
        guard fromExtension else {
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
        default:
            send(connection, status: 404, body: #"{"error":"not found"}"#, origin: origin)
        }
    }

    private func send(_ connection: NWConnection, status: Int, body: String, origin: String?) {
        let reason = HTTPURLResponse.localizedString(forStatusCode: status).capitalized
        var head = "HTTP/1.1 \(status) \(reason)\r\n"
        head += "Content-Type: application/json\r\nContent-Length: \(body.utf8.count)\r\nConnection: close\r\n"
        if let origin {
            head += "Access-Control-Allow-Origin: \(origin)\r\n"
            head += "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\nAccess-Control-Allow-Headers: Content-Type\r\n"
            head += "Access-Control-Allow-Private-Network: true\r\n"
        }
        connection.send(content: Data((head + "\r\n" + body).utf8), completion: .contentProcessed { _ in connection.cancel() })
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
}
