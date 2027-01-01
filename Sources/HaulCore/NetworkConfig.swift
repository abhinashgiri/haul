import Foundation
import CFNetwork

/// How Haul reaches the internet: proxy, site logins and user agent. Ported from the Windows engine
/// (`windows/src/Haul.Core/App/NetworkSettings.cs`, `Net/NetworkConfig.cs`).
///
/// A plain value: the app stores it (it is `Codable`; **no passwords are in it**) and passes it to every
/// `SegmentedDownload.Options.network`, `Prober.probe(network:)`, `MediaDownload.network`,
/// `MediaDownload.fetchInfo(network:)`. Parameters default to `NetworkConfig.current`, so an app may also set that
/// once at start and after every change in Settings.
///
/// Passwords live in the macOS Keychain (`Keychain`, service "Haul"):
/// - a site login's password under account `SiteLogin.normalize(site)` (e.g. "example.com/private"),
/// - the proxy password under account `NetworkConfig.proxyAccount` ("@proxy").
/// `secrets` decides where they are read from (default: the Keychain; the CLI and tests use `MemorySecrets`).
public struct NetworkConfig: Codable, Sendable, Equatable {
    public enum ProxyMode: String, Codable, Sendable, CaseIterable {
        /// macOS' proxy settings (System Settings › Network), like Safari. The default.
        case system
        /// Connect directly even if macOS has a proxy set.
        case none
        /// The proxy given in `proxyHost`/`proxyPort`.
        case manual
    }

    public enum ProxyKind: String, Codable, Sendable, CaseIterable {
        /// An HTTP proxy (plain requests for http://, CONNECT tunnels for https:// and FTP).
        case http
        case socks5
    }

    public var proxyMode: ProxyMode = .system
    public var proxyKind: ProxyKind = .http
    /// Name or IP address only (no scheme, no spaces).
    public var proxyHost = ""
    public var proxyPort = 8080
    /// Empty = the proxy needs no login. Its password is in the Keychain under `NetworkConfig.proxyAccount`.
    public var proxyUsername = ""
    /// Hosts reached without the manual proxy: "example.com" (and its subdomains), "*.corp", "10.*",
    /// "host:8080" (that port only) and "<local>" (names without a dot, localhost, 127.x, ::1).
    public var bypass: [String] = ["<local>"]
    /// Saved site logins (user names only; passwords in the Keychain).
    public var logins: [SiteLogin] = []
    /// User-Agent sent when a request doesn't carry its own (downloads, probes, yt-dlp). Empty = the default.
    public var userAgent = ""
    /// IDM's "ignore the file's modification time when resuming": resume checks only a strong ETag and the size.
    public var ignoreModifiedTimeOnResume = false

    /// Where passwords are read from. Not saved, not compared.
    public var secrets: any SecretStore = KeychainSecrets()

    /// Keychain account of the proxy password ("@" can't appear in a site key, so it never clashes).
    public static let proxyAccount = "@proxy"

    public init() {}

    // MARK: Shared default

    private static let lock = NSLock()
    nonisolated(unsafe) private static var _current = NetworkConfig()
    /// The default for every `network:` parameter. Set it at start and whenever the settings change;
    /// running downloads keep the config they started with.
    public static var current: NetworkConfig {
        get { lock.lock(); defer { lock.unlock() }; return _current }
        set { lock.lock(); _current = newValue; lock.unlock() }
    }

    // MARK: Codable / Equatable without `secrets`

