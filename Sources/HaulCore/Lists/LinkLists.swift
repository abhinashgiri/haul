import Foundation

/// What was read from a list, plus anything worth telling the user.
public struct LinkImport: Equatable, Sendable {
    public var links: [LinkEntry]
    public var warnings: [String]
    public init(links: [LinkEntry], warnings: [String]) {
        self.links = links
        self.warnings = warnings
    }
}

public enum LinkListFormat: String, Sendable, CaseIterable {
    case text, json, ef2
}

/// How imported links are added (see `LinkLists.plan`).
public struct LinkAddOptions: Sendable {
    /// Folder for links that have none (or whose folder can't be used here). Nil = Settings, by category.
    public var folder: String?
    /// Queue id for links that name no queue (or one that doesn't exist here). Nil = main queue.
    public var queueID: String?
    /// Category for links that name none. Nil = by file type.
    public var category: String?
    /// Use the folder saved with each link, only when it is inside Haul's download folder or a category folder, or
    /// listed in `confirmedFolders` (the user agreed to it). Off by default: a shared list must not choose where
    /// files land.
    public var useSavedFolders = false
    /// Folders outside the download folders that the user explicitly accepted (see `LinkLists.foldersNeedingConfirmation`).
    public var confirmedFolders: [String] = []
    /// Use the queue named with each link when there is a queue of that name.
    public var useSavedQueues = true
    /// Create queues named in the list that don't exist yet (`LinkAddPlan.queuesToCreate`).
    public var createMissingQueues = false
    /// Leave out links already in the download list.
    public var skipExisting = true
    /// false = add them waiting ("Download later"); they start when their queue starts.
    public var start = false
    /// Sent with every link that has none of its own.
    public var referrer: String?
    public var cookies: String?

    public init(folder: String? = nil, queueID: String? = nil, category: String? = nil, useSavedFolders: Bool = false,
                confirmedFolders: [String] = [], useSavedQueues: Bool = true, createMissingQueues: Bool = false,
                skipExisting: Bool = true, start: Bool = false, referrer: String? = nil, cookies: String? = nil) {
        self.folder = folder
        self.queueID = queueID
        self.category = category
        self.useSavedFolders = useSavedFolders
        self.confirmedFolders = confirmedFolders
        self.useSavedQueues = useSavedQueues
        self.createMissingQueues = createMissingQueues
        self.skipExisting = skipExisting
        self.start = start
        self.referrer = referrer
        self.cookies = cookies
    }
}

/// What the app has that `LinkLists.plan` needs to know (instead of the Windows DownloadStore/AppSettings).
public struct LinkListContext: Sendable {
    public struct Queue: Sendable, Equatable {
        public var id: String
        public var name: String
        public init(id: String, name: String) { self.id = id; self.name = name }
    }
    public struct Category: Sendable, Equatable {
        public var name: String
        /// The category's own folder, nil = "<download folder>/<name>".
        public var folder: String?
        public init(name: String, folder: String? = nil) { self.name = name; self.folder = folder }
    }

    /// Links already in the download list (their text form).
    public var existingURLs: Set<String>
    public var queues: [Queue]
    public var categories: [Category]
    public var downloadFolder: String
    /// Quality for videos whose entry names none.
    public var defaultQuality: String

    public init(existingURLs: Set<String> = [], queues: [Queue] = [], categories: [Category] = [], downloadFolder: String,
                defaultQuality: String = "1080") {
        self.existingURLs = existingURLs
        self.queues = queues
        self.categories = categories
        self.downloadFolder = downloadFolder
        self.defaultQuality = defaultQuality
    }
}

