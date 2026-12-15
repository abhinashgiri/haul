import Foundation

/// What `Batch.expand` made of a pattern.
public struct BatchExpansion: Equatable, Sendable {
    /// The links, in order (at most the limit asked for).
    public var urls: [String] = []
    /// How many links the whole pattern makes (may be more than `urls`).
    public var total: Int64 = 0
    /// The pattern makes more links than the limit; only the first ones are in `urls`.
    public var tooMany = false
    /// Why the pattern can't be used, in plain words; nil when it's fine.
    public var error: String?

    public var ok: Bool { error == nil && !tooMany && !urls.isEmpty }
}

/// IDM's "Add batch download": one pattern → many links (port of the Windows `Batch`).
/// - `[1-100]` numbers; `[001-100]` keeps the zeros (001, 002 … 100); `[100-1]` counts down.
/// - `[0-100:5]` every 5th number (0, 5, 10 … 100).
/// - `[a-z]`, `[A-Z]` letters, also with a step (`[a-z:2]`).
/// - `{jpg,png,gif}` a list of choices.
/// - Several of these in one link make every combination; the leftmost changes slowest
///   (`x[1-2]y[a-b]` → x1ya, x1yb, x2ya, x2yb).
/// Square brackets that are not a range (like an IPv6 address `http://[::1]/`) are left as they are.
/// Pure: no network.
public enum Batch {
    /// Most links one batch adds.
    public static let defaultLimit = 10_000

    /// Numbers are limited to 18 digits, so every difference, count and value stays far inside an Int64.
    static let maxDigits = 18

    enum Part {
        case literal(String)
        case numbers(from: Int64, to: Int64, step: Int64, width: Int)
        case letters(from: UInt32, to: UInt32, step: UInt32)
        case choices([String])

        var count: Int64 {
            switch self {
            case .literal: return 1
            case let .numbers(from, to, step, _): return abs(to - from) / step + 1
            case let .letters(from, to, step): return Int64((from > to ? from - to : to - from) / step + 1)
            case let .choices(items): return Int64(items.count)
            }
        }

        func at(_ index: Int64) -> String {
            switch self {
            case let .literal(text): return text
            case let .numbers(from, to, step, width):
                let v = from <= to ? from + index * step : from - index * step
                var digits = String(v.magnitude)
                if digits.count < width { digits = String(repeating: "0", count: width - digits.count) + digits }
                return v < 0 ? "-" + digits : digits
            case let .letters(from, to, step):
                let i = UInt32(index)
                let v = from <= to ? from + i * step : from - i * step
                return String(Character(Unicode.Scalar(v)!))
            case let .choices(items): return items[Int(index)]
            }
        }
    }

    /// Number of links the pattern makes, or an error message.
    public static func count(_ pattern: String) -> (total: Int64, error: String?) {
        switch parse(pattern) {
        case .failure(let e): return (0, e.message)
        case .success(let parts): return (total(parts), nil)
        }
    }

    /// Expands a pattern into links (see the type's summary for the syntax). Every link must be http(s)/ftp(s).
    public static func expand(_ pattern: String, limit: Int = defaultLimit) -> BatchExpansion {
        let trimmed = pattern.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.isEmpty { return BatchExpansion(error: "Type a link with a pattern, e.g. https://example.com/file[001-100].zip") }
        let parts: [Part]
        switch parse(trimmed) {
        case .failure(let e): return BatchExpansion(error: e.message)
        case .success(let p): parts = p
        }
        if !parts.contains(where: { if case .literal = $0 { return false } else { return true } }) {
            return BatchExpansion(error: "The link has no pattern. Put a range in square brackets, e.g. file[1-20].zip or photo[a-z].jpg.")
        }
        let total = total(parts)
        if total <= 0 { return BatchExpansion(error: "The pattern makes no links.") }
        let take = Int(min(total, Int64(max(0, limit))))
        var urls: [String] = []
        urls.reserveCapacity(take)
        var indexes = [Int64](repeating: 0, count: parts.count)
        for _ in 0..<take {
            var candidate = ""
            for i in parts.indices { candidate += parts[i].at(indexes[i]) }
            guard let url = LinkDetection.asWebLink(candidate) else { return notALink(candidate, total: total) }
            urls.append(url.absoluteString)
            // Odometer: the rightmost pattern changes fastest.
            var i = parts.count - 1
            while i >= 0 {
                indexes[i] += 1
                if indexes[i] < parts[i].count { break }
                indexes[i] = 0
                i -= 1
            }
        }
        return BatchExpansion(urls: urls, total: total, tooMany: total > Int64(limit))
    }