    enum CodingKeys: String, CodingKey {
        case proxyMode, proxyKind, proxyHost, proxyPort, proxyUsername, bypass, logins, userAgent, ignoreModifiedTimeOnResume
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let d = NetworkConfig()
        proxyMode = (try? c.decodeIfPresent(ProxyMode.self, forKey: .proxyMode)) ?? d.proxyMode
        proxyKind = (try? c.decodeIfPresent(ProxyKind.self, forKey: .proxyKind)) ?? d.proxyKind
        proxyHost = try c.decodeIfPresent(String.self, forKey: .proxyHost) ?? d.proxyHost
        proxyPort = try c.decodeIfPresent(Int.self, forKey: .proxyPort) ?? d.proxyPort
        proxyUsername = try c.decodeIfPresent(String.self, forKey: .proxyUsername) ?? d.proxyUsername
        bypass = try c.decodeIfPresent([String].self, forKey: .bypass) ?? d.bypass
        logins = try c.decodeIfPresent([SiteLogin].self, forKey: .logins) ?? d.logins
        userAgent = try c.decodeIfPresent(String.self, forKey: .userAgent) ?? d.userAgent
        ignoreModifiedTimeOnResume = try c.decodeIfPresent(Bool.self, forKey: .ignoreModifiedTimeOnResume) ?? false
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(proxyMode, forKey: .proxyMode)
        try c.encode(proxyKind, forKey: .proxyKind)
        try c.encode(proxyHost, forKey: .proxyHost)
        try c.encode(proxyPort, forKey: .proxyPort)
        try c.encode(proxyUsername, forKey: .proxyUsername)
        try c.encode(bypass, forKey: .bypass)
        try c.encode(logins, forKey: .logins)
        try c.encode(userAgent, forKey: .userAgent)
        try c.encode(ignoreModifiedTimeOnResume, forKey: .ignoreModifiedTimeOnResume)
    }

    public static func == (a: NetworkConfig, b: NetworkConfig) -> Bool {
        a.proxyMode == b.proxyMode && a.proxyKind == b.proxyKind && a.proxyHost == b.proxyHost
            && a.proxyPort == b.proxyPort && a.proxyUsername == b.proxyUsername && a.bypass == b.bypass
            && a.logins == b.logins && a.userAgent == b.userAgent
            && a.ignoreModifiedTimeOnResume == b.ignoreModifiedTimeOnResume
    }

    // MARK: Validation

    /// A message for the user if the manual proxy can't work, else nil.
    public func validateProxy() -> String? {
        guard proxyMode == .manual else { return nil }
        let host = proxyHost.trimmingCharacters(in: .whitespaces)
        if host.isEmpty { return "Enter the proxy server's address, or choose another proxy option." }
        if host.contains("://") || host.contains(where: \.isWhitespace) {
            return "Enter only the proxy server's name or IP address (without http:// or spaces)."
        }
        if !(1...65535).contains(proxyPort) { return "The proxy port must be a number from 1 to 65535." }
        return nil
    }

    /// A message if the user agent can't be sent, else nil.
    public func validateUserAgent() -> String? {
        userAgent.unicodeScalars.contains { CharacterSet.controlCharacters.contains($0) }
            ? "The user agent must be a single line of text." : nil
    }

    /// Both checks; nil when everything is usable.
    public func validate() -> String? { validateProxy() ?? validateUserAgent() }

    /// Manual mode with usable settings (an unusable manual proxy falls back to the system settings).
    var isManual: Bool { proxyMode == .manual && validateProxy() == nil }

    var trimmedProxyHost: String {
        proxyHost.trimmingCharacters(in: .whitespaces).trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
    }

    /// What Haul calls itself when neither the request nor the settings say otherwise: "Haul/0.2.1". Not CFNetwork's own
    /// ("Haul/1 CFNetwork/… Darwin/…"): some servers hang up on that one.
    public static let defaultUserAgent = "Haul/" + version

    /// The app's version, also for the command-line tool inside the app (`Contents/Helpers/haul`).
    static let version: String = {
        let key = "CFBundleShortVersionString"
        if Bundle.main.bundleIdentifier?.hasPrefix("app.haul.") == true,
           let own = Bundle.main.object(forInfoDictionaryKey: key) as? String { return own }
        if let exe = Bundle.main.executableURL?.resolvingSymlinksInPath() {
            let plist = exe.deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("Info.plist")
            if let info = NSDictionary(contentsOf: plist), (info["CFBundleIdentifier"] as? String)?.hasPrefix("app.haul.") == true,
               let app = info[key] as? String { return app }
        }
        return "dev"
    }()

    /// The user agent from the settings, or nil when there is none (then `defaultUserAgent` is sent).
    public var effectiveUserAgent: String? {
        let ua = userAgent.trimmingCharacters(in: .whitespaces)
        return ua.isEmpty || validateUserAgent() != nil ? nil : ua
    }

    // MARK: Proxy

    /// True when connections to `url` skip the manual proxy.
    public func isBypassed(_ url: URL) -> Bool { BypassList(bypass).matches(url) }

    var proxyPassword: String? {
        proxyUsername.isEmpty ? nil : secrets.password(account: Self.proxyAccount)
    }