/// One download the app should add (the Windows `AddRequest` that `AddToStore` made).
public struct PlannedLinkAdd: Equatable, Sendable {
    public var url: String
    public var isVideo: Bool
    /// Files: the name from the list (nil = ask the server).
    public var fileName: String?
    /// Videos: the title from the list.
    public var title: String?
    /// Videos: the quality.
    public var qualityID: String?
    /// Nil = the usual folder (by category).
    public var folder: String?
    /// Nil = by file type.
    public var category: String?
    /// Nil = main queue (or `newQueueName` when that is set).
    public var queueID: String?
    /// The queue doesn't exist yet: create it (it's in `LinkAddPlan.queuesToCreate`) and use it.
    public var newQueueName: String?
    public var size: Int64?
    public var start: Bool
    public var referrer: String?
    public var cookies: String?
    public var userAgent: String?
}

/// What `LinkLists.plan` decided: the adds, plus counts for "3 added, 1 already in the list, 1 not a link".
public struct LinkAddPlan: Equatable, Sendable {
    public var adds: [PlannedLinkAdd]
    public var skippedExisting: Int
    public var invalid: Int
    /// Queue names to create before adding (only with `createMissingQueues`).
    public var queuesToCreate: [String]
}

/// A download list row, for exporting (the Windows `FromItems` input).
public struct LinkListItem: Sendable {
    public var url: String
    public var isVideo: Bool
    public var fileName: String?
    public var folder: String?
    public var queueName: String?
    public var category: String?
    public var referrer: String?
    public var userAgent: String?
    public var size: Int64?
    public var qualityID: String?
    public var title: String?

    public init(url: String, isVideo: Bool = false, fileName: String? = nil, folder: String? = nil, queueName: String? = nil,
                category: String? = nil, referrer: String? = nil, userAgent: String? = nil, size: Int64? = nil,
                qualityID: String? = nil, title: String? = nil) {
        self.url = url
        self.isVideo = isVideo
        self.fileName = fileName
        self.folder = folder
        self.queueName = queueName
        self.category = category
        self.referrer = referrer
        self.userAgent = userAgent
        self.size = size
        self.qualityID = qualityID
        self.title = title
    }
}

/// Link lists (port of the Windows `LinkLists`, same file formats): plain text (one link per line, optionally
/// "link<TAB>name<TAB>folder"), links found in pasted text or HTML, Haul's own JSON (to move a queue to another
/// Mac/PC: `{"format":"haul-links","version":1,"links":[…]}`), and IDM's .ef2 export files. Exports never contain
/// passwords or cookies.
public enum LinkLists {
    public static let jsonFormatName = "haul-links"

    // MARK: Reading

    /// Reads a file, choosing the format from its extension (.ef2, .json) or, failing that, its content. UTF-8 (with or
    /// without BOM) and UTF-16 with a BOM are understood.
    public static func readFile(_ path: String) throws -> LinkImport {
        let data = try Data(contentsOf: URL(fileURLWithPath: path))
        let text = decodeText(data)
        let format: LinkListFormat
        switch (path as NSString).pathExtension.lowercased() {
        case "ef2": format = .ef2
        case "json": format = .json
        default: format = detect(text)
        }
        return read(text, format: format)
    }

    public static func read(_ text: String, format: LinkListFormat) -> LinkImport {
        switch format {
        case .json: return parseJSON(text)
        case .ef2: return parseEF2(text)
        case .text: return parseText(text)
        }
    }

    /// JSON when it starts with "{" or "[", .ef2 when the first line is "<", else text.
    public static func detect(_ text: String) -> LinkListFormat {
        let t = trimStartBOM(text)
        if t.hasPrefix("{") || t.hasPrefix("[") { return .json }
        let first = t.components(separatedBy: "\n").first ?? ""   // (not split(separator:): "\r\n" is one Character)
        return first.trimmingCharacters(in: .whitespacesAndNewlines) == "<" ? .ef2 : .text
    }

