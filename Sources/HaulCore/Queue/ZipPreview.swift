import Foundation

/// One file or folder inside a ZIP archive. `modified`: the archive's DOS time read in the given time zone, or the
/// exact time from an NTFS / Unix extra field.
public struct ZipEntry: Equatable, Sendable {
    public var name: String
    public var size: Int64
    public var compressedSize: Int64
    public var modified: Date?
    public var isFolder: Bool
    public var isEncrypted: Bool

    public init(name: String, size: Int64, compressedSize: Int64, modified: Date?, isFolder: Bool, isEncrypted: Bool) {
        self.name = name
        self.size = size
        self.compressedSize = compressedSize
        self.modified = modified
        self.isFolder = isFolder
        self.isEncrypted = isEncrypted
    }
}

/// What `ZipPreview.list` found. When `canPreview` is false, `problem` says why in plain words.
public struct ZipListing: Equatable, Sendable {
    public var canPreview: Bool
    public var problem: String?
    public var fileSize: Int64?
    public var entries: [ZipEntry]
    public var comment: String

    static func fail(_ problem: String, size: Int64? = nil) -> ZipListing {
        ZipListing(canPreview: false, problem: problem, fileSize: size, entries: [], comment: "")
    }
}

/// Reads parts of a remote file. `read` must return exactly `count` bytes from `offset`, or throw. Throw
/// `ZipRangeRefused` when the server stops honouring ranges (sends the whole file, or the file changed).
public protocol RangedReader: Sendable {
    func read(offset: Int64, count: Int) async throws -> Data
}

/// The server answered a range request with the whole file or another part (or the file changed meanwhile).
public struct ZipRangeRefused: Error, Equatable {
    public init() {}
}

/// IDM's "preview ZIP contents" before downloading (port of the Windows `ZipPreview`): reads only the end of the
/// archive with range requests (the last ≤ 64 KB for the end record, then the central directory, at most 4 MB) and
/// lists what's inside. Handles ZIP64, archive comments and self-extracting archives (data in front). Every number in
/// the archive is untrusted: hostile archives give a "damaged" result, never a crash or a read outside the file.
public enum ZipPreview {
    public static let maxDirectoryBytes = 4 << 20
    static let eocdSize = 22
    static let zip64LocatorSize = 20
    static let zip64EocdSize = 56
    static let eocdSignature: UInt32 = 0x06054b50, zip64LocatorSignature: UInt32 = 0x07064b50
    static let zip64EocdSignature: UInt32 = 0x06064b50, centralSignature: UInt32 = 0x02014b50
    static let damaged = "This ZIP archive is damaged."

    /// Lists the archive at an http(s) link: one `Range: bytes=0-0` request for the size, then range reads near the
    /// end. Throws only for network errors and server answers like 404 (`HaulError`); "not a ZIP", "no partial
    /// downloads" etc. come back as `ZipListing.problem`. ftp:// links are read with `FTPRangedReader` (SIZE, then
    /// REST + RETR stopped early; `headers` and `session` unused). `network` gives the proxy, user agent and logins
    /// (site logins, or the link's own user:password, sent only through the challenge handler, never in the URL).
    public static func list(url: URL, headers: [String: String] = [:], session: URLSession? = nil,
                            network: NetworkConfig = .current, timeZone: TimeZone = .current) async throws -> ZipListing {
        if LinkDetection.isFTP(url) {
            let ftp = FTPRangedReader(url: url, network: network)
            defer { Task { await ftp.close() } }
            let (size, ranges) = try await ftp.open()
            return try await list(reader: ftp, size: size, acceptsRanges: ranges, timeZone: timeZone)
        }
        let reader = HTTPRangedReader(url: url, headers: headers, session: session, network: network)
        defer { reader.finish() }
        let (size, ranges) = try await reader.open()
        return try await list(reader: reader, size: size, acceptsRanges: ranges, timeZone: timeZone)
    }