    /// The value for `URLSessionConfiguration.connectionProxyDictionary` for connections to `url`:
    /// nil = leave the default (macOS' proxy settings), `[:]` = direct, else the manual proxy.
    /// Entries of the bypass list are also put in the exceptions list (for redirects to other hosts);
    /// entries with a port can only be honoured for `url` itself.
    public func proxyDictionary(for url: URL?) -> [AnyHashable: Any]? {
        switch proxyMode {
        case .system: return nil
        case .none: return [:]
        case .manual:
            guard isManual else { return nil }
            if let url, isBypassed(url) { return [:] }
            let host = trimmedProxyHost
            var dict: [AnyHashable: Any] = [:]
            switch proxyKind {
            case .http:
                dict[kCFNetworkProxiesHTTPEnable as String] = 1
                dict[kCFNetworkProxiesHTTPProxy as String] = host
                dict[kCFNetworkProxiesHTTPPort as String] = proxyPort
                dict[kCFNetworkProxiesHTTPSEnable as String] = 1
                dict[kCFNetworkProxiesHTTPSProxy as String] = host
                dict[kCFNetworkProxiesHTTPSPort as String] = proxyPort
            case .socks5:
                dict[kCFNetworkProxiesSOCKSEnable as String] = 1
                dict[kCFNetworkProxiesSOCKSProxy as String] = host
                dict[kCFNetworkProxiesSOCKSPort as String] = proxyPort
                dict[kCFStreamPropertySOCKSVersion as String] = kCFStreamSocketSOCKSVersion5 as String
                if !proxyUsername.isEmpty {
                    dict[kCFStreamPropertySOCKSUser as String] = proxyUsername
                    dict[kCFStreamPropertySOCKSPassword as String] = proxyPassword ?? ""
                }
            }
            let list = BypassList(bypass)
            if !list.exceptions.isEmpty { dict[kCFNetworkProxiesExceptionsList as String] = list.exceptions }
            if list.local { dict[kCFNetworkProxiesExcludeSimpleHostnames as String] = 1 }
            return dict
        }
    }

    /// Applies proxy and timeouts' neighbours to a session configuration for connections to `url`.
    public func apply(to configuration: URLSessionConfiguration, for url: URL?) {
        if let dict = proxyDictionary(for: url) { configuration.connectionProxyDictionary = dict }
    }

    /// The `Proxy-Authorization` value for a plain http:// request through the manual HTTP proxy, or nil.
    /// CFNetwork answers the proxy's 407 with a challenge only for CONNECT tunnels (https://); for proxied
    /// http:// requests it returns the 407, so the login has to go with the request.
    func proxyAuthorization(for url: URL?) -> String? {
        guard isManual, proxyKind == .http, !proxyUsername.isEmpty, let url,
              url.scheme?.lowercased() == "http", !isBypassed(url) else { return nil }
        return "Basic " + Data("\(proxyUsername):\(proxyPassword ?? "")".utf8).base64EncodedString()
    }

    /// Adds what every request gets: the user agent (unless the request has its own) and, for http:// through a
    /// manual HTTP proxy with a login, `Proxy-Authorization`. Call again for each redirect (`redirected`).
    /// A user:password in the URL is removed: CFNetwork would send it still percent-encoded; the challenge
    /// handler (`answer`) sends it decoded, and only to the link's own origin.
    public func prepare(_ request: inout URLRequest) {
        if let url = request.url, url.user != nil || url.password != nil {
            request.url = LinkCredentials.withoutUserInfo(url)
        }
        if request.value(forHTTPHeaderField: "User-Agent") == nil {
            request.setValue(effectiveUserAgent ?? Self.defaultUserAgent, forHTTPHeaderField: "User-Agent")
        }
        request.setValue(proxyAuthorization(for: request.url), forHTTPHeaderField: "Proxy-Authorization")
    }

    /// Some servers hang up on anything that calls itself a browser but answer download programs. The same request
    /// under Haul's own name, when `error` is such a hang-up and the browser's user agent came with the link; else nil.
    static func underOwnName(_ request: URLRequest, after error: Error, headers: [String: String]) -> URLRequest? {
        guard (error as? URLError)?.code == .networkConnectionLost,
              headers.keys.contains(where: { $0.caseInsensitiveCompare("User-Agent") == .orderedSame }),
              request.value(forHTTPHeaderField: "User-Agent") != defaultUserAgent else { return nil }
        var again = request
        again.setValue(defaultUserAgent, forHTTPHeaderField: "User-Agent")
        return again
    }