    /// A text list: one link per line; blank lines and lines starting with # are skipped. A line may be
    /// "link<TAB>name<TAB>folder" (what `toText(withDetails:)` writes). Anything else on a line, or a whole HTML
    /// page, is searched for links. Duplicates are left out; lines without a link give a warning.
    public static func parseText(_ text: String) -> LinkImport {
        if looksLikeHTML(text) { return LinkImport(links: extractLinks(text).map { LinkEntry(url: $0) }, warnings: []) }
        var links: [LinkEntry] = []
        var warnings: [String] = []
        var seen = Set<String>()
        var lineNo = 0
        for raw in text.components(separatedBy: "\n") {
            lineNo += 1
            var line = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            while line.hasPrefix("\u{FEFF}") { line.removeFirst() }
            if line.isEmpty || line.hasPrefix("#") { continue }
            var rawLine = raw
            while rawLine.hasSuffix("\r") { rawLine.removeLast() }
            let fields = rawLine.components(separatedBy: "\t")
            if fields.count > 1, let tabbed = LinkDetection.asWebLink(fields[0].trimmingCharacters(in: .whitespacesAndNewlines).trimmingBOM) {
                if seen.insert(tabbed.absoluteString).inserted {
                    links.append(LinkEntry(url: tabbed.absoluteString, fileName: blank(fields[1]), folder: fields.count > 2 ? blank(fields[2]) : nil))
                }
                continue
            }
            if let url = LinkDetection.asWebLink(line) {
                if seen.insert(url.absoluteString).inserted { links.append(LinkEntry(url: url.absoluteString)) }
                continue
            }
            let found = extractLinks(line)
            if found.isEmpty { warnings.append("Line \(lineNo) has no web link: \"\(short(line, 80))\"") }
            for u in found where seen.insert(u).inserted { links.append(LinkEntry(url: u)) }
        }
        return LinkImport(links: links, warnings: warnings)
    }

    /// Every http(s)/ftp(s) link in pasted text or HTML, in order, without duplicates: href/src/srcset of HTML tags
    /// (relative ones resolved against `baseURL` when given, or the page's `<base href>`) and bare links in the text.
    public static func extractLinks(_ text: String, baseURL: URL? = nil) -> [String] {
        var result: [String] = []
        var seen = Set<String>()
        func add(_ u: URL?) {
            guard let u, LinkDetection.asWebLink(u.absoluteString) != nil, seen.insert(u.absoluteString).inserted else { return }
            result.append(u.absoluteString)
        }
        if looksLikeHTML(text) {
            let page = HtmlLinks.parse(text)
            for link in page.links {
                if let baseURL {
                    add(HtmlLinks.resolve(page: baseURL, baseHref: page.baseHref, link.url))
                } else if let abs = WebLink.parse(link.url) {
                    add(WebLink.withoutFragment(abs))
                } else if let b = page.baseHref.flatMap(WebLink.parse) {
                    add(HtmlLinks.resolve(page: b, baseHref: nil, link.url))
                }
            }
        }
        let ns = text as NSString
        for m in bareLink.matches(in: text, range: NSRange(location: 0, length: ns.length)) {
            let candidate = trimTrailing(HTMLEntities.decode(ns.substring(with: m.range)))
            if let u = LinkDetection.asWebLink(candidate) { add(WebLink.withoutFragment(u)) }
        }
        return result
    }

    /// Drops punctuation that ends a sentence rather than the link: "see https://x.com/a.zip." → …a.zip.
    /// Keeps a ")" that closes a "(" in the link (Wikipedia-style), drops an unmatched one.
    static func trimTrailing(_ url: String) -> String {
        var u = url
        while let c = u.last {
            if ".,;:!?'\"*".contains(c) { u.removeLast(); continue }
            if c == ")" || c == "]" || c == "}" {
                let open: Character = c == ")" ? "(" : c == "]" ? "[" : "{"
                if u.filter({ $0 == open }).count < u.filter({ $0 == c }).count { u.removeLast(); continue }
            }
            break
        }
        return u
    }