    /// IDM's wildcard form: every `*` in `address` is replaced by the values from `from` to `to` (both numbers, or
    /// both single letters of the same case), numbers padded with zeros to `zeroPad` digits (0 or 1 = no padding).
    /// All `*` show the same value.
    public static func expandWildcard(_ address: String, from: String, to: String, zeroPad: Int = 0, step: Int = 1,
                                      limit: Int = defaultLimit) -> BatchExpansion {
        let address = address.trimmingCharacters(in: .whitespacesAndNewlines)
        if !address.contains("*") { return BatchExpansion(error: "Put a * in the address where the number or letter goes, e.g. https://example.com/photo*.jpg") }
        if step < 1 { return BatchExpansion(error: "The step must be 1 or more.") }
        let from = from.trimmingCharacters(in: .whitespacesAndNewlines), to = to.trimmingCharacters(in: .whitespacesAndNewlines)
        let part: Part
        if isNumber(from) && isNumber(to) {
            guard let a = number(from), let b = number(to) else {
                return BatchExpansion(error: "\"From\" and \"to\" can have at most \(maxDigits) digits.")
            }
            if zeroPad < 0 || zeroPad > 18 { return BatchExpansion(error: "Zero padding must be between 0 and 18 digits.") }
            part = .numbers(from: a, to: b, step: Int64(step), width: max(1, zeroPad))
        } else if let f = singleLetter(from), let t = singleLetter(to), isUpper(f) == isUpper(t) {
            part = .letters(from: f.value, to: t.value, step: UInt32(min(step, 1000)))
        } else {
            return BatchExpansion(error: "\"From\" and \"to\" must both be numbers (like 1 and 100) or both single letters of the same case (like a and z).")
        }
        // The address itself may contain brackets (IPv6): everything but * is literal.
        let pieces = address.components(separatedBy: "*")
        let total = part.count
        let take = Int(min(total, Int64(max(0, limit))))
        var urls: [String] = []
        for n in 0..<Int64(take) {
            let value = part.at(n)
            let candidate = pieces.joined(separator: value)
            guard let url = LinkDetection.asWebLink(candidate) else { return notALink(candidate, total: total) }
            urls.append(url.absoluteString)
        }
        return BatchExpansion(urls: urls, total: total, tooMany: total > Int64(limit))
    }

    // MARK: Parsing

    struct ParseError: Error { let message: String }

    static func total(_ parts: [Part]) -> Int64 {
        var total: Int64 = 1
        for p in parts {
            let (r, overflow) = total.multipliedReportingOverflow(by: p.count)
            if overflow { return .max }
            total = r
        }
        return total
    }

    static func parse(_ pattern: String) -> Result<[Part], ParseError> {
        var parts: [Part] = []
        var literal = ""
        let chars = Array(pattern)
        var i = 0
        while i < chars.count {
            let c = chars[i]
            if c == "[" || c == "{" {
                let close: Character = c == "[" ? "]" : "}"
                if let end = chars[(i + 1)...].firstIndex(of: close) {
                    let inside = String(chars[(i + 1)..<end])
                    let parsed = c == "[" ? parseRange(inside) : parseChoices(inside)
                    switch parsed {
                    case .failure(let e): return .failure(e)
                    case .success(let part?):
                        if !literal.isEmpty { parts.append(.literal(literal)); literal = "" }
                        parts.append(part)
                        i = end + 1
                        continue
                    case .success(nil): break
                    }
                }
            }
            literal.append(c)
            i += 1
        }
        if !literal.isEmpty { parts.append(.literal(literal)) }
        return .success(parts)
    }

