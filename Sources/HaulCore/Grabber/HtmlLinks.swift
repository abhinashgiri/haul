import Foundation

/// Where on a page a link was found.
public enum LinkSource: String, Codable, Sendable {
    /// `<a href>`, `<area href>`, `<link rel=next|prev|alternate>`: a page to visit or a file to download.
    case anchor
    /// `<iframe src>`, `<frame src>`, `<meta http-equiv=refresh>`: another page.
    case frame
    /// Shown on the page: `<img>`, `<video>`, `<audio>`, `<source>`, `<embed>`, `<object>`, icons.
    case embedded
    /// `<link rel=stylesheet>` (not crawled; only kept when its type is wanted).
    case stylesheet
}

/// A link as written on the page (entities decoded, not yet resolved).
public struct RawLink: Equatable, Sendable {
    public var url: String
    public var source: LinkSource
    public var text: String?
    public init(url: String, source: LinkSource, text: String? = nil) {
        self.url = url
        self.source = source
        self.text = text
    }
}

/// The links of one page.
public struct HtmlPageLinks: Equatable, Sendable {
    public var baseHref: String?
    public var links: [RawLink]
}

/// Reads links out of HTML without a full parser (port of the Windows `HtmlLinks`): a small tolerant tag scanner
/// (quoted, single-quoted and unquoted attributes, comments, CDATA, script/style bodies skipped, broken markup
/// survives). It does not run JavaScript, so links a page builds with scripts are not seen.
public enum HtmlLinks {
    private typealias Text = [UInt16]

    /// Every link on the page, in order, with the first `<base href>`.
    public static func parse(_ html: String) -> HtmlPageLinks {
        let h = Array(html.utf16)
        var links: [RawLink] = []
        var baseHref: String?
        var i = 0
        let n = h.count
        while i < n {
            guard let lt = index(of: c("<"), in: h, from: i), lt + 1 < n else { break }
            if startsWith(h, at: lt, "<!--") {
                let end = index(of: Array("-->".utf16), in: h, from: lt + 4, ignoreCase: false)
                i = end.map { $0 + 3 } ?? n
                continue
            }
            let next = h[lt + 1]
            if next == c("!") || next == c("?") || next == c("/") {
                i = index(of: c(">"), in: h, from: lt + 1).map { $0 + 1 } ?? n
                continue
            }
            if !isASCIILetter(next) { i = lt + 1; continue }

            var p = lt + 1
            let nameStart = p
            while p < n && (isASCIILetter(h[p]) || isDigit(h[p]) || h[p] == c("-") || h[p] == c(":") || h[p] == c("_")) { p += 1 }
            let tag = str(h[nameStart..<p]).lowercased()
            let attrs = readAttributes(h, &p)
            i = p
            func get(_ name: String) -> String? { attribute(attrs, name) }

            switch tag {
            case "script", "style", "textarea", "title":
                // Raw text: skip to the closing tag, so "<a href" inside a script string isn't taken as a link.
                i = index(of: Array(("</" + tag).utf16), in: h, from: i, ignoreCase: true) ?? n
            case "base":
                if baseHref == nil, let b = get("href") { baseHref = b }
            case "a", "area":
                if let href = get("href") {
                    let text = tag == "a" ? anchorText(h, from: i) : get("alt")
                    add(&links, href, .anchor, text)
                }
            case "iframe", "frame":
                if let s = get("src") { add(&links, s, .frame) }
            case "img":
                if let s = get("src") { add(&links, s, .embedded, get("alt")) }
                for lazy in ["data-src", "data-original", "data-lazy-src"] { if let s = get(lazy) { add(&links, s, .embedded, get("alt")) } }
                if let set = get("srcset") { for u in srcSet(set) { add(&links, u, .embedded) } }
                if let set = get("data-srcset") { for u in srcSet(set) { add(&links, u, .embedded) } }
            case "source":
                if let s = get("src") { add(&links, s, .embedded) }
                if let set = get("srcset") { for u in srcSet(set) { add(&links, u, .embedded) } }
            case "video":
                if let s = get("src") { add(&links, s, .embedded) }
                if let s = get("poster") { add(&links, s, .embedded) }
            case "audio", "track", "embed", "input":
                if tag == "input" && get("type")?.lowercased() != "image" { break }
                if let s = get("src") { add(&links, s, .embedded) }
            case "object":
                if let s = get("data") { add(&links, s, .embedded) }
            case "link":
                if let lh = get("href") {
                    let rel = (get("rel") ?? "").lowercased()
                    if rel.contains("stylesheet") { add(&links, lh, .stylesheet) }
                    else if rel.contains("icon") || rel.contains("image_src") || rel.contains("enclosure") { add(&links, lh, .embedded) }
                    else if rel.split(separator: " ").contains(where: { ["next", "prev", "alternate"].contains($0) }) { add(&links, lh, .anchor) }
                }
            case "meta":
                if get("http-equiv")?.lowercased() == "refresh", let r = refreshURL(get("content")) { add(&links, r, .frame) }
            default:
                break
            }
        }
        return HtmlPageLinks(baseHref: baseHref, links: links)
    }