    private static let bareLink = try! NSRegularExpression(pattern: #"(?:https?|ftps?)://[^\s<>"'`]+"#, options: .caseInsensitive)
    private static let htmlTag = try! NSRegularExpression(
        pattern: #"<(a|img|html|body|div|p|video|audio|source|link|base|iframe|span|table|li)[\s>]"#, options: .caseInsensitive)

    static func looksLikeHTML(_ text: String) -> Bool {
        htmlTag.firstMatch(in: text, range: NSRange(location: 0, length: (text as NSString).length)) != nil
    }

    // MARK: Haul JSON

    private struct JSONFile: Encodable {
        var format = LinkLists.jsonFormatName
        var version = 1
        var exported: String?
        var links: [LinkEntry]
    }

    /// Haul's list file: `{"format":"haul-links","version":1,"links":[{url,name,folder,queue,category,…}]}`; a bare
    /// array works too. Entries without a usable link are left out with a warning.
    public static func parseJSON(_ text: String) -> LinkImport {
        var warnings: [String] = []
        let t = stripJSONComments(trimStartBOM(text))
        let rawLinks: [Any]
        do {
            let object = try JSONSerialization.jsonObject(with: Data(t.utf8), options: [.fragmentsAllowed])
            if let array = object as? [Any] {
                rawLinks = array
            } else if let dict = object as? [String: Any] {
                if let f = dict["format"] as? String, f != jsonFormatName {
                    warnings.append("This file says it is \"\(f)\", not a Haul link list; reading it anyway.")
                }
                if let v = dict["version"] as? NSNumber, v.intValue > 1 {
                    warnings.append("This list was made by a newer Haul; some details may be left out.")
                }
                guard let links = dict["links"] as? [Any] else { throw ListError(message: "no \"links\"") }
                rawLinks = links
            } else {
                throw ListError(message: "not a list")
            }
        } catch {
            let reason = (error as? ListError)?.message ?? "not valid JSON"
            return LinkImport(links: [], warnings: ["This isn't a Haul link list (\(reason))."])
        }
        var result: [LinkEntry] = []
        var bad = 0
        let decoder = JSONDecoder()
        for raw in rawLinks {
            guard let dict = raw as? [String: Any],
                  let data = try? JSONSerialization.data(withJSONObject: lowerKeys(dict)),
                  var entry = try? decoder.decode(LinkEntry.self, from: data),
                  let url = LinkDetection.asWebLink(entry.url, allowSpaces: true) else { bad += 1; continue }
            entry.url = url.absoluteString
            result.append(entry)
        }
        if bad > 0 { warnings.append("\(bad) entr\(bad == 1 ? "y has" : "ies have") no usable web link and \(bad == 1 ? "was" : "were") left out.") }
        return LinkImport(links: result, warnings: warnings)
    }

    /// Haul's JSON list (indented, cookies and passwords left out). `exported` defaults to now.
    public static func toJSON(_ links: [LinkEntry], exported: Date = Date()) -> String {
        let file = JSONFile(exported: isoDate(exported), links: links.map(forExport))
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .withoutEscapingSlashes]
        guard let data = try? encoder.encode(file), let json = String(data: data, encoding: .utf8) else { return "{}" }
        // JSONEncoder writes "key" : value; .NET writes "key": value. Same JSON, but keep the files alike.
        return json.replacingOccurrences(of: "\" : ", with: "\": ")
    }

    // MARK: IDM .ef2

    /// IDM's export file (Tasks › Export › to IDM export file). Each link is a block:
    /// ```
    /// <
    /// https://example.com/file.zip
    /// referer: https://example.com/
    /// cookie: a=b
    /// User-Agent: Mozilla/5.0 …
    /// filename: file.zip
    /// username: …
    /// password: …
    /// postdata: …
    /// >
    /// ```
    /// Haul reads the link, referer, cookie, User-Agent and filename. Blocks with postdata (a form POST) are skipped:
    /// Haul only downloads with GET. Usernames/passwords are not imported; such links are imported with a warning.
    public static func parseEF2(_ text: String) -> LinkImport {
        var links: [LinkEntry] = []
        var warnings: [String] = []
        var withLogin = 0, withPost = 0, bad = 0
        let lines = text.replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n").components(separatedBy: "\n")
        var i = 0
        while i < lines.count {
            defer { i += 1 }
            if lines[i].trimmingCharacters(in: .whitespacesAndNewlines).trimmingBOM != "<" { continue }
            var url: String?, referer: String?, cookie: String?, agent: String?, filename: String?
            var login = false, post = false
            var j = i + 1
            while j < lines.count {
                let line = lines[j].trimmingCharacters(in: .whitespacesAndNewlines)
                if line == ">" { break }
                if line == "<" { j -= 1; break }   // missing ">": the next block starts
                defer { j += 1 }
                if line.isEmpty { continue }
                if url == nil && line.contains("://") { url = line; continue }
                guard let colon = line.firstIndex(of: ":"), colon > line.startIndex else { continue }
                let key = line[..<colon].trimmingCharacters(in: .whitespaces).lowercased()
                let value = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
                switch key {
                case "referer", "referrer": referer = blank(value)
                case "cookie": cookie = blank(value)
                case "user-agent": agent = blank(value)
                case "filename": filename = blank(value)
                case "username", "password": if !value.isEmpty { login = true }
                case "postdata": if !value.isEmpty { post = true }
                default: break
                }
            }
            i = j
            if post { withPost += 1; continue }
            guard let u = LinkDetection.asWebLink(url, allowSpaces: true) else { bad += 1; continue }
            if login { withLogin += 1 }
            links.append(LinkEntry(url: u.absoluteString, fileName: filename, referrer: referer, userAgent: agent, cookies: cookie))
        }
        if withPost > 0 { warnings.append("\(withPost) link(s) need a form to be sent (POST) and were left out: Haul can't download those.") }
        if withLogin > 0 { warnings.append("\(withLogin) link(s) had a user name and password in IDM; Haul doesn't import passwords, so those may fail.") }
        if bad > 0 { warnings.append("\(bad) entr\(bad == 1 ? "y" : "ies") had no usable link (only http, https, ftp and ftps work).") }
        return LinkImport(links: links, warnings: warnings)
    }

    /// Writes an .ef2 file IDM can import (link, referer, User-Agent, filename; CRLF; no cookies or passwords).
    public static func toEF2(_ links: [LinkEntry]) -> String {
        var s = ""
        for l in links.map(forExport) {
            s += "<\r\n" + oneLine(l.url) + "\r\n"
            if let r = blank(l.referrer) { s += "referer: " + oneLine(r) + "\r\n" }
            if let ua = blank(l.userAgent) { s += "User-Agent: " + oneLine(ua) + "\r\n" }
            if let f = blank(l.fileName) { s += "filename: " + oneLine(f) + "\r\n" }
            s += ">\r\n"
        }
        return s
    }

    // MARK: Text export

    /// One link per line (CRLF, so Windows Notepad shows it); with details, "link<TAB>name<TAB>folder" (read back by
    /// `parseText`).
    public static func toText(_ links: [LinkEntry], withDetails: Bool = false) -> String {
        var s = ""
        for l in links.map(forExport) {
            s += oneLine(l.url)
            if withDetails && (blank(l.fileName) != nil || blank(l.folder) != nil) {
                s += "\t" + oneLine(l.fileName ?? "").replacingOccurrences(of: "\t", with: " ")
                s += "\t" + oneLine(l.folder ?? "").replacingOccurrences(of: "\t", with: " ")
            }
            s += "\r\n"
        }
        return s
    }

    /// The list in the chosen format.
    public static func write(_ links: [LinkEntry], format: LinkListFormat, withDetails: Bool = true) -> String {
        switch format {
        case .json: return toJSON(links)
        case .ef2: return toEF2(links)
        case .text: return toText(links, withDetails: withDetails)
        }
    }

    // MARK: From and to the download list

    /// Download list rows as entries (queue by name, so they land in the same-named queue elsewhere; no passwords).
    public static func fromItems(_ items: [LinkListItem]) -> [LinkEntry] {
        items.map { i in
            LinkEntry(url: WebLink.withoutUserInfo(i.url),
                      fileName: i.isVideo ? nil : i.fileName,
                      folder: (i.folder ?? "").isEmpty ? nil : i.folder,
                      queue: i.queueName,
                      category: i.category,
                      referrer: i.referrer.map(WebLink.withoutUserInfo),
                      userAgent: i.userAgent,
                      size: i.size,
                      kind: i.isVideo ? "video" : nil,
                      quality: i.isVideo ? i.qualityID : nil,
                      title: i.isVideo ? i.title.map { LinkCredentials.redact($0) } : nil)
        }
    }

    /// Decides how each link is added (the Windows `AddToStore` without the store): each keeps its own name, folder,
    /// queue and category when it has them and they can be used here; otherwise `options` decide. Links already in
    /// the list (and duplicates within the list) are skipped when `skipExisting`; links that aren't http(s)/ftp(s)
    /// count as invalid.
    public static func plan(_ links: [LinkEntry], options: LinkAddOptions, context: LinkListContext) -> LinkAddPlan {
        var existing = options.skipExisting ? context.existingURLs : []
        var queuesToCreate: [String] = []
        if options.useSavedQueues && options.createMissingQueues {
            for l in links {
                guard let q = blank(l.queue) else { continue }
                if queue(named: q, in: context.queues) == nil && !queuesToCreate.contains(where: { $0.caseInsensitiveCompare(q) == .orderedSame }) {
                    queuesToCreate.append(q)
                }
            }
        }
        var adds: [PlannedLinkAdd] = []
        var skipped = 0, invalid = 0
        for l in links {
            guard let url = LinkDetection.asWebLink(l.url, allowSpaces: true) else { invalid += 1; continue }
            guard existing.insert(url.absoluteString).inserted else { skipped += 1; continue }
            var queueID = options.queueID
            var newQueue: String?
            if options.useSavedQueues, let qn = blank(l.queue) {
                if let q = queue(named: qn, in: context.queues) { queueID = q.id }
                else if let created = queuesToCreate.first(where: { $0.caseInsensitiveCompare(qn) == .orderedSame }) { queueID = nil; newQueue = created }
            }
            let folder = options.useSavedFolders ? savedFolder(l.folder, context: context, confirmed: options.confirmedFolders) ?? options.folder : options.folder
            var category = options.category
            if let c = blank(l.category), context.categories.contains(where: { $0.name.caseInsensitiveCompare(c) == .orderedSame }) {
                category = c
            }
            let video = l.kind?.lowercased() == "video"
            adds.append(PlannedLinkAdd(
                url: url.absoluteString, isVideo: video,
                fileName: video ? nil : blank(l.fileName),
                title: video ? blank(l.title) : nil,
                qualityID: video ? (blank(l.quality) ?? context.defaultQuality) : nil,
                folder: folder, category: category, queueID: queueID, newQueueName: newQueue, size: l.size, start: options.start,
                referrer: blank(l.referrer) ?? options.referrer, cookies: blank(l.cookies) ?? options.cookies,
                userAgent: blank(l.userAgent)))
        }
        return LinkAddPlan(adds: adds, skippedExisting: skipped, invalid: invalid, queuesToCreate: queuesToCreate)
    }

    static func queue(named nameOrID: String, in queues: [LinkListContext.Queue]) -> LinkListContext.Queue? {
        let n = nameOrID.trimmingCharacters(in: .whitespacesAndNewlines)
        return queues.first { $0.name.caseInsensitiveCompare(n) == .orderedSame } ?? queues.first { $0.id == n }
    }

    // MARK: Folders from a list

    /// A folder from a list as a clean full local path, or nil when it must not be used. Checked as text only: the
    /// disk (or network) is never touched here. Refused: UNC and device paths (`\\…`, `//…`), relative paths and
    /// Windows paths ("C:\…" on a Mac), "..", control characters, Windows Startup folders and the Mac's
    /// LaunchAgents/LaunchDaemons/Login Items folders (things there run by themselves).
    public static func cleanFolder(_ folder: String?) -> String? {
        guard let f = blank(folder) else { return nil }
        if f.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) { return nil }
        if f.hasPrefix("\\\\") || f.hasPrefix("//") || f.hasPrefix("\\??\\") || f.hasPrefix("\\/") || f.hasPrefix("/\\") { return nil }
        guard f.hasPrefix("/") else { return nil }
        if f.split(whereSeparator: { $0 == "/" || $0 == "\\" }).contains("..") { return nil }
        var full = (f as NSString).standardizingPath
        while full.count > 1 && full.hasSuffix("/") { full.removeLast() }
        let lower = full.lowercased() + "/"
        if lower.contains("/start menu/programs/startup") || (lower.contains("/startup/") && lower.contains("/start menu/")) { return nil }
        if lower.contains("/library/launchagents/") || lower.contains("/library/launchdaemons/") || lower.contains("/library/startupitems/")
            || lower.contains("/contents/library/loginitems/") { return nil }
        return full
    }