    /// Lists an archive through any reader, given what the server said about the file (`size` nil = unknown).
    public static func list(reader: RangedReader, size: Int64?, acceptsRanges: Bool,
                            maxDirectoryBytes: Int = maxDirectoryBytes, timeZone: TimeZone = .current) async throws -> ZipListing {
        guard let size else { return .fail("The server doesn't say how big the file is, so its contents can't be listed before downloading.") }
        if !acceptsRanges { return .fail("The server can't send part of the file, so its contents can't be listed before downloading.", size: size) }
        do {
            return try await list(reader: reader, size: size, maxDirectoryBytes: maxDirectoryBytes, timeZone: timeZone)
        } catch is ZipRangeRefused {
            return .fail("The server stopped sending parts of the file (or the file changed), so its contents can't be listed.", size: size)
        }
    }

    /// Parses the archive of `size` bytes through `reader` (which supports ranges). Only reader errors and
    /// cancellation leave this function.
    public static func list(reader: RangedReader, size: Int64, maxDirectoryBytes: Int = maxDirectoryBytes,
                            timeZone: TimeZone = .current) async throws -> ZipListing {
        do {
            return try await parse(reader, size, maxDirectoryBytes, timeZone)
        } catch is Damage {
            return .fail(damaged, size: size)
        }
    }

    /// The unpacked size of all files: negative sizes count as 0 and the sum stops at Int64.max instead of overflowing.
    public static func unpackedSize(_ entries: [ZipEntry]) -> Int64 {
        var total: Int64 = 0
        for e in entries where !e.isFolder && e.size > 0 {
            total = e.size > Int64.max - total ? Int64.max : total + e.size
        }
        return total
    }

    /// A size for display (negative → 0).
    public static func sizeText(_ size: Int64) -> String { Format.bytes(max(0, size)) }

    // MARK: Parsing

    /// A check that was missed below: still never crash on a hostile archive.
    struct Damage: Error {}

    private static func parse(_ reader: RangedReader, _ size: Int64, _ maxDirectoryBytes: Int, _ tz: TimeZone) async throws -> ZipListing {
        if size < Int64(eocdSize) { return .fail("This is not a ZIP archive.", size: size) }
        let tailLength = Int(min(size, Int64(eocdSize + 0xFFFF + zip64LocatorSize)))
        let tailStart = size - Int64(tailLength)
        let tail = [UInt8](try await reader.read(offset: tailStart, count: tailLength))
        if tail.count != tailLength { return .fail(damaged, size: size) }

        let eocd = findEocd(tail)
        if eocd < 0 { return .fail("This is not a ZIP archive (or it is damaged).", size: size) }
        var disk = UInt32(u16(tail, eocd + 4)), directoryDisk = UInt32(u16(tail, eocd + 6))
        var total = UInt64(u16(tail, eocd + 10))
        var directorySize = UInt64(u32(tail, eocd + 12))
        // The directory's offset isn't used: it is found from the end record (works for self-extracting archives too).
        let directoryOffset = UInt64(u32(tail, eocd + 16))
        let commentLength = Int(u16(tail, eocd + 20))
        let commentStart = eocd + eocdSize
        let comment = decodeName(tail[commentStart..<commentStart + min(commentLength, tail.count - commentStart)], utf8: false)
        let eocdAbsolute = tailStart + Int64(eocd)
        var directoryEnd = eocdAbsolute

        let needs64 = total == 0xFFFF || directorySize == 0xFFFFFFFF || directoryOffset == 0xFFFFFFFF
        var locator: [UInt8]?
        if eocd >= zip64LocatorSize { locator = Array(tail[(eocd - zip64LocatorSize)..<eocd]) }
        else if eocdAbsolute >= Int64(zip64LocatorSize) {
            locator = [UInt8](try await reader.read(offset: eocdAbsolute - Int64(zip64LocatorSize), count: zip64LocatorSize))
        }
        if let locator, locator.count == zip64LocatorSize, u32(locator, 0) == zip64LocatorSignature {
            let locatorAbsolute = eocdAbsolute - Int64(zip64LocatorSize)
            // The record must end at or before the locator. Self-extracting archives: offsets can be relative to the
            // ZIP part; then the record is the one that ends right at the locator.
            let lastRecordStart = locatorAbsolute - Int64(zip64EocdSize)
            if lastRecordStart < 0 { return .fail("This ZIP64 archive is damaged.", size: size) }
            let declared = u64(locator, 8)
            var recordOffset = declared <= UInt64(lastRecordStart) ? Int64(declared) : lastRecordStart
            var record = try await slice(reader, tail, tailStart, size, recordOffset, zip64EocdSize)
            if u32(record, 0) != zip64EocdSignature && recordOffset != lastRecordStart {
                recordOffset = lastRecordStart
                record = try await slice(reader, tail, tailStart, size, recordOffset, zip64EocdSize)
            }
            if u32(record, 0) != zip64EocdSignature { return .fail("This ZIP64 archive is damaged.", size: size) }
            disk = min(u32(record, 16), UInt32(UInt16.max))
            directoryDisk = min(u32(record, 20), UInt32(UInt16.max))
            total = u64(record, 32)
            directorySize = u64(record, 40)
            directoryEnd = recordOffset
        } else if needs64 {
            return .fail("This ZIP64 archive is damaged (its end record is missing).", size: size)
        }

        if disk != 0 || directoryDisk != 0 {
            return .fail("This is one part of a split archive (.z01, .z02…); its contents can't be listed on their own.", size: size)
        }
        if directorySize > UInt64(directoryEnd) { return .fail(damaged, size: size) }
        if directorySize > UInt64(maxDirectoryBytes) {
            return .fail("This archive lists too many files to preview (\(Format.bytes(Int64(directorySize))) of file names).", size: size)
        }
        // Each entry takes at least 46 bytes, so a count the directory can't hold is a lie.
        if total > directorySize / 46 { return .fail(damaged, size: size) }
        // Data in front of the archive (self-extracting): the directory ends where the end record starts.
        let length = Int64(directorySize)
        let start = directoryEnd - length

        let directory: [UInt8] = length == 0 ? [] : try await slice(reader, tail, tailStart, size, start, Int(length))
        guard let entries = parseDirectory(directory, expected: Int64(total), timeZone: tz) else {
            return .fail("This ZIP archive is damaged (its list of files can't be read).", size: size)
        }
        return ZipListing(canPreview: true, problem: nil, fileSize: size, entries: entries, comment: comment)
    }