    /// "a.jpg 1x, b.jpg 2x" → a.jpg, b.jpg (handles commas inside URLs the way browsers do).
    public static func srcSet(_ value: String) -> [String] {
        let v = Array(value.utf16)
        var result: [String] = []
        var i = 0
        let n = v.count
        while i < n {
            while i < n && (isSpace(v[i]) || v[i] == c(",")) { i += 1 }
            if i >= n { break }
            let start = i
            while i < n && !isSpace(v[i]) { i += 1 }
            var url = str(v[start..<i])
            let endsCandidate = url.hasSuffix(",")
            while url.hasSuffix(",") { url.removeLast() }
            if !url.isEmpty { result.append(url) }
            if endsCandidate { continue }
            // Skip the descriptor ("2x", "640w") up to the next comma outside parentheses.
            var depth = 0
            while i < n {
                let ch = v[i]
                if ch == c("(") { depth += 1 }
                else if ch == c(")") { depth = max(0, depth - 1) }
                else if ch == c(",") && depth == 0 { i += 1; break }
                i += 1
            }
        }
        return result
    }

    /// Turns a link from a page into an absolute http(s) or ftp(s) address without its #fragment, or nil for links
    /// that can't be downloaded (mailto:, javascript:, data:, tel:, "#top" alone, other schemes, broken addresses).
    public static func resolve(page: URL, baseHref: String?, _ raw: String) -> URL? {
        let link = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: "\r\n", with: "").replacingOccurrences(of: "\t", with: "").replacingOccurrences(of: "\n", with: "").replacingOccurrences(of: "\r", with: "")
        if link.isEmpty || link.hasPrefix("#") { return nil }
        if let colon = link.firstIndex(of: ":"), colon > link.startIndex {
            let slash = link.firstIndex(where: { "/?#".contains($0) })
            if slash == nil || colon < slash! {
                let scheme = link[..<colon].lowercased()
                if !["http", "https", "ftp", "ftps"].contains(scheme) { return nil }
            }
        }
        var basis = page
        if let baseHref, let b = WebLink.resolve(baseHref.trimmingCharacters(in: .whitespacesAndNewlines), against: page),
           LinkDetection.isHTTP(b) {
            basis = b
        }
        guard let url = WebLink.resolve(link, against: basis), LinkDetection.isSupported(url), !WebLink.host(url).isEmpty else { return nil }
        return WebLink.withoutFragment(url)
    }

    /// The link without its #fragment.
    public static func withoutFragment(_ url: URL) -> URL { WebLink.withoutFragment(url) }

    // MARK: Scanner helpers

    private static func add(_ links: inout [RawLink], _ url: String, _ source: LinkSource, _ text: String? = nil) {
        let u = url.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !u.isEmpty else { return }
        let t = text.flatMap { $0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? nil : $0 }
        links.append(RawLink(url: u, source: source, text: t))
    }

    /// Reads attributes up to the end of the tag; leaves `p` after the ">". Names are compared case-insensitively;
    /// the first of a name wins.
    private static func readAttributes(_ h: Text, _ p: inout Int) -> [(String, String)] {
        var attrs: [(String, String)] = []
        let n = h.count
        while p < n {
            while p < n && (isSpace(h[p]) || h[p] == c("/")) { p += 1 }
            if p >= n { break }
            if h[p] == c(">") { p += 1; break }
            if h[p] == c("<") { break }   // broken tag: let the next tag start here
            let nameStart = p
            while p < n && !isSpace(h[p]) && h[p] != c("=") && h[p] != c(">") && h[p] != c("/") && h[p] != c("<") { p += 1 }
            if p == nameStart { p += 1; continue }   // stray quote or similar
            let name = str(h[nameStart..<p])
            while p < n && isSpace(h[p]) { p += 1 }
            var value = ""
            if p < n && h[p] == c("=") {
                p += 1
                while p < n && isSpace(h[p]) { p += 1 }
                if p < n && (h[p] == c("\"") || h[p] == c("'")) {
                    let q = h[p]
                    p += 1
                    let end = index(of: q, in: h, from: p) ?? n
                    value = str(h[p..<end])
                    p = min(n, end + 1)
                } else {
                    let start = p
                    while p < n && !isSpace(h[p]) && h[p] != c(">") { p += 1 }
                    value = str(h[start..<p])
                }
            }
            let lower = name.lowercased()
            if !attrs.contains(where: { $0.0 == lower }) { attrs.append((lower, HTMLEntities.decode(value))) }
        }
        return attrs
    }

    private static func attribute(_ attrs: [(String, String)], _ name: String) -> String? {
        guard let v = attrs.first(where: { $0.0 == name })?.1, !v.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return nil }
        return v
    }

    /// The visible text of an <a> (tags removed, spaces squeezed), up to 200 characters.
    private static func anchorText(_ h: Text, from: Int) -> String? {
        guard let end = index(of: Array("</a".utf16), in: h, from: from, ignoreCase: true), end - from <= 4000 else { return nil }
        var out: [UInt16] = []
        var inTag = false
        for k in from..<end {
            let ch = h[k]
            if ch == c("<") { inTag = true }
            else if ch == c(">") { inTag = false }
            else if !inTag { out.append(isSpace(ch) ? c(" ") : ch) }
        }
        var s = str(out[...])
        while s.contains("  ") { s = s.replacingOccurrences(of: "  ", with: " ") }
        let text = HTMLEntities.decode(s).trimmingCharacters(in: .whitespacesAndNewlines)
        if text.isEmpty { return nil }
        return text.utf16.count > 200 ? String(decoding: Array(text.utf16.prefix(200)), as: UTF16.self) : text
    }

    /// "5; url=next.html" → next.html.
    private static func refreshURL(_ content: String?) -> String? {
        guard let content, let r = content.range(of: "url", options: .caseInsensitive) else { return nil }
        var rest = content[r.upperBound...].drop(while: { $0.isWhitespace })
        guard rest.hasPrefix("=") else { return nil }
        rest = rest.dropFirst()
        let t = rest.trimmingCharacters(in: .whitespacesAndNewlines)
            .trimmingCharacters(in: CharacterSet(charactersIn: "\"'")).trimmingCharacters(in: .whitespacesAndNewlines)
        return t.isEmpty ? nil : t
    }

    private static func c(_ s: Unicode.Scalar) -> UInt16 { UInt16(s.value) }
    private static func str(_ s: ArraySlice<UInt16>) -> String { String(decoding: s, as: UTF16.self) }
    private static func isASCIILetter(_ u: UInt16) -> Bool { (65...90).contains(u) || (97...122).contains(u) }
    private static func isDigit(_ u: UInt16) -> Bool { (48...57).contains(u) }
    /// .NET `char.IsWhiteSpace` for UTF-16 units.
    static func isSpace(_ u: UInt16) -> Bool {
        switch u {
        case 9...13, 32, 0x85, 0xA0, 0x1680, 0x2000...0x200A, 0x2028, 0x2029, 0x202F, 0x205F, 0x3000: return true
        default: return false
        }
    }
    private static func startsWith(_ h: Text, at i: Int, _ s: String) -> Bool {
        let p = Array(s.utf16)
        return i + p.count <= h.count && Array(h[i..<i + p.count]) == p
    }
    private static func index(of ch: UInt16, in h: Text, from: Int) -> Int? {
        guard from < h.count else { return nil }
        return h[from...].firstIndex(of: ch)
    }
    private static func lower(_ u: UInt16) -> UInt16 { (65...90).contains(u) ? u + 32 : u }
    private static func index(of p: [UInt16], in h: Text, from: Int, ignoreCase: Bool) -> Int? {
        guard !p.isEmpty, from >= 0, h.count >= p.count, from <= h.count - p.count else { return nil }
        let pat = ignoreCase ? p.map(lower) : p
        var i = from
        while i <= h.count - pat.count {
            var k = 0
            while k < pat.count && (ignoreCase ? lower(h[i + k]) : h[i + k]) == pat[k] { k += 1 }
            if k == pat.count { return i }
            i += 1
        }
        return nil
    }
}

