import Foundation

/// Parsing and normalising links the way the Windows port's .NET `Uri` does, so both apps agree on what a link is
/// and on its text form (used as a key for duplicates, lists and exports):
/// - scheme and host in lower case, the default port dropped (`http://X.test:80` → `http://x.test/`);
/// - an empty path becomes "/", "." and ".." segments are removed;
/// - spaces, non-ASCII and characters a URL can't hold are percent-escaped (`a b.zip` → `a%20b.zip`), a stray "%"
///   becomes "%25", "\" becomes "/" (before the query);
/// - existing escapes are kept as they are.
/// Square brackets outside the host are escaped (`%5B`/`%5D`) because Foundation's `URL` refuses them (.NET keeps them).
public enum WebLink {
    /// Parses an absolute link (any scheme). Nil when it isn't one. Surrounding whitespace is ignored.
    public static func parse(_ text: String) -> URL? {
        let t = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let colon = t.firstIndex(of: ":"), colon > t.startIndex else { return nil }
        let scheme = t[..<colon]
        guard let first = scheme.unicodeScalars.first, isASCIILetter(first),
              scheme.unicodeScalars.allSatisfy({ isASCIILetter($0) || ("0"..."9").contains($0) || "+-.".unicodeScalars.contains($0) })
        else { return nil }
        guard let url = URL(string: escape(t)) else { return nil }
        return normalize(url)
    }

    /// Resolves a (possibly relative) link against `base`, like .NET's `new Uri(base, relative)`. Nil when it can't.
    public static func resolve(_ relative: String, against base: URL) -> URL? {
        let t = relative.trimmingCharacters(in: .whitespacesAndNewlines)
        if let colon = t.firstIndex(of: ":"), colon > t.startIndex,
           let slash = t.firstIndex(where: { "/?#".contains($0) }) ?? Optional(t.endIndex), colon < slash,
           let absolute = parse(t) {
            return absolute
        }
        guard let url = URL(string: escape(t), relativeTo: base) else { return nil }
        return normalize(url.absoluteURL)
    }

    /// The text form of a link (.NET `AbsoluteUri`).
    public static func text(_ url: URL) -> String { url.absoluteString }

    /// The link without its `#fragment`.
    public static func withoutFragment(_ url: URL) -> URL {
        guard var c = URLComponents(url: url, resolvingAgainstBaseURL: true), c.percentEncodedFragment != nil else { return url }
        c.percentEncodedFragment = nil
        return c.url ?? url
    }

    /// The link without "user:password@" (exports never carry passwords). Text that isn't a link is returned as is.
    public static func withoutUserInfo(_ text: String) -> String {
        guard let url = parse(text), var c = URLComponents(url: url, resolvingAgainstBaseURL: true),
              c.percentEncodedUser != nil || c.percentEncodedPassword != nil else { return text }
        c.percentEncodedUser = nil
        c.percentEncodedPassword = nil
        return c.url?.absoluteString ?? text
    }

    /// Host in lower case without a trailing dot ("" when there is none).
    public static func host(_ url: URL) -> String {
        var h = (url.host(percentEncoded: false) ?? "").lowercased()
        while h.hasSuffix(".") { h.removeLast() }
        return h
    }

    /// The escaped path ("/" for a bare host).
    public static func path(_ url: URL) -> String {
        let p = url.path(percentEncoded: true)
        return p.isEmpty && url.host != nil ? "/" : p
    }

    /// The query with its "?" ("" when there is none), like .NET `Uri.Query`.
    public static func query(_ url: URL) -> String {
        guard let q = url.query(percentEncoded: true) else { return "" }
        return "?" + q
    }

    /// Port, or the scheme's default (http 80, https 443, ftp 21, ftps 990); -1 when unknown.
    public static func port(_ url: URL) -> Int {
        if let p = url.port { return p }
        return defaultPorts[url.scheme?.lowercased() ?? ""] ?? -1
    }

    /// `%XX` sequences decoded (invalid ones left as they are), like .NET `Uri.UnescapeDataString`.
    public static func unescape(_ s: String) -> String {
        guard s.contains("%") else { return s }
        var bytes: [UInt8] = []
        var out = ""
        let u = Array(s.utf8)
        var i = 0
        func flush() {
            if !bytes.isEmpty { out += String(decoding: bytes, as: UTF8.self); bytes.removeAll() }
        }
        var plain: [UInt8] = []
        while i < u.count {
            if u[i] == UInt8(ascii: "%"), i + 2 < u.count, let h = hex(u[i + 1]), let l = hex(u[i + 2]) {
                if !plain.isEmpty { flush(); out += String(decoding: plain, as: UTF8.self); plain.removeAll() }
                bytes.append(h << 4 | l)
                i += 3
            } else {
                flush()
                plain.append(u[i])
                i += 1
            }
        }
        flush()
        out += String(decoding: plain, as: UTF8.self)
        return out
    }