    /// Haul's download folder and every category folder: saved folders inside these are used without asking.
    static func safeRoots(_ context: LinkListContext) -> [String] {
        var roots: [String] = []
        func add(_ p: String?) { if let c = cleanFolder(p) { roots.append(c) } }
        add(context.downloadFolder)
        for c in context.categories {
            add(c.folder)
            add((context.downloadFolder as NSString).appendingPathComponent(c.name))
        }
        return roots
    }

    static func isInside(_ path: String, _ root: String) -> Bool {
        func norm(_ s: String) -> String {
            var t = s.replacingOccurrences(of: "\\", with: "/")
            while t.hasSuffix("/") { t.removeLast() }
            return t.lowercased() + "/"
        }
        return norm(path).hasPrefix(norm(root))
    }

    /// The saved folder to use for a link, or nil (then the chosen/default folder is used): inside a download
    /// folder, or confirmed by the user.
    public static func savedFolder(_ folder: String?, context: LinkListContext, confirmed: [String]) -> String? {
        guard let f = cleanFolder(folder) else { return nil }
        if safeRoots(context).contains(where: { isInside(f, $0) }) { return f }
        return confirmed.contains { cleanFolder($0).map { $0.caseInsensitiveCompare(f) == .orderedSame } ?? false } ? f : nil
    }

