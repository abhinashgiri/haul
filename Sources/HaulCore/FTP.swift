import Foundation
import Network

/// FTP for downloads (URLSession has none). Ported from the Windows engine (`windows/src/Haul.Core/Net/Ftp.cs`):
/// one control connection, passive data connections (EPSV, then PASV), binary mode, SIZE/MDTM/REST, UTF-8 names.
/// Through a manual proxy both connections are tunnelled (SOCKS5 or HTTP CONNECT). No FTPS: Network.framework
/// can't start TLS on a connection that is already open (AUTH TLS), so ftps:// links are refused.

struct FTPReply: Equatable, Sendable {
    var code: Int
    var text: String
    func `is`(_ first: Int) -> Bool { code / 100 == first }
    var description: String { "\(code) \(text)" }
}

/// An FTP failure. Public so the app's retry rules can see it (`RetryClassifiable`): permanent ones (a refused login,
/// a 5xx reply such as 550 "no such file") reach the app as `FTPError`; the rest as `HaulError.network`.
public enum FTPError: Error, LocalizedError, Equatable, RetryClassifiable {
    /// The server refused (code and its text).
    case reply(Int, String)
    case loginFailed(String)
    case network(String)
    case timedOut

    public var errorDescription: String? {
        switch self {
        case .reply(550, let text): return "The FTP server has no such file (550 \(text))."
        case .reply(let code, let text): return "The FTP server answered \(code) \(text)."
        case .loginFailed(let text): return "The FTP server refused the login (\(text)). Check the user name and password."
        case .network(let text): return text
        case .timedOut: return "The FTP server did not answer in time."
        }
    }

    /// Retrying won't help (wrong password, no such file).
    var isPermanent: Bool {
        switch self {
        case .loginFailed: return true
        case .reply(let code, _): return code == 550 || code == 553
        default: return false
        }
    }

    /// For `RetryPolicy`: 4xx replies (421 too many users, 425/426 data connection trouble), lost connections and
    /// timeouts are worth another try; a refused login and 5xx replies are not. Other replies: the policy decides.
    public var isRetryable: Bool? {
        switch self {
        case .loginFailed: return false
        case .reply(let code, _):
            if RetryPolicy.isTemporaryFTPReply(code) { return true }
            return (500...599).contains(code) ? false : nil
        case .network(let message): return !RetryPolicy.isDiskFull(message)
        case .timedOut: return true
        }
    }
}

// MARK: - Parsing (pure, unit-tested)

enum FTPParse {
    /// The first line of a reply: code and whether more lines follow ("123-…").
    static func replyStart(_ line: String) -> (code: Int, multiline: Bool, text: String)? {
        let chars = Array(line)
        guard chars.count >= 3, let code = Int(String(chars[0..<3])), chars[0..<3].allSatisfy(\.isNumber) else { return nil }
        let multiline = chars.count > 3 && chars[3] == "-"
        let text = chars.count > 4 ? String(chars[4...]) : ""
        return (code, multiline, text.trimmingCharacters(in: .whitespaces))
    }

    /// True when `line` ends the multi-line reply that started with `code`.
    static func endsMultiline(_ line: String, code: Int) -> Bool {
        let prefix = String(format: "%03d", code)
        return line == prefix || line.hasPrefix(prefix + " ")
    }

    /// Parses a whole reply from its lines (tests; the session reads line by line).
    static func reply(_ lines: [String]) -> FTPReply? {
        guard let first = lines.first, let start = replyStart(first) else { return nil }
        if start.multiline {
            guard lines.dropFirst().contains(where: { endsMultiline($0, code: start.code) }) else { return nil }
        }
        return FTPReply(code: start.code, text: start.text)
    }