    /// The request a redirect leads to, with the proxy login only where it goes to the proxy.
    func redirected(_ request: URLRequest) -> URLRequest {
        var next = request
        next.setValue(proxyAuthorization(for: next.url), forHTTPHeaderField: "Proxy-Authorization")
        return next
    }

    /// Where an FTP connection to `url` must tunnel through, or nil (direct). System mode is direct for FTP.
    func ftpRoute(for url: URL) -> ProxyRoute? {
        guard isManual, !isBypassed(url) else { return nil }
        return ProxyRoute(kind: proxyKind, host: trimmedProxyHost, port: proxyPort,
                          username: proxyUsername.isEmpty ? nil : proxyUsername,
                          password: proxyUsername.isEmpty ? nil : (proxyPassword ?? ""))
    }

    /// Extra yt-dlp arguments: none for system (yt-dlp reads macOS' settings), `--proxy ""` for none,
    /// `--proxy scheme://[user:pass@]host:port` for manual, plus `--user-agent` when set.
    /// The result can contain the proxy password: never log it.
    public func ytdlpArguments() -> [String] {
        var args: [String] = []
        switch proxyMode {
        case .system: break
        case .none: args += ["--proxy", ""]
        case .manual:
            if isManual {
                var login = ""
                if !proxyUsername.isEmpty {
                    let pass = proxyPassword ?? ""
                    login = Self.escape(proxyUsername) + (pass.isEmpty ? "" : ":" + Self.escape(pass)) + "@"
                }
                var host = trimmedProxyHost
                if host.contains(":") { host = "[\(host)]" }
                let scheme = proxyKind == .socks5 ? "socks5" : "http"
                args += ["--proxy", "\(scheme)://\(login)\(host):\(proxyPort)"]
            }
        }
        if let ua = effectiveUserAgent { args += ["--user-agent", ua] }
        return args
    }

    static func escape(_ s: String) -> String {
        s.addingPercentEncoding(withAllowedCharacters: .alphanumerics.union(CharacterSet(charactersIn: "-._~"))) ?? s
    }

    // MARK: Logins

    /// The saved login for `url`, but over http:// or ftp:// only if the entry allows unencrypted connections.
    public func savedLogin(for url: URL) -> SiteLogin? {
        guard let login = SiteLogin.find(in: logins, for: url) else { return nil }
        return Self.isEncrypted(url) || login.allowUnencrypted ? login : nil
    }

    static func isEncrypted(_ url: URL) -> Bool {
        let scheme = url.scheme?.lowercased()
        return scheme == "https" || scheme == "ftps"
    }

    /// The login for `url`: the user name and password in the link itself (only on that link's own origin,
    /// `link`), else a saved site login, else nil.
    public func credential(for url: URL, link: URL? = nil) -> Credential? {
        let source = link ?? url
        if let user = source.user(percentEncoded: false), !user.isEmpty, Self.sameOrigin(source, url) {
            if let pass = source.password(percentEncoded: false) { return Credential(user: user, password: pass) }
            // "ftp://user@host" with a saved password for the same user and site.
            if let saved = savedLogin(for: url), saved.username == user {
                return Credential(user: user, password: secrets.password(account: saved.account) ?? "")
            }
            return Credential(user: user, password: "")
        }
        guard let saved = savedLogin(for: url), !saved.username.isEmpty else { return nil }
        return Credential(user: saved.username, password: secrets.password(account: saved.account) ?? "")
    }

    static func sameOrigin(_ a: URL, _ b: URL) -> Bool {
        a.scheme?.lowercased() == b.scheme?.lowercased() && a.host?.lowercased() == b.host?.lowercased()
            && effectivePort(a) == effectivePort(b)
    }

    static func effectivePort(_ url: URL) -> Int {
        if let port = url.port { return port }
        switch url.scheme?.lowercased() {
        case "https": return 443
        case "ftp": return 21
        case "ftps": return 990
        default: return 80
        }
    }