    /// Folders named in the list that are outside Haul's download folders but are existing local folders: the UI
    /// lists them and asks before using them (pass the accepted ones as `LinkAddOptions.confirmedFolders`). Only paths
    /// that passed the text checks are looked up on disk.
    public static func foldersNeedingConfirmation(_ links: [LinkEntry], context: LinkListContext) -> [String] {
        let roots = safeRoots(context)
        var result: [String] = []
        for l in links {
            guard let f = cleanFolder(l.folder), !result.contains(where: { $0.caseInsensitiveCompare(f) == .orderedSame }) else { continue }
            if roots.contains(where: { isInside(f, $0) }) { continue }
            var isDir: ObjCBool = false
            if FileManager.default.fileExists(atPath: f, isDirectory: &isDir), isDir.boolValue { result.append(f) }
        }
        return result
    }

    // MARK: Helpers

    static func forExport(_ e: LinkEntry) -> LinkEntry {
        var x = e
        x.url = WebLink.withoutUserInfo(e.url)
        x.referrer = e.referrer.map(WebLink.withoutUserInfo)
        x.title = e.title.map { LinkCredentials.redact($0) }   // older lists used the link (with its login) as title
        x.fileName = e.fileName.map { LinkCredentials.redact($0) }
        x.cookies = nil
        return x
    }