    /// "Entering Extended Passive Mode (|||6446|)" → 6446.
    static func epsvPort(_ text: String) -> Int? {
        guard let r = text.range(of: #"\|\|\|(\d+)\|"#, options: .regularExpression) else { return nil }
        let digits = text[r].dropFirst(3).dropLast()
        guard let port = Int(digits), (1...65535).contains(port) else { return nil }
        return port
    }

    /// "Entering Passive Mode (192,168,1,2,19,137)" → ("192.168.1.2", 5001).
    static func pasv(_ text: String) -> (host: String, port: Int)? {
        guard let r = text.range(of: #"\d+,\d+,\d+,\d+,\d+,\d+"#, options: .regularExpression) else { return nil }
        let n = text[r].split(separator: ",").compactMap { Int($0) }
        guard n.count == 6, n.allSatisfy({ (0...255).contains($0) }) else { return nil }
        let port = n[4] * 256 + n[5]
        guard (1...65535).contains(port) else { return nil }
        return ("\(n[0]).\(n[1]).\(n[2]).\(n[3])", port)
    }

    /// SIZE's "213 12345" text → 12345.
    static func size(_ reply: FTPReply) -> Int64? {
        guard reply.code == 213, let n = Int64(reply.text.trimmingCharacters(in: .whitespaces)), n >= 0 else { return nil }
        return n
    }

    /// MDTM's "213 20261210153000[.123]" (UTC) → an HTTP date like Last-Modified, "Thu, 10 Dec 2026 15:30:00 GMT".
    static func mdtm(_ reply: FTPReply) -> String? {
        guard reply.code == 213 else { return nil }
        let t = reply.text.trimmingCharacters(in: .whitespaces)
        guard t.count >= 14, t.prefix(14).allSatisfy(\.isNumber) else { return nil }
        let parser = DateFormatter()
        parser.locale = Locale(identifier: "en_US_POSIX")
        parser.timeZone = TimeZone(identifier: "UTC")
        parser.dateFormat = "yyyyMMddHHmmss"
        guard let date = parser.date(from: String(t.prefix(14))) else { return nil }
        let out = DateFormatter()
        out.locale = Locale(identifier: "en_US_POSIX")
        out.timeZone = TimeZone(identifier: "GMT")
        out.dateFormat = "EEE, dd MMM yyyy HH:mm:ss 'GMT'"
        return out.string(from: date)
    }

    /// CR, LF or NUL anywhere (checked on scalars: "\r\n" is a single Character, so `contains("\r")` misses it).
    static func hasLineBreak(_ text: String) -> Bool {
        text.unicodeScalars.contains { $0 == "\r" || $0 == "\n" || $0 == "\0" }
    }

    /// The file's path for FTP commands: the link's path relative to the login folder (RFC 1738); "/%2F…" is absolute.
    static func path(of url: URL) throws -> String {
        var raw = url.path(percentEncoded: true)
        if raw.hasPrefix("/") { raw.removeFirst() }
        if let type = raw.range(of: ";type=", options: .caseInsensitive) { raw = String(raw[..<type.lowerBound]) }
        let path = raw.removingPercentEncoding ?? raw
        if path.isEmpty { throw FTPError.reply(550, "No file name in the link.") }
        if hasLineBreak(path) { throw HaulError.notHTTP }
        return path
    }
}

// MARK: - TCP stream on NWConnection

/// A TCP connection with async send/receive, a read buffer and timeouts. Safe to `close` from any thread.
final class TCPStream: @unchecked Sendable {
    let connection: NWConnection
    private let queue = DispatchQueue(label: "haul.ftp.tcp")
    private let lock = NSLock()
    private var buffer = Data()
    private var closed = false

    private init(_ connection: NWConnection) { self.connection = connection }

    /// Connects to host:port (directly, or through `route`, the manual proxy).
    static func connect(host: String, port: Int, route: ProxyRoute?, timeout: TimeInterval) async throws -> TCPStream {
        if let route {
            let stream = try await open(.hostPort(host: NWEndpoint.Host(route.host), port: try nwPort(route.port)), timeout: timeout)
            do {
                switch route.kind {
                case .socks5: try await stream.socks5(host: host, port: port, route: route, timeout: timeout)
                case .http: try await stream.httpConnect(host: host, port: port, route: route, timeout: timeout)
                }
            } catch {
                stream.close(reset: true)
                throw error
            }
            return stream
        }
        return try await open(.hostPort(host: NWEndpoint.Host(host), port: try nwPort(port)), timeout: timeout)
    }

    static func nwPort(_ port: Int) throws -> NWEndpoint.Port {
        guard let p = NWEndpoint.Port(rawValue: UInt16(clamping: port)), port > 0 else { throw FTPError.network("Bad port \(port).") }
        return p
    }

    static func open(_ endpoint: NWEndpoint, timeout: TimeInterval) async throws -> TCPStream {
        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true
        tcp.connectionTimeout = max(1, Int(timeout))
        let stream = TCPStream(NWConnection(to: endpoint, using: NWParameters(tls: nil, tcp: tcp)))
        try await stream.start(timeout: timeout)
        return stream
    }

    private func start(timeout: TimeInterval) async throws {
        let once = Once()
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
                connection.stateUpdateHandler = { [connection] state in
                    switch state {
                    case .ready:
                        once.run { cont.resume() }
                    case .waiting(let error), .failed(let error):
                        once.run { cont.resume(throwing: FTPError.network("Could not connect to the FTP server (\(error.localizedDescription)).")) }
                        connection.cancel()
                    case .cancelled:
                        once.run { cont.resume(throwing: CancellationError()) }
                    default: break
                    }
                }
                connection.start(queue: queue)
                queue.asyncAfter(deadline: .now() + timeout) { [connection] in
                    once.run { cont.resume(throwing: FTPError.timedOut) }
                    connection.cancel()
                }
            }
        } onCancel: {
            connection.forceCancel()
        }
    }