/// HTML character references (`&amp;`, `&#38;`, `&#x26;`, the HTML 4 named entities), like .NET `WebUtility.HtmlDecode`:
/// a reference needs its ";"; unknown ones stay as written.
public enum HTMLEntities {
    public static func decode(_ s: String) -> String {
        guard s.contains("&") else { return s }
        var out = ""
        var i = s.startIndex
        while i < s.endIndex {
            let ch = s[i]
            if ch == "&", let semi = s[i...].prefix(34).firstIndex(of: ";") {
                let body = s[s.index(after: i)..<semi]
                if let decoded = reference(body) {
                    out += decoded
                    i = s.index(after: semi)
                    continue
                }
            }
            out.append(ch)
            i = s.index(after: i)
        }
        return out
    }

    private static func reference(_ body: Substring) -> String? {
        if body.hasPrefix("#") {
            let digits = body.dropFirst()
            let value: UInt32?
            if digits.hasPrefix("x") || digits.hasPrefix("X") { value = UInt32(digits.dropFirst(), radix: 16) }
            else { value = UInt32(digits, radix: 10) }
            guard let v = value, let scalar = Unicode.Scalar(v) else { return nil }
            return String(Character(scalar))
        }
        guard let v = named[String(body)], let scalar = Unicode.Scalar(v) else { return nil }
        return String(Character(scalar))
    }

