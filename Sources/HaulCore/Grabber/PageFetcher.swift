import Foundation

/// One request the site grabber makes: a page (GET), a size check (HEAD, or GET with `Range: bytes=0-0`) or
/// robots.txt. Headers hold Referer, Cookie, User-Agent, Accept and Range as needed.
public struct GrabberRequest: Sendable {
    public enum Method: String, Sendable { case get = "GET", head = "HEAD" }
    public var url: URL
    public var method: Method
    public var headers: [String: String]
    /// Read at most this many bytes of the body (the rest is dropped).
    public var maxBytes: Int

    public init(url: URL, method: Method = .get, headers: [String: String] = [:], maxBytes: Int = 4 * 1024 * 1024) {
        self.url = url
        self.method = method
        self.headers = headers
        self.maxBytes = maxBytes
    }
}

/// What the server answered (redirects already followed).
public struct GrabberResponse: Sendable {
    public var status: Int
    /// Reason phrase for messages ("Not Found").
    public var reason: String
    /// Header names in lower case.
    public var headers: [String: String]
    /// The address after redirects.
    public var finalURL: URL
    /// The body, at most `maxBytes` of it (empty for HEAD).
    public var body: Data

    public init(status: Int, reason: String? = nil, headers: [String: String] = [:], finalURL: URL, body: Data = Data()) {
        self.status = status
        self.reason = reason ?? HTTPURLResponse.localizedString(forStatusCode: status).capitalized
        var lower: [String: String] = [:]
        for (k, v) in headers { lower[k.lowercased()] = v }
        self.headers = lower
        self.finalURL = finalURL
        self.body = body
    }

    /// "text/html" from "text/HTML; charset=utf-8" (lower case), or nil.
    public var mimeType: String? {
        guard let t = headers["content-type"]?.split(separator: ";").first?.trimmingCharacters(in: .whitespaces), !t.isEmpty else { return nil }
        return t.lowercased()
    }

    /// The charset parameter of Content-Type, if any.
    public var charset: String? {
        guard let t = headers["content-type"] else { return nil }
        for part in t.split(separator: ";").dropFirst() {
            let kv = part.split(separator: "=", maxSplits: 1).map { $0.trimmingCharacters(in: .whitespaces) }
            if kv.count == 2, kv[0].lowercased() == "charset" { return kv[1].trimmingCharacters(in: CharacterSet(charactersIn: "\"'")) }
        }
        return nil
    }

    public var contentLength: Int64? { headers["content-length"].flatMap { Int64($0.trimmingCharacters(in: .whitespaces)) }.flatMap { $0 >= 0 ? $0 : nil } }

    /// The total from "Content-Range: bytes 0-0/1234" (nil for "*").
    public var contentRangeTotal: Int64? {
        guard let r = headers["content-range"], let slash = r.lastIndex(of: "/") else { return nil }
        return Int64(r[r.index(after: slash)...].trimmingCharacters(in: .whitespaces))
    }

    /// The file name from Content-Disposition (filename* first), or nil.
    public var dispositionFilename: String? { GrabberResponse.dispositionFilename(headers["content-disposition"]) }