    /// The server's address, so passive data connections go to the same machine (not another DNS answer).
    var remoteHost: NWEndpoint.Host? {
        if case .hostPort(let host, _)? = connection.currentPath?.remoteEndpoint { return host }
        return nil
    }

    func send(_ data: Data, timeout: TimeInterval) async throws {
        _ = try await withTimeout(timeout) { cont in
            self.connection.send(content: data, completion: .contentProcessed { error in
                if let error { cont(.failure(FTPError.network("FTP connection error: \(error.localizedDescription)"))) } else { cont(.success(Data())) }
            })
        }
    }

    /// Up to `max` bytes; empty = the other side closed.
    func receive(max: Int, timeout: TimeInterval) async throws -> Data {
        if let buffered = takeBuffered(max) { return buffered }
        return try await withTimeout(timeout) { cont in
            self.connection.receive(minimumIncompleteLength: 1, maximumLength: max) { data, _, isComplete, error in
                if let data, !data.isEmpty { cont(.success(data)) }
                else if let error { cont(.failure(FTPError.network("FTP connection error: \(error.localizedDescription)"))) }
                else if isComplete { cont(.success(Data())) }
                else { cont(.success(Data())) }
            }
        }
    }

    private func takeBuffered(_ max: Int) -> Data? {
        lock.lock(); defer { lock.unlock() }
        guard !buffer.isEmpty else { return nil }
        let n = min(max, buffer.count)
        let out = buffer.prefix(n)
        buffer.removeFirst(n)
        return Data(out)
    }

    private func unread(_ data: Data) {
        guard !data.isEmpty else { return }
        lock.lock(); buffer.insert(contentsOf: data, at: 0); lock.unlock()
    }

    /// One line (without CR LF). Lines over 64 KB are an error.
    func readLine(timeout: TimeInterval) async throws -> String {
        var line = Data()
        while true {
            let chunk = try await receive(max: 8192, timeout: timeout)
            if chunk.isEmpty { throw FTPError.network("The FTP server closed the connection.") }
            if let nl = chunk.firstIndex(of: 10) {
                line.append(chunk[chunk.startIndex..<nl])
                unread(Data(chunk[chunk.index(after: nl)...]))
                if line.last == 13 { line.removeLast() }
                return String(decoding: line, as: UTF8.self)
            }
            line.append(chunk)
            if line.count > 64 * 1024 { throw FTPError.network("The FTP server sent a line that is too long.") }
        }
    }

    private func readExact(_ n: Int, timeout: TimeInterval) async throws -> Data {
        var out = Data()
        while out.count < n {
            let chunk = try await receive(max: n - out.count, timeout: timeout)
            if chunk.isEmpty { throw FTPError.network("Proxy: the proxy closed the connection.") }
            out.append(chunk)
        }
        return out
    }

