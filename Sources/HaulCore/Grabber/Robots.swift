import Foundation

/// A site's robots.txt (RFC 9309), port of the Windows `Robots`: the group for our user agent ("Haul", else "*"),
/// Allow/Disallow with `*` and `$`, longest match wins, Allow wins a tie. Also reads `Crawl-delay` (not in the RFC,
/// but widely used). Pure: give it the file's text.
public struct Robots: Sendable {
    private let rules: [(pattern: String, allow: Bool)]

    /// Seconds the site asks crawlers to wait between requests, if it says.
    public let crawlDelay: Double?

    /// Everything allowed (no robots.txt, or it couldn't be read).
    public static let allowAll = Robots(rules: [], crawlDelay: nil)

    private init(rules: [(pattern: String, allow: Bool)], crawlDelay: Double?) {
        self.rules = rules
        self.crawlDelay = crawlDelay
    }

    private final class Group {
        var agents: [String] = []
        var rules: [(pattern: String, allow: Bool)] = []
        var delay: Double?
    }

    /// Reads robots.txt text. `userAgent` "Haul/0.1.0" picks the "Haul" group when there is one.
    public static func parse(_ text: String, userAgent: String = "Haul") -> Robots {
        let agent = (userAgent.split(separator: "/", omittingEmptySubsequences: false).first.map(String.init) ?? "")
            .trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        var groups: [Group] = []
        var current: Group?
        var lastWasAgent = false
        for rawLine in text.components(separatedBy: "\n") {
            var line = Substring(rawLine)
            if let hash = line.firstIndex(of: "#") { line = line[..<hash] }
            let trimmed = line.trimmingCharacters(in: .whitespacesAndNewlines)
            guard let colon = trimmed.firstIndex(of: ":"), colon > trimmed.startIndex else { continue }
            let key = trimmed[..<colon].trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            let value = trimmed[trimmed.index(after: colon)...].trimmingCharacters(in: .whitespacesAndNewlines)
            switch key {
            case "user-agent":
                if current == nil || !lastWasAgent {
                    let g = Group()
                    groups.append(g)
                    current = g
                }
                current?.agents.append(value.lowercased())
                lastWasAgent = true
            case "allow", "disallow":
                lastWasAgent = false
                guard let current, !value.isEmpty else { break }   // "Disallow:" (empty) allows everything
                current.rules.append((value, key == "allow"))
            case "crawl-delay":
                lastWasAgent = false
                if let current, let d = Double(value), d >= 0, d.isFinite { current.delay = d }
            default:
                lastWasAgent = false   // sitemap: and others end a run of user-agent lines too
            }
        }
        var mine = groups.filter { g in
            g.agents.contains { a in
                (a.split(separator: "/", omittingEmptySubsequences: false).first.map(String.init) ?? "")
                    .trimmingCharacters(in: .whitespacesAndNewlines) == agent
            }
        }
        if mine.isEmpty { mine = groups.filter { $0.agents.contains("*") } }
        return Robots(rules: mine.flatMap(\.rules), crawlDelay: mine.lazy.compactMap(\.delay).first)
    }

    /// May a crawler fetch this address?
    public func isAllowed(_ url: URL) -> Bool {
        if rules.isEmpty { return true }
        var path = WebLink.path(url) + WebLink.query(url)
        if path.isEmpty { path = "/" }
        var bestLength = -1
        var allowed = true
        for (pattern, allow) in rules where Self.matches(pattern, path) {
            let length = pattern.utf16.count
            if length > bestLength || (length == bestLength && allow) {
                bestLength = length
                allowed = allow
            }
        }
        return allowed
    }

    /// robots.txt pattern match: `*` = any characters, a final `$` = end of the path. Both are compared
    /// percent-decoded, so "/a%20b" and "/a b" are the same.
    static func matches(_ pattern: String, _ path: String) -> Bool {
        var p = pattern
        let anchored = p.hasSuffix("$")
        if anchored { p.removeLast() }
        return match(Array(WebLink.unescape(p).unicodeScalars), 0, Array(WebLink.unescape(path).unicodeScalars), 0, anchored)
    }

    private static func match(_ pattern: [Unicode.Scalar], _ pi0: Int, _ path: [Unicode.Scalar], _ si0: Int, _ anchored: Bool) -> Bool {
        var pi = pi0, si = si0
        while pi < pattern.count {
            let c = pattern[pi]
            if c == "*" {
                while pi < pattern.count && pattern[pi] == "*" { pi += 1 }
                if pi == pattern.count { return true }
                for k in si...path.count where match(pattern, pi, path, k, anchored) { return true }
                return false
            }
            if si >= path.count || path[si] != c { return false }
            pi += 1
            si += 1
        }
        return !anchored || si == path.count
    }
}