    /// Port of the Windows `Prober.DispositionFilename` fallback parser.
    public static func dispositionFilename(_ header: String?) -> String? {
        guard let header else { return nil }
        let range = NSRange(header.startIndex..., in: header)
        if let star = try? NSRegularExpression(pattern: #"filename\*\s*=\s*[^']*'[^']*'([^;]+)"#, options: .caseInsensitive),
           let m = star.firstMatch(in: header, range: range), let r = Range(m.range(at: 1), in: header) {
            return WebLink.unescape(String(header[r])).trimmingCharacters(in: .whitespaces).trimmingCharacters(in: CharacterSet(charactersIn: "\""))
        }
        if let plain = try? NSRegularExpression(pattern: #"filename\s*=\s*("[^"]*"|[^;]+)"#, options: .caseInsensitive),
           let m = plain.firstMatch(in: header, range: range), let r = Range(m.range(at: 1), in: header) {
            return String(header[r]).trimmingCharacters(in: .whitespaces).trimmingCharacters(in: CharacterSet(charactersIn: "\""))
        }
        return nil
    }
}

/// How the site grabber reaches the web. It needs the bodies of pages and robots.txt only (text, HTML, XML or no
/// Content-Type); a fetcher may leave other bodies empty. `URLSessionPageFetcher` is the real one; tests use an in-memory site.
/// Throw for network failures (the message is shown in the grab's notes); HTTP errors are normal responses.
public protocol PageFetcher: Sendable {
    func fetch(_ request: GrabberRequest) async throws -> GrabberResponse
}

/// The real fetcher: an ephemeral URLSession (system proxy, no cookie jar or cache; the grabber sends its own
/// Cookie header), redirects followed, but Cookie and Authorization are dropped when a redirect leaves the
/// original scheme+host+port. Bodies are read only up to `maxBytes`.
public final class URLSessionPageFetcher: PageFetcher, @unchecked Sendable {
    private let session: URLSession
    private let timeout: TimeInterval

    /// `configure` can apply proxy settings (e.g. `NetworkConfig.apply(to:for:)`).
    public init(timeout: TimeInterval = 30, configure: ((URLSessionConfiguration) -> Void)? = nil) {
        let config = URLSessionConfiguration.ephemeral
        config.httpShouldSetCookies = false
        config.httpCookieAcceptPolicy = .never
        config.httpCookieStorage = nil
        config.urlCache = nil
        config.requestCachePolicy = .reloadIgnoringLocalCacheData
        config.timeoutIntervalForRequest = timeout
        configure?(config)
        session = URLSession(configuration: config)
        self.timeout = timeout
    }

    deinit { session.invalidateAndCancel() }

    public func fetch(_ request: GrabberRequest) async throws -> GrabberResponse {
        var r = URLRequest(url: request.url, timeoutInterval: timeout)
        r.httpMethod = request.method.rawValue
        for (k, v) in request.headers { r.setValue(v, forHTTPHeaderField: k) }
        if request.method == .head || request.headers.keys.contains(where: { $0.lowercased() == "range" }) {
            r.setValue("identity", forHTTPHeaderField: "Accept-Encoding")
        }
        let delegate = RedirectGuard()
        let (bytes, response) = try await session.bytes(for: r, delegate: delegate)
        defer { bytes.task.cancel() }
        guard let http = response as? HTTPURLResponse else { throw URLError(.badServerResponse) }
        var body = Data()
        // The grabber reads only pages and robots.txt; a file's body (download.php → a zip) is not needed.
        let type = (http.value(forHTTPHeaderField: "Content-Type") ?? "").lowercased()
        let textual = type.isEmpty || type.hasPrefix("text/") || type.contains("html") || type.contains("xml")
        if request.method == .get && request.maxBytes > 0 && textual {
            body.reserveCapacity(min(request.maxBytes, 256 * 1024))
            for try await byte in bytes {
                body.append(byte)
                if body.count >= request.maxBytes { break }
            }
        }
        var headers: [String: String] = [:]
        for (k, v) in http.allHeaderFields {
            if let k = k as? String { headers[k] = "\(v)" }
        }
        return GrabberResponse(status: http.statusCode, headers: headers, finalURL: http.url ?? request.url, body: body)
    }

    /// Drops credentials when a redirect goes to another origin.
    private final class RedirectGuard: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
            var next = request
            if let from = task.originalRequest?.url, let to = request.url, SiteGrabber.origin(from) != SiteGrabber.origin(to) {
                next.setValue(nil, forHTTPHeaderField: "Cookie")
                next.setValue(nil, forHTTPHeaderField: "Authorization")
            }
            completionHandler(next)
        }
    }
}