    /// "001-100", "0-100:5", "a-z", "Z-A:2". `.success(nil)` when the text isn't meant as a range (e.g. "::1"), so it
    /// stays as typed; an error when it clearly is one but is wrong.
    static func parseRange(_ inside: String) -> Result<Part?, ParseError> {
        var body = inside.trimmingCharacters(in: .whitespacesAndNewlines)
        if body.count < 3 { return .success(nil) }
        var step = 1
        if let colon = body.lastIndex(of: ":"), colon > body.startIndex,
           let dash = body.dropFirst().firstIndex(of: "-"), dash < colon {
            let stepText = body[body.index(after: colon)...].trimmingCharacters(in: .whitespacesAndNewlines)
            guard !stepText.isEmpty, stepText.allSatisfy({ $0.isASCII && $0.isNumber }), let s = Int(stepText) else {
                return looksLikeRange(String(body[..<colon]))
                    ? .failure(ParseError(message: "The step in [\(inside)] must be a whole number, like [0-100:5]."))
                    : .success(nil)
            }
            if s < 1 { return .failure(ParseError(message: "The step in [\(inside)] must be 1 or more.")) }
            step = s
            body = body[..<colon].trimmingCharacters(in: .whitespacesAndNewlines)
        }
        guard body.count >= 2, let dash = body.dropFirst().firstIndex(of: "-") else { return .success(nil) }   // skip a leading minus
        let a = body[..<dash].trimmingCharacters(in: .whitespacesAndNewlines)
        let b = body[body.index(after: dash)...].trimmingCharacters(in: .whitespacesAndNewlines)
        if a.isEmpty || b.isEmpty { return .success(nil) }

        if isNumber(a) && isNumber(b) {
            guard let from = number(a), let to = number(b) else {
                return .failure(ParseError(message: "The numbers in [\(inside)] are too big (at most \(maxDigits) digits)."))
            }
            // Leading zeros on either side mean "keep this many digits": [001-100] → 001 … 100, [1-010] → 001 … 010.
            let width = hasLeadingZero(a) || hasLeadingZero(b) ? max(digits(a).count, digits(b).count) : 1
            return .success(.numbers(from: from, to: to, step: Int64(step), width: width))
        }
        if let f = singleLetter(a), let t = singleLetter(b) {
            if isUpper(f) != isUpper(t) { return .failure(ParseError(message: "[\(inside)]: use both small letters ([a-z]) or both capitals ([A-Z]).")) }
            return .success(.letters(from: f.value, to: t.value, step: UInt32(min(step, 1000))))
        }
        if looksLikeRange(body) {
            return .failure(ParseError(message: "[\(inside)] is not a range Haul understands. Use numbers like [1-100] or [001-100], or letters like [a-z]."))
        }
        return .success(nil)
    }

    static func looksLikeRange(_ s: String) -> Bool {
        guard s.count >= 3, let dash = s.dropFirst().firstIndex(of: "-") else { return false }
        let a = s[..<dash].trimmingCharacters(in: .whitespacesAndNewlines)
        let b = s[s.index(after: dash)...].trimmingCharacters(in: .whitespacesAndNewlines)
        return (isNumber(a) || singleLetter(a) != nil) && (isNumber(b) || singleLetter(b) != nil)
    }

    static func parseChoices(_ inside: String) -> Result<Part?, ParseError> {
        guard inside.contains(",") else { return .success(nil) }   // "{id}" in a link is probably literal
        return .success(.choices(inside.components(separatedBy: ",")))
    }

    static func isNumber(_ s: String) -> Bool {
        let d = s.count > 1 && s.hasPrefix("-") ? Substring(s.dropFirst()) : Substring(s)
        return !d.isEmpty && d.allSatisfy { ("0"..."9").contains($0) }
    }

    static func digits(_ s: String) -> Substring { s.drop(while: { $0 == "-" }) }

    static func number(_ s: String) -> Int64? {
        let d = digits(s)
        guard !d.isEmpty, d.count <= maxDigits else { return nil }
        return Int64(s)
    }

    static func hasLeadingZero(_ s: String) -> Bool {
        let d = digits(s)
        return d.count > 1 && d.first == "0"
    }

    static func singleLetter(_ s: String) -> Unicode.Scalar? {
        guard s.unicodeScalars.count == 1, let u = s.unicodeScalars.first,
              ("a"..."z").contains(u) || ("A"..."Z").contains(u) else { return nil }
        return u
    }

    static func isUpper(_ u: Unicode.Scalar) -> Bool { ("A"..."Z").contains(u) }

    static func notALink(_ candidate: String, total: Int64) -> BatchExpansion {
        let short = candidate.count <= 120 ? candidate : String(candidate.prefix(117)) + "…"
        return BatchExpansion(total: total, error: "\"\(short)\" is not a link Haul can download. Links must start with http://, https://, ftp:// or ftps:// and have no spaces.")
    }
}