    /// Runs one callback-style operation with a timeout and task cancellation (both cancel the connection).
    private func withTimeout(_ timeout: TimeInterval,
                             _ body: @escaping (@escaping @Sendable (Result<Data, Error>) -> Void) -> Void) async throws -> Data {
        let once = Once()
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Data, Error>) in
                let timer = DispatchWorkItem { [connection] in
                    once.run { cont.resume(throwing: FTPError.timedOut) }
                    connection.forceCancel()
                }
                queue.asyncAfter(deadline: .now() + timeout, execute: timer)
                body { result in
                    timer.cancel()
                    once.run { cont.resume(with: result) }
                }
            }
        } onCancel: {
            connection.forceCancel()
        }
    }

    /// Closes; `reset` drops it at once (used to stop a transfer early).
    func close(reset: Bool = false) {
        lock.lock()
        let wasClosed = closed
        closed = true
        lock.unlock()
        guard !wasClosed else { return }
        if reset { connection.forceCancel() } else { connection.cancel() }
    }

    // MARK: Proxies

    private func socks5(host: String, port: Int, route: ProxyRoute, timeout: TimeInterval) async throws {
        let withLogin = !(route.username ?? "").isEmpty
        try await send(Data(withLogin ? [5, 2, 0, 2] : [5, 1, 0]), timeout: timeout)
        let choice = try await readExact(2, timeout: timeout)
        guard choice[0] == 5 else { throw FTPError.network("Proxy: the proxy is not a SOCKS5 proxy.") }
        if choice[1] == 2 {
            let user = Data((route.username ?? "").utf8), pass = Data((route.password ?? "").utf8)
            guard user.count < 256, pass.count < 256 else { throw FTPError.network("Proxy: user name or password too long.") }
            try await send(Data([1, UInt8(user.count)]) + user + Data([UInt8(pass.count)]) + pass, timeout: timeout)
            let answer = try await readExact(2, timeout: timeout)
            guard answer[1] == 0 else { throw FTPError.network("Proxy: the SOCKS proxy refused the login.") }
        } else if choice[1] != 0 {
            throw FTPError.network("Proxy: the SOCKS proxy wants a login method Haul doesn't support.")
        }
        let name = Data(host.utf8)
        guard name.count < 256 else { throw FTPError.network("Proxy: host name too long.") }
        try await send(Data([5, 1, 0, 3, UInt8(name.count)]) + name + Data([UInt8(port >> 8), UInt8(port & 0xFF)]), timeout: timeout)
        let head = try await readExact(4, timeout: timeout)
        guard head[0] == 5 else { throw FTPError.network("Proxy: bad SOCKS5 answer.") }
        guard head[1] == 0 else { throw FTPError.network("Proxy: the SOCKS proxy could not connect to \(host):\(port) (error \(head[1])).") }
        let addressLength: Int
        switch head[3] {
        case 1: addressLength = 4
        case 4: addressLength = 16
        case 3: addressLength = Int(try await readExact(1, timeout: timeout)[0])
        default: throw FTPError.network("Proxy: bad SOCKS5 answer.")
        }
        _ = try await readExact(addressLength + 2, timeout: timeout)
    }

    private func httpConnect(host: String, port: Int, route: ProxyRoute, timeout: TimeInterval) async throws {
        let authority = host.contains(":") ? "[\(host)]:\(port)" : "\(host):\(port)"
        var text = "CONNECT \(authority) HTTP/1.1\r\nHost: \(authority)\r\n"
        if let user = route.username, !user.isEmpty {
            text += "Proxy-Authorization: Basic \(Data("\(user):\(route.password ?? "")".utf8).base64EncodedString())\r\n"
        }
        text += "\r\n"
        try await send(Data(text.utf8), timeout: timeout)
        let status = try await readLine(timeout: timeout)
        while try await !readLine(timeout: timeout).isEmpty {}
        let parts = status.split(separator: " ")
        guard parts.count >= 2, let code = Int(parts[1]) else { throw FTPError.network("Proxy: bad answer from the HTTP proxy.") }
        if code == 407 { throw FTPError.network("Proxy: the proxy refused the login (407).") }
        guard (200..<300).contains(code) else { throw FTPError.network("Proxy: the proxy refused to connect to \(authority) (\(status)).") }
    }
}

/// Runs a closure once (continuations must resume exactly once).
final class Once: @unchecked Sendable {
    private let lock = NSLock()
    private var done = false
    func run(_ body: () -> Void) {
        lock.lock()
        let first = !done
        done = true
        lock.unlock()
        if first { body() }
    }
}

// MARK: - Session

/// One logged-in FTP control connection. Used by one worker at a time; `close` may be called from anywhere.
final class FTPSession: @unchecked Sendable {
    static let anonymousUser = "anonymous"
    static let anonymousPassword = "haul@"

    private let control: TCPStream
    private let host: String
    private let route: ProxyRoute?
    private let timeout: TimeInterval
    private var noEPSV = false
    private var data: TCPStream?
    private let lock = NSLock()
    private var _broken = false

    /// Set after an error that leaves the control connection in an unknown state; open a new session.
    var broken: Bool {
        get { lock.lock(); defer { lock.unlock() }; return _broken }
        set { lock.lock(); _broken = newValue; lock.unlock() }
    }

    private init(control: TCPStream, host: String, route: ProxyRoute?, timeout: TimeInterval) {
        self.control = control
        self.host = host
        self.route = route
        self.timeout = timeout
    }