    static func blank(_ s: String?) -> String? {
        guard let t = s?.trimmingCharacters(in: .whitespacesAndNewlines), !t.isEmpty else { return nil }
        return t
    }

    static func oneLine(_ s: String) -> String {
        s.replacingOccurrences(of: "\r", with: " ").replacingOccurrences(of: "\n", with: " ").trimmingCharacters(in: .whitespacesAndNewlines)
    }

    static func short(_ s: String, _ max: Int) -> String { s.count <= max ? s : String(s.prefix(max - 3)) + "…" }

    static func trimStartBOM(_ text: String) -> String {
        String(text.drop(while: { $0 == "\u{FEFF}" || $0 == " " || $0 == "\t" || $0 == "\r" || $0 == "\n" || $0 == "\r\n" }))
    }

    struct ListError: Error { let message: String }

    /// Keys in lower case, so "URL" or "Name" read like "url"/"name" (.NET reads case-insensitively).
    static func lowerKeys(_ dict: [String: Any]) -> [String: Any] {
        let canonical = ["url": "url", "name": "name", "folder": "folder", "queue": "queue", "category": "category",
                         "referrer": "referrer", "useragent": "userAgent", "size": "size", "kind": "kind", "quality": "quality", "title": "title"]
        var out: [String: Any] = [:]
        for (k, v) in dict where !(v is NSNull) {
            let key = canonical[k.lowercased()] ?? k
            if out[key] == nil { out[key] = v }
        }
        return out
    }