    /// Answers an authentication challenge of a task: proxy logins for the manual proxy, Basic/Digest
    /// logins for the site (per request URL, so a redirect to another site never gets them).
    /// `link` is the download's own link (its user:password is used on its origin only).
    func answer(_ challenge: URLAuthenticationChallenge, task: URLSessionTask?, link: URL?)
        -> (URLSession.AuthChallengeDisposition, URLCredential?) {
        let space = challenge.protectionSpace
        if space.isProxy() {
            guard isManual, !proxyUsername.isEmpty, challenge.previousFailureCount == 0 else {
                return (.performDefaultHandling, nil)
            }
            return (.useCredential, URLCredential(user: proxyUsername, password: proxyPassword ?? "", persistence: .forSession))
        }
        let method = space.authenticationMethod
        guard method == NSURLAuthenticationMethodHTTPBasic || method == NSURLAuthenticationMethodHTTPDigest
                || method == NSURLAuthenticationMethodDefault else {
            return (.performDefaultHandling, nil)
        }
        guard challenge.previousFailureCount == 0,
              let url = task?.currentRequest?.url ?? task?.originalRequest?.url,
              let login = credential(for: url, link: link) else {
            // No login, or it was refused: let the 401 through so the download reports it.
            return (.rejectProtectionSpace, nil)
        }
        return (.useCredential, URLCredential(user: login.user, password: login.password, persistence: .forSession))
    }
}

/// A user name and password.
public struct Credential: Sendable, Equatable {
    public var user: String
    public var password: String
    public init(user: String, password: String) {
        self.user = user
        self.password = password
    }
}

/// A user name for one site. The password is never in here: it is in the Keychain under `account`.
public struct SiteLogin: Codable, Sendable, Equatable, Hashable {
    /// "host", "host:port", "host[:port]/path/prefix", or "*.host" for all its subdomains (also the host itself).
    /// Case-insensitive host; the path prefix is case-sensitive.
    public var site: String
    public var username: String
    /// Also send this login over unencrypted http:// and ftp:// (anyone on the way could read it). Default off:
    /// then it is used only for https:// (and ftps://).
    public var allowUnencrypted: Bool

    public init(site: String, username: String, allowUnencrypted: Bool = false) {
        self.site = site
        self.username = username
        self.allowUnencrypted = allowUnencrypted
    }

    /// Keychain account of this login's password (the normalized site).
    public var account: String { Self.normalize(site) }

    /// Lower-cases the host and drops a scheme, "user@" or trailing slash someone typed
    /// ("https://Example.com/" → "example.com").
    public static func normalize(_ text: String) -> String {
        var s = text.trimmingCharacters(in: .whitespaces)
        if let scheme = s.range(of: "://") { s = String(s[scheme.upperBound...]) }
        if let at = s.firstIndex(of: "@"), s.firstIndex(of: "/").map({ at < $0 }) ?? true {
            s = String(s[s.index(after: at)...])
        }
        let slash = s.firstIndex(of: "/")
        let host = slash.map { String(s[..<$0]) } ?? s
        var path = slash.map { String(s[$0...]) } ?? ""
        while path.hasSuffix("/") { path.removeLast() }
        return host.lowercased() + path
    }

    /// Host, port (nil = any) and path prefix ("" = whole site) of a site entry.
    static func parse(_ site: String) -> (host: String, port: Int?, path: String) {
        let s = normalize(site)
        let slash = s.firstIndex(of: "/")
        var authority = slash.map { String(s[..<$0]) } ?? s
        let path = slash.map { String(s[$0...]) } ?? ""
        var port: Int?
        if let colon = authority.lastIndex(of: ":") {
            let bracketed = authority.hasPrefix("[")
            let single = authority.firstIndex(of: ":") == colon
            if (single && colon > authority.startIndex) || (bracketed && authority.firstIndex(of: "]").map({ $0 < colon }) == true) {
                port = Int(authority[authority.index(after: colon)...])
                authority = String(authority[..<colon])
            }
        }
        return (authority.trimmingCharacters(in: CharacterSet(charactersIn: "[]")), port, path)
    }