    /// Connects and logs in, binary mode. Login: the link's user:password, else a saved site login, else anonymous.
    static func open(url: URL, network: NetworkConfig, link: URL?, timeout: TimeInterval) async throws -> FTPSession {
        guard url.scheme?.lowercased() == "ftp" else {
            throw HaulError.network("Encrypted FTP (ftps://) is not supported yet. Try the link with ftp:// instead.")
        }
        guard let rawHost = url.host, !rawHost.isEmpty else { throw HaulError.notHTTP }
        let host = rawHost.trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
        let route = network.ftpRoute(for: url)
        let control = try await TCPStream.connect(host: host, port: url.port ?? 21, route: route, timeout: timeout)
        let session = FTPSession(control: control, host: host, route: route, timeout: timeout)
        do {
            try await session.login(network.credential(for: url, link: link))
            return session
        } catch {
            session.close()
            throw error
        }
    }

    private func login(_ credential: Credential?) async throws {
        var greeting = try await readReply()
        while greeting.code == 120 { greeting = try await readReply() }
        guard greeting.code == 220 else {
            throw greeting.code == 421 ? FTPError.reply(421, greeting.text) : FTPError.reply(greeting.code, greeting.text)
        }
        let user = credential.map(\.user).flatMap { $0.isEmpty ? nil : $0 }
        var reply = try await command("USER " + (user ?? Self.anonymousUser))
        if reply.code == 331 { reply = try await command("PASS " + (user == nil ? Self.anonymousPassword : credential!.password)) }
        if reply.code == 332 { throw FTPError.loginFailed("the server wants an account name, which Haul doesn't support") }
        guard reply.code == 230 || reply.code == 202 else {
            if reply.code == 530 { throw FTPError.loginFailed(reply.description) }
            throw FTPError.reply(reply.code, reply.text)
        }
        _ = try await command("OPTS UTF8 ON")   // ignored by servers that are UTF-8 anyway
        let type = try await command("TYPE I")
        guard type.is(2) else { throw FTPError.reply(type.code, type.text) }
    }

    // MARK: Commands

    func command(_ text: String) async throws -> FTPReply {
        guard !FTPParse.hasLineBreak(text) else { throw FTPError.network("Bad FTP command.") }
        do {
            try await control.send(Data((text + "\r\n").utf8), timeout: timeout)
            return try await readReply()
        } catch {
            broken = true
            throw error   // never include the command: it may hold the password
        }
    }

    private func readReply() async throws -> FTPReply {
        do {
            let first = try await control.readLine(timeout: timeout)
            guard let start = FTPParse.replyStart(first) else {
                throw FTPError.network("The FTP server sent something unexpected: \(first.prefix(120))")
            }
            if start.multiline {
                while !FTPParse.endsMultiline(try await control.readLine(timeout: timeout), code: start.code) {}
            }
            return FTPReply(code: start.code, text: start.text)
        } catch {
            broken = true
            throw error
        }
    }

    // MARK: File information

    /// Size in bytes, or nil when the server has no SIZE. 550 (not there) throws.
    func size(_ path: String) async throws -> Int64? {
        let reply = try await command("SIZE " + path)
        if reply.code == 550 { throw FTPError.reply(550, reply.text) }
        return FTPParse.size(reply)
    }

    /// Modification time from MDTM as an HTTP date (used like Last-Modified to check a resume), or nil.
    func modified(_ path: String) async throws -> String? {
        FTPParse.mdtm(try await command("MDTM " + path))
    }

    /// True when the server accepts REST in binary mode (needed to resume and to split the file).
    func supportsRestart() async throws -> Bool {
        guard try await command("REST 1").code == 350 else { return false }
        _ = try await command("REST 0")
        return true
    }

    // MARK: Transfers

    /// Starts sending the file from `offset`; returns the data connection. Read it to the end and call
    /// `finishTransfer`, or stop early with `abortTransfer`.
    func retrieve(_ path: String, offset: Int64) async throws -> TCPStream {
        if offset > 0 {
            let rest = try await command("REST \(offset)")
            guard rest.code == 350 else { throw FTPError.reply(rest.code, rest.text) }
        }
        let stream = try await openDataConnection()
        setData(stream)
        let reply = try await command("RETR " + path)
        guard reply.code == 125 || reply.code == 150 else {
            closeData(reset: true)
            if reply.is(2) { broken = true }   // finished without a transfer: we can't tell where we are
            throw FTPError.reply(reply.code, reply.text)
        }
        return stream
    }