    /// Bytes [offset, offset+count) of the file, from the tail when possible; checked again without overflow.
    private static func slice(_ reader: RangedReader, _ tail: [UInt8], _ tailStart: Int64, _ fileSize: Int64,
                              _ offset: Int64, _ count: Int) async throws -> [UInt8] {
        if offset < 0 || count < 0 || offset > fileSize || Int64(count) > fileSize - offset { throw Damage() }
        if offset >= tailStart && offset - tailStart <= Int64(tail.count - count) {
            let at = Int(offset - tailStart)
            return Array(tail[at..<at + count])
        }
        let bytes = [UInt8](try await reader.read(offset: offset, count: count))
        if bytes.count != count { throw Damage() }
        return bytes
    }

    /// The end record nearest the end whose comment reaches exactly to the end (else the last plausible one).
    static func findEocd(_ tail: [UInt8]) -> Int {
        var loose = -1
        var i = tail.count - eocdSize
        while i >= 0 {
            defer { i -= 1 }
            if u32(tail, i) != eocdSignature { continue }
            let end = i + eocdSize + Int(u16(tail, i + 20))
            if end == tail.count { return i }
            if end <= tail.count && loose < 0 { loose = i }
        }
        return loose
    }

    static func parseDirectory(_ d: [UInt8], expected: Int64, timeZone: TimeZone) -> [ZipEntry]? {
        if expected < 0 { return nil }
        var entries: [ZipEntry] = []
        entries.reserveCapacity(Int(min(expected, Int64(min(d.count / 46, 100_000)))))
        var p = 0
        while p + 46 <= d.count && Int64(entries.count) < expected {
            if u32(d, p) != centralSignature { return entries.isEmpty ? nil : entries }
            let flags = u16(d, p + 8)
            let time = u16(d, p + 12), date = u16(d, p + 14)
            var compressed = Int64(u32(d, p + 20)), size = Int64(u32(d, p + 24))
            let nameLength = Int(u16(d, p + 28)), extraLength = Int(u16(d, p + 30)), commentLength = Int(u16(d, p + 32))
            let external = u32(d, p + 38)
            let next = p + 46 + nameLength + extraLength + commentLength
            if next > d.count { return entries.isEmpty ? nil : entries }
            var name = decodeName(d[(p + 46)..<(p + 46 + nameLength)], utf8: flags & 0x0800 != 0)
            let extra = Array(d[(p + 46 + nameLength)..<(p + 46 + nameLength + extraLength)])
            var modified = dosTime(date: date, time: time, timeZone: timeZone)

            var x = 0
            while x + 4 <= extra.count {
                let id = u16(extra, x), length = Int(u16(extra, x + 2))
                let data = Array(extra[(x + 4)..<(x + 4 + min(length, extra.count - x - 4))])
                switch id {
                case 0x0001:   // ZIP64: the 64-bit values for the fields that were 0xFFFFFFFF, in order
                    var at = 0
                    if size == 0xFFFFFFFF && at + 8 <= data.count { size = signed(u64(data, at)); at += 8 }
                    if compressed == 0xFFFFFFFF && at + 8 <= data.count { compressed = signed(u64(data, at)); at += 8 }
                    if size < 0 || compressed < 0 { return nil }
                case 0x000a where data.count >= 32 && u16(data, 4) == 1 && u16(data, 6) >= 24:   // NTFS times
                    let fileTime = signed(u64(data, 8))
                    if fileTime > 0 && fileTime < maxFileTime {
                        // 100 ns ticks since 1601-01-01 UTC.
                        modified = Date(timeIntervalSince1970: Double(fileTime) / 10_000_000 - 11_644_473_600)
                    }
                case 0x5455 where data.count >= 5 && data[0] & 1 != 0:   // Unix time
                    let seconds = Int32(bitPattern: u32(data, 1))
                    modified = Date(timeIntervalSince1970: TimeInterval(seconds))
                case 0x7075 where data.count > 5 && data[0] == 1:   // Info-ZIP Unicode path
                    name = String(decoding: data[5...], as: UTF8.self)
                default:
                    break
                }
                x += 4 + length
            }

            let folder = name.hasSuffix("/") || name.hasSuffix("\\") || (external & 0x10 != 0 && size == 0)
            entries.append(ZipEntry(name: name, size: size, compressedSize: compressed, modified: modified,
                                    isFolder: folder, isEncrypted: flags & 1 != 0))
            p = next
        }
        return entries
    }