    /// Percent-escapes everything but unreserved characters (.NET `Uri.EscapeDataString`).
    public static func escapeDataString(_ s: String) -> String {
        let allowed = CharacterSet(charactersIn: "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~")
        return s.addingPercentEncoding(withAllowedCharacters: allowed) ?? s
    }

    // MARK: Internals

    static let defaultPorts: [String: Int] = ["http": 80, "https": 443, "ftp": 21, "ftps": 990]
    private static let droppedDefaultPorts: [String: Int] = ["http": 80, "https": 443, "ftp": 21]

    private static func isASCIILetter(_ s: Unicode.Scalar) -> Bool { ("a"..."z").contains(s) || ("A"..."Z").contains(s) }

    private static func hex(_ b: UInt8) -> UInt8? {
        switch b {
        case 48...57: return b - 48
        case 65...70: return b - 55
        case 97...102: return b - 87
        default: return nil
        }
    }

    private static let allowedASCII: Set<UInt8> = Set(Array(
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~:/?#[]@!$&'()*+,;=".utf8))

    /// Escapes what Foundation's URL parser would refuse, keeping valid escapes and the link's structure.
    static func escape(_ text: String) -> String {
        let bytes = Array(text.utf8)
        // Where the authority (host, where [ ] are allowed for IPv6) is.
        var authority = 0..<0
        if let r = text.range(of: "//") {
            let start = text.utf8.distance(from: text.startIndex, to: r.upperBound)
            let before = text[..<r.lowerBound]
            let isAuthority = before.isEmpty || (before.hasSuffix(":") && !before.contains("/") && !before.contains("?") && !before.contains("#"))
            if isAuthority {
                var end = start
                while end < bytes.count, ![UInt8(ascii: "/"), UInt8(ascii: "?"), UInt8(ascii: "#"), UInt8(ascii: "\\")].contains(bytes[end]) { end += 1 }
                authority = start..<end
            }
        }
        var out: [UInt8] = []
        out.reserveCapacity(bytes.count)
        var inQuery = false, inFragment = false
        var i = 0
        func push(_ b: UInt8) {
            out.append(UInt8(ascii: "%"))
            out.append(Array("0123456789ABCDEF".utf8)[Int(b >> 4)])
            out.append(Array("0123456789ABCDEF".utf8)[Int(b & 15)])
        }
        while i < bytes.count {
            let b = bytes[i]
            defer { i += 1 }
            if b == UInt8(ascii: "%") {
                if i + 2 < bytes.count, hex(bytes[i + 1]) != nil, hex(bytes[i + 2]) != nil { out.append(b) } else { push(b) }
                continue
            }
            if b == UInt8(ascii: "#") {
                if inFragment { push(b) } else { inFragment = true; out.append(b) }
                continue
            }
            if b == UInt8(ascii: "?") && !inFragment { inQuery = true }
            if b == UInt8(ascii: "\\") && !inQuery && !inFragment { out.append(UInt8(ascii: "/")); continue }
            if (b == UInt8(ascii: "[") || b == UInt8(ascii: "]")) && !authority.contains(i) { push(b); continue }
            if b < 128 && allowedASCII.contains(b) { out.append(b) } else { push(b) }
        }
        return String(decoding: out, as: UTF8.self)
    }

    /// Lower-case scheme and host, default port dropped, dot segments removed, empty path → "/".
    static func normalize(_ url: URL) -> URL? {
        guard var c = URLComponents(url: url, resolvingAgainstBaseURL: true), let scheme = c.scheme?.lowercased() else { return nil }
        c.scheme = scheme
        if let h = c.percentEncodedHost {
            c.percentEncodedHost = h.lowercased()
            if let port = c.port, droppedDefaultPorts[scheme] == port { c.port = nil }
            var path = removeDotSegments(c.percentEncodedPath)
            if path.isEmpty { path = "/" }
            c.percentEncodedPath = path
        }
        return c.url
    }

    /// RFC 3986 §5.2.4.
    static func removeDotSegments(_ path: String) -> String {
        guard path.contains(".") else { return path }
        var input = Substring(path)
        var output: [Substring] = []
        var result = ""
        while !input.isEmpty {
            if input.hasPrefix("../") { input = input.dropFirst(3) }
            else if input.hasPrefix("./") { input = input.dropFirst(2) }
            else if input.hasPrefix("/./") { input = input.dropFirst(2) }
            else if input == "/." { input = "/" }
            else if input.hasPrefix("/../") { input = input.dropFirst(3); if !output.isEmpty { output.removeLast() } }
            else if input == "/.." { input = "/"; if !output.isEmpty { output.removeLast() } }
            else if input == "." || input == ".." { input = "" }
            else {
                let startsWithSlash = input.hasPrefix("/")
                let searchFrom = startsWithSlash ? input.index(after: input.startIndex) : input.startIndex
                let end = input[searchFrom...].firstIndex(of: "/") ?? input.endIndex
                output.append(input[..<end])
                input = input[end...]
            }
        }
        for seg in output { result += seg }
        return result
    }
}
