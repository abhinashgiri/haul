import Foundation

public enum Prober {
    private static let maxBusyRetries = 3

    /// Asks the server for the first byte only, which tells us the size, whether ranges work,
    /// the validators (ETag / Last-Modified), the final URL after redirects and the file name.
    /// FTP links (ftp://) are probed with SIZE/MDTM/REST instead. `network` gives the proxy, site logins and
    /// user agent.
    public static func probe(url: URL, headers: [String: String] = [:], timeout: TimeInterval = 30,
                             network: NetworkConfig = .current) async throws -> RemoteInfo {
        guard let scheme = url.scheme?.lowercased() else { throw HaulError.notHTTP }
        if scheme == "ftp" || scheme == "ftps" {
            return try await FTPProber.probe(url: url, network: network, timeout: timeout)
        }
        guard scheme == "http" || scheme == "https" else { throw HaulError.notHTTP }
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = timeout
        config.urlCache = nil
        network.apply(to: config, for: url)
        let session = URLSession(configuration: config)
        defer { session.finishTasksAndInvalidate() }

        var request = URLRequest(url: url)
        for (key, value) in headers { request.setValue(value, forHTTPHeaderField: key) }
        network.prepare(&request)
        request.setValue("bytes=0-0", forHTTPHeaderField: "Range")
        request.setValue("identity", forHTTPHeaderField: "Accept-Encoding")

        let delegate = NetworkAuthDelegate(network: network, link: url)
        var ownName: String?
        var http: HTTPURLResponse
        var tries = 0
        var waited = 0.0
        while true {
            let (bytes, response): (URLSession.AsyncBytes, URLResponse)
            do {
                (bytes, response) = try await session.bytes(for: request, delegate: delegate)
            } catch {
                if ownName == nil, let again = NetworkConfig.underOwnName(request, after: error, headers: headers) {
                    ownName = NetworkConfig.defaultUserAgent
                    request = again
                    continue
                }
                throw HaulError.network(error.localizedDescription)
            }
            bytes.task.cancel()
            guard let answer = response as? HTTPURLResponse else { throw HaulError.notHTTP }
            http = answer

            // The server is busy or saw too many requests: wait as long as it says (else 1, 2, 4 s) and ask again, as
            // long as all waiting together stays within the timeout. Someone may be looking at a dialog.
            guard http.statusCode == 429 || http.statusCode == 503, tries < maxBusyRetries else { break }
            let asked = RetryAfter.seconds(http.value(forHTTPHeaderField: "Retry-After")) ?? 0
            let wait = asked > 0 ? asked : pow(2, Double(tries))
            guard waited + wait <= timeout else { break }
            do { try await Task.sleep(nanoseconds: UInt64(wait * 1e9)) } catch { break }
            tries += 1
            waited += wait
        }
        let header = { (name: String) in http.value(forHTTPHeaderField: name) }

        var size: Int64?
        var acceptsRanges = false
        switch http.statusCode {
        case 206:
            acceptsRanges = true
            if let range = header("Content-Range"), let total = parseContentRangeTotal(range) {
                size = total
            } else {
                acceptsRanges = false
            }
        case 200..<300:
            size = http.expectedContentLength >= 0 ? http.expectedContentLength : nil
        case 416:
            // Range not satisfiable on byte 0: the file is empty.
            size = 0
        default:
            throw HaulError.badStatus(http.statusCode)
        }

        // Trust the server's suggested name only when it sent Content-Disposition; otherwise
        // Foundation invents extensions like ".txt" from the content type.
        let finalURL = http.url ?? url
        var name = header("Content-Disposition") != nil ? (http.suggestedFilename ?? "") : ""
        if name.isEmpty || name == "Unknown" { name = finalURL.lastPathComponent }
        if name.isEmpty || name == "/" { name = url.lastPathComponent }
        if name.isEmpty || name == "/" { name = "download" }

        return RemoteInfo(
            originalURL: url,
            finalURL: finalURL,
            size: size,
            acceptsRanges: acceptsRanges,
            etag: header("ETag"),
            lastModified: header("Last-Modified"),
            suggestedFilename: sanitizeFilename(name),
            mimeType: http.mimeType,
            userAgent: ownName
        )
    }

    /// "bytes 0-0/12345" -> 12345. Returns nil for "bytes 0-0/*".
    static func parseContentRangeTotal(_ value: String) -> Int64? {
        guard let slash = value.lastIndex(of: "/") else { return nil }
        return Int64(value[value.index(after: slash)...].trimmingCharacters(in: .whitespaces))
    }

    /// "bytes 1000-1999/12345" -> 1000.
    static func parseContentRangeStart(_ value: String) -> Int64? {
        let trimmed = value.trimmingCharacters(in: .whitespaces)
        guard let space = trimmed.firstIndex(of: " "), let dash = trimmed.firstIndex(of: "-") else { return nil }
        return Int64(trimmed[trimmed.index(after: space)..<dash])
    }

    public static func sanitizeFilename(_ name: String) -> String {
        let bad = CharacterSet(charactersIn: "/:\\\0")
        var cleaned = name.components(separatedBy: bad).joined(separator: "_")
        cleaned = cleaned.trimmingCharacters(in: .whitespacesAndNewlines)
        while cleaned.hasPrefix(".") { cleaned.removeFirst() }
        return cleaned.isEmpty ? "download" : String(cleaned.prefix(240))
    }
}