    /// UTF-8 when flagged or when the bytes are valid UTF-8; otherwise the old DOS code page 437.
    private static func decodeName(_ bytes: ArraySlice<UInt8>, utf8: Bool) -> String {
        if utf8 { return String(decoding: bytes, as: UTF8.self) }
        if let s = String(bytes: bytes, encoding: .utf8) { return s }
        let cp437 = String.Encoding(rawValue: CFStringConvertEncodingToNSStringEncoding(CFStringEncoding(CFStringEncodings.dosLatinUS.rawValue)))
        return String(bytes: bytes, encoding: cp437) ?? String(bytes: bytes, encoding: .isoLatin1) ?? ""
    }

    private static func dosTime(date: UInt16, time: UInt16, timeZone: TimeZone) -> Date? {
        let day = Int(date & 0x1F), month = Int((date >> 5) & 0x0F), year = 1980 + Int(date >> 9)
        let second = Int(time & 0x1F) * 2, minute = Int((time >> 5) & 0x3F), hour = Int(time >> 11)
        if day == 0 || month == 0 || month > 12 || hour > 23 || minute > 59 || second > 59 { return nil }
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = timeZone
        let parts = DateComponents(year: year, month: month, day: day, hour: hour, minute: minute, second: second)
        guard parts.isValidDate(in: calendar) else { return nil }
        return calendar.date(from: parts)
    }

    /// Year 9000 as a Windows file time (100 ns ticks since 1601): impossible times are ignored.
    private static let maxFileTime: Int64 = {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = TimeZone(identifier: "UTC")!
        let year9000 = calendar.date(from: DateComponents(year: 9000, month: 1, day: 1))!
        return Int64((year9000.timeIntervalSince1970 + 11_644_473_600) * 10_000_000)
    }()