    /// Removes // and /* */ comments outside strings and trailing commas (the .NET reader allows both).
    static func stripJSONComments(_ text: String) -> String {
        var out = ""
        let c = Array(text)
        var i = 0
        var inString = false
        while i < c.count {
            let ch = c[i]
            if inString {
                out.append(ch)
                if ch == "\\" && i + 1 < c.count { out.append(c[i + 1]); i += 2; continue }
                if ch == "\"" { inString = false }
                i += 1
                continue
            }
            if ch == "\"" { inString = true; out.append(ch); i += 1; continue }
            if ch == "/" && i + 1 < c.count && c[i + 1] == "/" {
                while i < c.count && c[i] != "\n" && c[i] != "\r\n" { i += 1 }
                continue
            }
            if ch == "/" && i + 1 < c.count && c[i + 1] == "*" {
                i += 2
                while i + 1 < c.count && !(c[i] == "*" && c[i + 1] == "/") { i += 1 }
                i += 2
                continue
            }
            if ch == "," {
                var k = i + 1
                while k < c.count && c[k].isWhitespace { k += 1 }
                if k < c.count && (c[k] == "]" || c[k] == "}") { i += 1; continue }
            }
            out.append(ch)
            i += 1
        }
        return out
    }

    static func decodeText(_ data: Data) -> String {
        let b = [UInt8](data.prefix(3))
        if b.count >= 2 && b[0] == 0xFF && b[1] == 0xFE { return String(data: data.dropFirst(2), encoding: .utf16LittleEndian) ?? "" }
        if b.count >= 2 && b[0] == 0xFE && b[1] == 0xFF { return String(data: data.dropFirst(2), encoding: .utf16BigEndian) ?? "" }
        if b.count >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF { return String(decoding: data.dropFirst(3), as: UTF8.self) }
        return String(decoding: data, as: UTF8.self)
    }

    static func isoDate(_ date: Date) -> String {
        let f = ISO8601DateFormatter()
        f.timeZone = .current
        f.formatOptions = [.withInternetDateTime]
        return f.string(from: date)
    }
}

private extension String {
    var trimmingBOM: String { String(drop(while: { $0 == "\u{FEFF}" })) }
}