    /// The login that applies to `url`: same host (or a "*.host" entry covering it), same port if given,
    /// longest matching path prefix. An exact host beats a wildcard.
    public static func find(in logins: [SiteLogin], for url: URL) -> SiteLogin? {
        guard let rawHost = url.host?.lowercased(), !rawHost.isEmpty else { return nil }
        let host = rawHost.trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
        let path = url.path.isEmpty ? "/" : url.path   // already percent-decoded
        let port = NetworkConfig.effectivePort(url)
        var best: SiteLogin?
        var bestScore = -1
        for login in logins where !login.site.trimmingCharacters(in: .whitespaces).isEmpty {
            let (h, p, prefix) = parse(login.site)
            var wildcard = false
            if h.hasPrefix("*.") {
                let base = String(h.dropFirst(2))
                guard host == base || host.hasSuffix("." + base) else { continue }
                wildcard = true
            } else if h != host {
                continue
            }
            if let p, p != port { continue }
            if !prefix.isEmpty && !(path == prefix || path.hasPrefix(prefix + "/")) { continue }
            let score = prefix.count * 4 + (p == nil ? 0 : 2) + (wildcard ? 0 : 1)
            if score > bestScore { best = login; bestScore = score }
        }
        return best
    }
}

/// Passwords written into links ("ftp://bob:s3cret@host/file") should never be stored or shown.
public enum LinkCredentials {
    /// The link without its password, and the user name + password it had (nil when it had no password).
    /// A user name alone isn't secret and stays, so a saved login for that user still applies.
    public static func strip(_ url: URL) -> (url: URL, credential: Credential?) {
        guard var parts = URLComponents(url: url, resolvingAgainstBaseURL: false), parts.password != nil else {
            return (url, nil)
        }
        let credential = Credential(user: url.user(percentEncoded: false) ?? "", password: url.password(percentEncoded: false) ?? "")
        parts.password = nil
        if credential.user.isEmpty { parts.user = nil }
        return (parts.url ?? url, credential)
    }

    /// The link without user name and password.
    public static func withoutUserInfo(_ url: URL) -> URL {
        guard var parts = URLComponents(url: url, resolvingAgainstBaseURL: false), parts.user != nil || parts.password != nil else {
            return url
        }
        parts.user = nil
        parts.password = nil
        return parts.url ?? url
    }

    /// The link with the login put back (for the engine only; never store the result).
    public static func with(_ credential: Credential, in url: URL) -> URL {
        guard var parts = URLComponents(url: url, resolvingAgainstBaseURL: false) else { return url }
        parts.percentEncodedUser = NetworkConfig.escape(credential.user)
        parts.percentEncodedPassword = NetworkConfig.escape(credential.password)
        return parts.url ?? url
    }

    /// "ftp://bob:s3cret@host" anywhere in a text → "ftp://bob:***@host"; also hides `password` itself.
    public static func redact(_ text: String, password: String? = nil) -> String {
        var out = text.replacingOccurrences(of: #"(\b[a-zA-Z][a-zA-Z0-9+.\-]*://[^/\s:@]*:)[^/\s@]+@"#,
                                            with: "$1***@", options: .regularExpression)
        if let password, password.count >= 3 {
            out = out.replacingOccurrences(of: password, with: "***")
            let escaped = NetworkConfig.escape(password)
            if escaped != password { out = out.replacingOccurrences(of: escaped, with: "***") }
        }
        return out
    }
}

struct ProxyRoute: Sendable, Equatable {
    var kind: NetworkConfig.ProxyKind
    var host: String
    var port: Int
    var username: String?
    var password: String?
}

/// Proxy exceptions: "example.com" (also its subdomains), "*.example.com" / "10.0.*" (wildcards), "host:8080"
/// (that port only), and "<local>" (names without a dot, localhost, 127.x and ::1).
struct BypassList {
    private var entries: [(pattern: String, wildcard: Bool, port: Int?)] = []
    private(set) var local = false

    init(_ list: [String]) {
        for raw in list {
            var e = raw.trimmingCharacters(in: .whitespaces).lowercased()
            if e.isEmpty { continue }
            if e == "<local>" { local = true; continue }
            if let scheme = e.range(of: "://") { e = String(e[scheme.upperBound...]) }
            while e.hasSuffix("/") { e.removeLast() }
            var port: Int?
            if let colon = e.lastIndex(of: ":"), colon > e.startIndex,
               e.firstIndex(of: ":") == colon || e.hasPrefix("["),
               let p = Int(e[e.index(after: colon)...]) {
                port = p
                e = String(e[..<colon])
            }
            e = e.trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
            if e.hasPrefix(".") { e = "*" + e }
            entries.append((e, e.contains("*") || e.contains("?"), port))
        }
    }