    private func openDataConnection() async throws -> TCPStream {
        var port: Int?
        if !noEPSV {
            let epsv = try await command("EPSV")
            if epsv.code == 229, let p = FTPParse.epsvPort(epsv.text) { port = p } else { noEPSV = true }
        }
        if port == nil {
            let pasv = try await command("PASV")
            // Use the control connection's address, not the one in the reply: servers behind NAT often report a
            // private address, and connecting elsewhere than the server is a known FTP abuse (like curl's default).
            guard pasv.code == 227, let p = FTPParse.pasv(pasv.text) else { throw FTPError.reply(pasv.code, pasv.text) }
            port = p.port
        }
        guard let port else { throw FTPError.network("The FTP server gave a bad data port.") }
        if route == nil, let remote = control.remoteHost {
            return try await TCPStream.open(.hostPort(host: remote, port: try TCPStream.nwPort(port)), timeout: timeout)
        }
        // Through a proxy the server's own address is unknown: use the host name.
        return try await TCPStream.connect(host: host, port: port, route: route, timeout: timeout)
    }

    /// After the data ended: the server must confirm the transfer (226/250).
    func finishTransfer() async throws {
        closeData(reset: false)
        let reply = try await readReply()
        guard reply.is(2) else {
            if !reply.is(4) && !reply.is(5) { broken = true }
            throw FTPError.reply(reply.code, reply.text)
        }
    }

    /// Stops a transfer early by resetting the data connection, then resynchronises the control connection:
    /// servers answer an interrupted RETR with 426 or 451, some with 426 and then 226, some with 226 alone. So Haul
    /// sends NOOP and reads until it has seen both the transfer's final reply and NOOP's 200. If that doesn't work
    /// out, the session is marked broken and the next transfer logs in on a fresh connection.
    func abortTransfer() async {
        closeData(reset: true)
        guard !broken else { return }
        do {
            try await control.send(Data("NOOP\r\n".utf8), timeout: 5)
            var transferEnded = false, noopAnswered = false
            var replies = 0
            while !(transferEnded && noopAnswered) {
                replies += 1
                if replies > 6 { broken = true; return }
                let reply = try await readReply()
                if reply.code == 200 { noopAnswered = true }
                else if reply.is(2) || reply.is(4) || reply.is(5) { transferEnded = true }
                else if reply.is(1) { continue }
                else { broken = true; return }
            }
        } catch {
            broken = true
        }
    }

    private func setData(_ stream: TCPStream) {
        lock.lock(); data = stream; lock.unlock()
    }

    private func closeData(reset: Bool) {
        lock.lock()
        let stream = data
        data = nil
        lock.unlock()
        stream?.close(reset: reset)
    }

    /// Says goodbye politely (best effort) and closes.
    func quit() async {
        if !broken {
            _ = try? await control.send(Data("QUIT\r\n".utf8), timeout: 2)
        }
        close()
    }

    func close() {
        broken = true
        closeData(reset: true)
        control.close(reset: false)
    }
}

/// The FTP version of the probe: log in, SIZE, MDTM and whether REST works.
enum FTPProber {
    static func probe(url: URL, network: NetworkConfig, timeout: TimeInterval) async throws -> RemoteInfo {
        let path: String
        do { path = try FTPParse.path(of: url) } catch { throw engineError(error) }
        var session: FTPSession?
        do {
            let s = try await FTPSession.open(url: url, network: network, link: url, timeout: timeout)
            session = s
            let size = try await s.size(path)
            let modified = try await s.modified(path)
            let restart = (size ?? 0) > 1 ? try await s.supportsRestart() : false
            await s.quit()
            let name = (path as NSString).lastPathComponent
            return RemoteInfo(originalURL: url, finalURL: url, size: size, acceptsRanges: restart, etag: nil,
                              lastModified: modified, suggestedFilename: Prober.sanitizeFilename(name.isEmpty ? "download" : name),
                              mimeType: nil)
        } catch {
            session?.close()
            throw engineError(error)
        }
    }

    /// FTP errors as the engine's errors (messages without passwords).
    static func engineError(_ error: Error) -> Error {
        switch error {
        case let e as HaulError: return e
        // Permanent ones stay FTPError so RetryPolicy (via RetryClassifiable) doesn't retry them; same message.
        case let e as FTPError: return e.isRetryable == false ? e : HaulError.network(e.errorDescription ?? "FTP error.")
        case is CancellationError: return HaulError.paused
        default: return HaulError.network(LinkCredentials.redact(error.localizedDescription))
        }
    }
}