    /// A 64-bit size or time from the archive; -1 (rejected by the caller) when it doesn't fit an Int64.
    private static func signed(_ v: UInt64) -> Int64 { v > UInt64(Int64.max) ? -1 : Int64(v) }

    static func u16(_ b: [UInt8], _ at: Int) -> UInt16 { UInt16(b[at]) | UInt16(b[at + 1]) << 8 }
    static func u32(_ b: [UInt8], _ at: Int) -> UInt32 { UInt32(u16(b, at)) | UInt32(u16(b, at + 2)) << 16 }
    static func u64(_ b: [UInt8], _ at: Int) -> UInt64 { UInt64(u32(b, at)) | UInt64(u32(b, at + 4)) << 32 }
}

/// A `RangedReader` over http(s) with URLSession: each read is one `Range` request (with `If-Range` so a changed
/// file is noticed). Call `open()` first for the size and whether ranges work.
public final class HTTPRangedReader: RangedReader, @unchecked Sendable {
    public let url: URL
    private let headers: [String: String]
    private let session: URLSession
    private let ownsSession: Bool
    private let network: NetworkConfig
    private let timeout: TimeInterval
    private let lock = NSLock()
    private var finalURL: URL
    private var validator: String?

    /// `session` nil: an ephemeral session with `network`'s proxy (like `Prober`). `url` may contain user:password:
    /// requests go without it (`NetworkConfig.prepare`) and the login is given only when the server asks.
    public init(url: URL, headers: [String: String] = [:], session: URLSession? = nil, network: NetworkConfig = .current,
                timeout: TimeInterval = 30) {
        self.url = url
        self.headers = headers
        self.network = network
        self.timeout = timeout
        self.finalURL = LinkCredentials.withoutUserInfo(url)
        if let session {
            self.session = session
            ownsSession = false
        } else {
            let config = URLSessionConfiguration.ephemeral
            config.timeoutIntervalForRequest = timeout
            config.urlCache = nil
            network.apply(to: config, for: url)
            self.session = URLSession(configuration: config)
            ownsSession = true
        }
    }

    /// Lets go of the session it made (call when done reading).
    public func finish() {
        if ownsSession { session.finishTasksAndInvalidate() }
    }

    /// Asks for the first byte: returns the total size (nil when unknown) and whether the server sends parts.
    /// Throws `HaulError.badStatus` for answers like 404 and `HaulError.network` when the server can't be reached.
    public func open() async throws -> (size: Int64?, acceptsRanges: Bool) {
        let (_, response) = try await send(offset: 0, count: 1, url: url, ifRange: nil)
        let status = response.statusCode
        let target = response.url ?? url
        let etag = response.value(forHTTPHeaderField: "ETag")
        let lastModified = response.value(forHTTPHeaderField: "Last-Modified")
        remember(target, validator: (etag.flatMap { $0.hasPrefix("W/") ? nil : $0 }) ?? lastModified)
        switch status {
        case 206:
            let total = response.value(forHTTPHeaderField: "Content-Range")?.split(separator: "/").last.flatMap { Int64($0) }
            return (total, total != nil)
        case 200:
            return (response.expectedContentLength >= 0 ? response.expectedContentLength : nil, false)
        case 416:
            return (0, false)
        default:
            throw HaulError.badStatus(status)
        }
    }

    public func read(offset: Int64, count: Int) async throws -> Data {
        let (target, ifRange) = current()
        let (data, response) = try await send(offset: offset, count: count, url: target, ifRange: ifRange)
        if response.statusCode == 200 { throw ZipRangeRefused() }
        if response.statusCode != 206 { throw HaulError.badStatus(response.statusCode) }
        let range = response.value(forHTTPHeaderField: "Content-Range") ?? ""
        let start = range.split(separator: " ").last?.split(separator: "-").first.flatMap { Int64($0) }
        if start != offset { throw ZipRangeRefused() }
        if data.count < count { throw HaulError.prematureEnd }
        return data.prefix(count)
    }

