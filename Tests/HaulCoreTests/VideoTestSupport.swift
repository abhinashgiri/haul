import Foundation
import Network
@testable import HaulCore

/// A small HTTP server on 127.0.0.1 for the video and updater tests: GET/HEAD, byte ranges, redirects, one request
/// per connection. `answer` decides per request.
final class TestServer: @unchecked Sendable {
    struct Request { var path: String; var query: String; var headers: [String: String] }
    enum Answer { case file(Data), status(Int), busy(Int, retryAfter: String?), redirect(String), partOf(Data, thenDrop: Int), hangUp }

    private let listener: NWListener
    private let queue = DispatchQueue(label: "test.server")
    private let lock = NSLock()
    private var seen: [Request] = []
    private let answer: @Sendable (Request) -> Answer
    private(set) var base = URL(string: "http://127.0.0.1")!

    var requests: [Request] { lock.lock(); defer { lock.unlock() }; return seen }

    init(_ answer: @escaping @Sendable (Request) -> Answer) async throws {
        self.answer = answer
        let parameters = NWParameters.tcp
        parameters.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
        listener = try NWListener(using: parameters)
        listener.newConnectionHandler = { [weak self] c in
            guard let self else { return c.cancel() }
            c.start(queue: self.queue)
            self.receive(c, Data())
        }
        await withCheckedContinuation { (cont: CheckedContinuation<Void, Never>) in
            let once = Once()
            listener.stateUpdateHandler = { state in
                if case .ready = state, once.first() { cont.resume() }
            }
            listener.start(queue: queue)
        }
        base = URL(string: "http://127.0.0.1:\(listener.port!.rawValue)")!
    }

    deinit { listener.cancel() }

    private func receive(_ c: NWConnection, _ buffer: Data) {
        c.receive(minimumIncompleteLength: 1, maximumLength: 65536) { data, _, done, error in
            let all = buffer + (data ?? Data())
            guard let end = all.range(of: Data("\r\n\r\n".utf8)) else {
                if done || error != nil { c.cancel() } else { self.receive(c, all) }
                return
            }
            self.respond(c, String(decoding: all[..<end.lowerBound], as: UTF8.self))
        }
    }

    private func respond(_ c: NWConnection, _ head: String) {
        var lines = head.components(separatedBy: "\r\n")
        let target = lines.removeFirst().split(separator: " ")[1]
        var headers: [String: String] = [:]
        for line in lines {
            guard let colon = line.firstIndex(of: ":") else { continue }
            headers[line[..<colon].lowercased()] = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
        }
        let parts = target.split(separator: "?", maxSplits: 1).map(String.init)
        let request = Request(path: parts[0], query: parts.count > 1 ? parts[1] : "", headers: headers)
        lock.lock(); seen.append(request); lock.unlock()

        func send(_ head: String, _ body: Data) {
            // Ends the connection in order (FIN) and closes it when the client has, so no data is lost on the way.
            c.send(content: Data((head + "Connection: close\r\n\r\n").utf8) + body, contentContext: .finalMessage,
                   isComplete: true, completion: .contentProcessed { _ in })
            c.receive(minimumIncompleteLength: 1, maximumLength: 1) { _, _, _, _ in c.cancel() }
        }
        switch answer(request) {
        case .hangUp: c.cancel()
        case .status(let code): send("HTTP/1.1 \(code) X\r\nContent-Length: 0\r\n", Data())
        case .busy(let code, let after):
            send("HTTP/1.1 \(code) X\r\nContent-Length: 0\r\n" + (after.map { "Retry-After: \($0)\r\n" } ?? ""), Data())
        case .redirect(let to): send("HTTP/1.1 302 Found\r\nLocation: \(to)\r\nContent-Length: 0\r\n", Data())
        case .file(let data): sendFile(data, request, drop: nil, send)
        case .partOf(let data, let drop): sendFile(data, request, drop: drop, send)
        }
    }

    private func sendFile(_ data: Data, _ request: Request, drop: Int?, _ send: (String, Data) -> Void) {
        guard let range = request.headers["range"], range.hasPrefix("bytes="),
              case let ends = range.dropFirst(6).split(separator: "-"), let from = Int(ends[0]), from < data.count else {
            return send("HTTP/1.1 200 OK\r\nContent-Length: \(data.count)\r\n", data)
        }
        let to = min(ends.count > 1 ? Int(ends[1])! : data.count - 1, data.count - 1)
        var body = data.subdata(in: from..<to + 1)
        if let drop { body = body.prefix(drop) }
        send("HTTP/1.1 206 Partial Content\r\nContent-Range: bytes \(from)-\(to)/\(data.count)\r\nContent-Length: \(to - from + 1)\r\n", body)
    }
}

final class Once: @unchecked Sendable {
    private let lock = NSLock()
    private var done = false
    func first() -> Bool { lock.lock(); defer { lock.unlock() }; defer { done = true }; return !done }
}

final class Counter: @unchecked Sendable {
    private let lock = NSLock()
    private var n = 0
    @discardableResult func next() -> Int { lock.lock(); defer { lock.unlock() }; n += 1; return n }
    var value: Int { lock.lock(); defer { lock.unlock() }; return n }
}

/// A folder in the system's temporary directory, deleted with the object.
final class TemporaryFolder: @unchecked Sendable {
    let url: URL
    init() {
        url = FileManager.default.temporaryDirectory.resolvingSymlinksInPath()
            .appendingPathComponent("haul-tests-\(UUID().uuidString)", isDirectory: true)
        try! FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
    }
    deinit { try? FileManager.default.removeItem(at: url) }

    @discardableResult func script(_ path: String, _ text: String) -> URL {
        let file = url.appendingPathComponent(path)
        try! FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try! Data(("#!/bin/bash\n" + text + "\n").utf8).write(to: file)
        try! FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: file.path)
        return file
    }
    func text(_ path: String) -> String { (try? String(contentsOf: url.appendingPathComponent(path), encoding: .utf8)) ?? "" }
    func lines(_ path: String) -> [String] { text(path).split(separator: "\n").map(String.init) }
}

func waitUntil(_ seconds: Double = 10, _ condition: () -> Bool) async -> Bool {
    let end = Date().addingTimeInterval(seconds)
    while Date() < end {
        if condition() { return true }
        try? await Task.sleep(nanoseconds: 20_000_000)
    }
    return condition()
}