    func matches(_ url: URL) -> Bool {
        guard let raw = url.host?.lowercased(), !raw.isEmpty else { return false }
        let host = raw.trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
        if local {
            if host == "localhost" || host == "::1" || host.hasPrefix("127.") && host.split(separator: ".").count == 4 { return true }
            if !host.contains(".") && !host.contains(":") { return true }
        }
        let port = NetworkConfig.effectivePort(url)
        for entry in entries {
            if let p = entry.port, p != port { continue }
            if entry.wildcard {
                if fnmatch(entry.pattern, host, 0) == 0 { return true }
            } else if host == entry.pattern || host.hasSuffix("." + entry.pattern) {
                return true
            }
        }
        return false
    }

    /// The entries in the form of macOS' proxy exceptions list (port-specific entries left out).
    var exceptions: [String] {
        var out: [String] = []
        for entry in entries where entry.port == nil {
            out.append(entry.pattern)
            if !entry.wildcard { out.append("*." + entry.pattern) }
        }
        if local { out += ["localhost", "127.0.0.1", "::1"] }
        return out
    }
}

// MARK: - Secrets

/// Reads passwords for `NetworkConfig`.
public protocol SecretStore: Sendable {
    func password(account: String) -> String?
}

/// Passwords from the macOS Keychain (service "Haul").
public struct KeychainSecrets: SecretStore {
    public init() {}
    public func password(account: String) -> String? { Keychain.password(account: account) }
}

/// Passwords held in memory (the command-line tool's `--proxy user:pass@…`, tests).
public struct MemorySecrets: SecretStore {
    public var passwords: [String: String]
    public init(_ passwords: [String: String] = [:]) { self.passwords = passwords }
    public func password(account: String) -> String? { passwords[account] }
}

/// Generic passwords in the login Keychain under service "Haul". The app uses these to save what the user
/// types in Settings: `Keychain.setPassword(pw, account: login.account)` for a site login,
/// `Keychain.setPassword(pw, account: NetworkConfig.proxyAccount)` for the proxy.
public enum Keychain {
    public static let service = "Haul"

    private static func query(_ account: String) -> [String: Any] {
        [kSecClass as String: kSecClassGenericPassword,
         kSecAttrService as String: service,
         kSecAttrAccount as String: account]
    }

    /// The saved password, or nil if there is none (or the Keychain refused).
    public static func password(account: String) -> String? {
        var q = query(account)
        q[kSecReturnData as String] = true
        q[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: CFTypeRef?
        guard SecItemCopyMatching(q as CFDictionary, &result) == errSecSuccess, let data = result as? Data else { return nil }
        return String(data: data, encoding: .utf8)
    }

    /// Saves (adds or replaces) a password. Empty deletes it.
    @discardableResult
    public static func setPassword(_ password: String, account: String) -> Bool {
        if password.isEmpty { return deletePassword(account: account) }
        let data = Data(password.utf8)
        let status = SecItemUpdate(query(account) as CFDictionary, [kSecValueData as String: data] as CFDictionary)
        if status == errSecSuccess { return true }
        guard status == errSecItemNotFound else { return false }
        var add = query(account)
        add[kSecValueData as String] = data
        add[kSecAttrLabel as String] = "Haul: \(account)"
        return SecItemAdd(add as CFDictionary, nil) == errSecSuccess
    }

    /// Removes a password. True when it is gone (also when there was none).
    @discardableResult
    public static func deletePassword(account: String) -> Bool {
        let status = SecItemDelete(query(account) as CFDictionary)
        return status == errSecSuccess || status == errSecItemNotFound
    }

    /// Moves a password when a login's site is renamed.
    public static func renameAccount(from old: String, to new: String) {
        guard old != new, let pw = password(account: old) else { return }
        if setPassword(pw, account: new) { deletePassword(account: old) }
    }
}

/// Answers authentication challenges for one task (the prober's).
final class NetworkAuthDelegate: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
    let network: NetworkConfig
    let link: URL?
    init(network: NetworkConfig, link: URL?) {
        self.network = network
        self.link = link
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        let (disposition, credential) = network.answer(challenge, task: task, link: link)
        completionHandler(disposition, credential)
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(network.redirected(request))
    }
}