    private func remember(_ url: URL, validator: String?) {
        lock.lock()
        defer { lock.unlock() }
        finalURL = url
        self.validator = validator
    }

    private func current() -> (URL, String?) {
        lock.lock()
        defer { lock.unlock() }
        return (finalURL, validator)
    }

    private func send(offset: Int64, count: Int, url: URL, ifRange: String?) async throws -> (Data, HTTPURLResponse) {
        var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: timeout)
        for (k, v) in headers { request.setValue(v, forHTTPHeaderField: k) }
        request.setValue("bytes=\(offset)-\(offset + Int64(count) - 1)", forHTTPHeaderField: "Range")
        request.setValue("identity", forHTTPHeaderField: "Accept-Encoding")
        if let ifRange { request.setValue(ifRange, forHTTPHeaderField: "If-Range") }
        network.prepare(&request)
        do {
            // Streamed, so a server that ignores the range doesn't send us the whole file.
            let delegate = NetworkAuthDelegate(network: network, link: self.url)
            let (bytes, response): (URLSession.AsyncBytes, URLResponse)
            do {
                (bytes, response) = try await session.bytes(for: request, delegate: delegate)
            } catch {
                // Each read asks by itself, so a server that hangs up on browsers costs one extra request per read.
                guard let again = NetworkConfig.underOwnName(request, after: error, headers: headers) else { throw error }
                (bytes, response) = try await session.bytes(for: again, delegate: delegate)
            }
            guard let http = response as? HTTPURLResponse else { throw HaulError.notHTTP }
            var data = Data()
            if http.statusCode == 206 {
                data.reserveCapacity(count)
                for try await byte in bytes {
                    data.append(byte)
                    if data.count >= count { break }
                }
            }
            bytes.task.cancel()
            return (data, http)
        } catch let e as HaulError {
            throw e
        } catch is CancellationError {
            throw CancellationError()
        } catch {
            throw HaulError.network(error.localizedDescription)
        }
    }
}

/// A `RangedReader` over FTP: one logged-in control connection (the link's login, a saved site login, or anonymous),
/// SIZE for the size, and per read `REST offset` + `RETR`, stopped once `count` bytes arrived. Reads run one at a
/// time. Call `open()` first and `close()` when done. Errors come back as the engine's (`HaulError`, or a permanent
/// `FTPError`).
public actor FTPRangedReader: RangedReader {
    public let url: URL
    private let network: NetworkConfig
    private let timeout: TimeInterval
    private var session: FTPSession?
    private var path = ""

    public init(url: URL, network: NetworkConfig = .current, timeout: TimeInterval = 30) {
        self.url = url
        self.network = network
        self.timeout = timeout
    }

    /// Logs in and asks for the size and whether the server can start in the middle (REST).
    public func open() async throws -> (size: Int64?, acceptsRanges: Bool) {
        do {
            path = try FTPParse.path(of: url)
            let s = try await connected()
            let size = try await s.size(path)
            let restart = (size ?? 0) > 1 ? try await s.supportsRestart() : false
            return (size, restart)
        } catch {
            throw FTPProber.engineError(error)
        }
    }

    public func read(offset: Int64, count: Int) async throws -> Data {
        guard count > 0 else { return Data() }
        do {
            let s = try await connected()
            let stream = try await s.retrieve(path, offset: offset)
            var data = Data()
            data.reserveCapacity(count)
            while data.count < count {
                let chunk = try await stream.receive(max: min(256 * 1024, count - data.count), timeout: timeout)
                if chunk.isEmpty { break }
                data.append(chunk)
            }
            if data.count < count {
                try await s.finishTransfer()
                throw HaulError.prematureEnd
            }
            await s.abortTransfer()
            return data
        } catch let e as HaulError {
            throw e
        } catch {
            session?.close()
            session = nil
            throw FTPProber.engineError(error)
        }
    }

    public func close() async {
        await session?.quit()
        session = nil
    }

    /// The open session, or a new one when there is none or the last one broke.
    private func connected() async throws -> FTPSession {
        if let s = session, !s.broken { return s }
        session?.close()
        let s = try await FTPSession.open(url: url, network: network, link: url, timeout: timeout)
        session = s
        return s
    }
}