    private static let named: [String: UInt32] = {
        var d: [String: UInt32] = ["quot": 34, "amp": 38, "apos": 39, "lt": 60, "gt": 62, "OElig": 338, "oelig": 339,
            "Scaron": 352, "scaron": 353, "Yuml": 376, "circ": 710, "tilde": 732, "ensp": 8194, "emsp": 8195, "thinsp": 8201,
            "zwnj": 8204, "zwj": 8205, "lrm": 8206, "rlm": 8207, "ndash": 8211, "mdash": 8212, "lsquo": 8216, "rsquo": 8217,
            "sbquo": 8218, "ldquo": 8220, "rdquo": 8221, "bdquo": 8222, "dagger": 8224, "Dagger": 8225, "permil": 8240,
            "lsaquo": 8249, "rsaquo": 8250, "euro": 8364, "fnof": 402, "bull": 8226, "hellip": 8230, "prime": 8242,
            "Prime": 8243, "oline": 8254, "frasl": 8260, "weierp": 8472, "image": 8465, "real": 8476, "trade": 8482,
            "alefsym": 8501, "larr": 8592, "uarr": 8593, "rarr": 8594, "darr": 8595, "harr": 8596, "crarr": 8629,
            "lArr": 8656, "uArr": 8657, "rArr": 8658, "dArr": 8659, "hArr": 8660, "forall": 8704, "part": 8706,
            "exist": 8707, "empty": 8709, "nabla": 8711, "isin": 8712, "notin": 8713, "ni": 8715, "prod": 8719,
            "sum": 8721, "minus": 8722, "lowast": 8727, "radic": 8730, "prop": 8733, "infin": 8734, "ang": 8736,
            "and": 8743, "or": 8744, "cap": 8745, "cup": 8746, "int": 8747, "there4": 8756, "sim": 8764, "cong": 8773,
            "asymp": 8776, "ne": 8800, "equiv": 8801, "le": 8804, "ge": 8805, "sub": 8834, "sup": 8835, "nsub": 8836,
            "sube": 8838, "supe": 8839, "oplus": 8853, "otimes": 8855, "perp": 8869, "sdot": 8901, "lceil": 8968,
            "rceil": 8969, "lfloor": 8970, "rfloor": 8971, "lang": 9001, "rang": 9002, "loz": 9674, "spades": 9824,
            "clubs": 9827, "hearts": 9829, "diams": 9830]
        // Latin-1 (160–255) in order.
        let latin1 = ["nbsp", "iexcl", "cent", "pound", "curren", "yen", "brvbar", "sect", "uml", "copy", "ordf", "laquo",
            "not", "shy", "reg", "macr", "deg", "plusmn", "sup2", "sup3", "acute", "micro", "para", "middot", "cedil",
            "sup1", "ordm", "raquo", "frac14", "frac12", "frac34", "iquest", "Agrave", "Aacute", "Acirc", "Atilde", "Auml",
            "Aring", "AElig", "Ccedil", "Egrave", "Eacute", "Ecirc", "Euml", "Igrave", "Iacute", "Icirc", "Iuml", "ETH",
            "Ntilde", "Ograve", "Oacute", "Ocirc", "Otilde", "Ouml", "times", "Oslash", "Ugrave", "Uacute", "Ucirc", "Uuml",
            "Yacute", "THORN", "szlig", "agrave", "aacute", "acirc", "atilde", "auml", "aring", "aelig", "ccedil", "egrave",
            "eacute", "ecirc", "euml", "igrave", "iacute", "icirc", "iuml", "eth", "ntilde", "ograve", "oacute", "ocirc",
            "otilde", "ouml", "divide", "oslash", "ugrave", "uacute", "ucirc", "uuml", "yacute", "thorn", "yuml"]
        for (k, name) in latin1.enumerated() { d[name] = UInt32(160 + k) }
        // Greek letters.
        let greekUpper = ["Alpha", "Beta", "Gamma", "Delta", "Epsilon", "Zeta", "Eta", "Theta", "Iota", "Kappa", "Lambda",
            "Mu", "Nu", "Xi", "Omicron", "Pi", "Rho", "", "Sigma", "Tau", "Upsilon", "Phi", "Chi", "Psi", "Omega"]
        for (k, name) in greekUpper.enumerated() where !name.isEmpty { d[name] = UInt32(913 + k) }
        let greekLower = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "kappa", "lambda",
            "mu", "nu", "xi", "omicron", "pi", "rho", "sigmaf", "sigma", "tau", "upsilon", "phi", "chi", "psi", "omega"]
        for (k, name) in greekLower.enumerated() { d[name] = UInt32(945 + k) }
        d["thetasym"] = 977; d["upsih"] = 978; d["piv"] = 982
        return d
    }()
}
