import AppKit
import Foundation
import HaulCore
import UniformTypeIdentifiers

// Non-UI glue between HaulCore's link lists / grabber and the app's DownloadStore: adding many links at once,
// the pick list's rows and filter, exporting, the grabber's fetcher and the scheduled grabber projects.

// MARK: - Pick list rows and filter

/// One link in a pick list (batch, imported list, grabber results, a page's links), with its tick box.
struct PickRow: Identifiable, Equatable {
    /// Index in the list (rows are only ever replaced all at once).
    let id: Int
    var entry: LinkEntry
    var ticked = true
    /// The link's text on the page (or the image's alt text).
    var text: String?
    /// Grabber: the page it was found on.
    var foundOn: String?
    /// File name shown: the entry's own, else the last part of the link.
    let name: String
    /// Lower-case extension without the dot ("" when none).
    let ext: String

    init(id: Int, entry: LinkEntry, text: String? = nil, foundOn: String? = nil) {
        self.id = id
        self.entry = entry
        self.text = text
        self.foundOn = foundOn
        let fromLink = LinkDetection.asWebLink(entry.url, allowSpaces: true).map { WebLink.unescape(WebLink.path($0).split(separator: "/").last.map(String.init) ?? "") } ?? ""
        let n = entry.fileName?.isEmpty == false ? entry.fileName! : fromLink
        name = n.isEmpty ? entry.url : n
        ext = FileTypes.extensionOf(n)
    }

    var sizeText: String { entry.size.map { Format.bytes($0) } ?? "" }

    /// Everything the text filter searches.
    var searchable: String { [entry.url, entry.fileName, text].compactMap { $0 }.joined(separator: " ") }
}

/// The pick list's file type drop-down (Windows `TypeFilters`).
enum PickTypeFilter: String, CaseIterable, Identifiable {
    case all, pictures, audio, video, documents, archives, programs
    var id: String { rawValue }

    var title: String {
        switch self {
        case .all: return "All types"
        case .pictures: return "Pictures"
        case .audio: return "Music and audio"
        case .video: return "Video"
        case .documents: return "Documents"
        case .archives: return "Archives"
        case .programs: return "Programs"
        }
    }

    var extensions: [String]? {
        switch self {
        case .all: return nil
        case .pictures: return FileTypes.images
        case .audio: return FileTypes.audio
        case .video: return FileTypes.video
        case .documents: return FileTypes.documents
        case .archives: return FileTypes.archives
        case .programs: return FileTypes.programs
        }
    }
}

enum PickFilter {
    /// Passes the type drop-down and the text box (any of its words, e.g. "zip, pdf" or "/files/"; a word that is
    /// an extension matches the type).
    static func shown(_ row: PickRow, type: PickTypeFilter, text: String) -> Bool {
        if let types = type.extensions, !types.contains(row.ext) { return false }
        let words = text.split(whereSeparator: { $0 == "," || $0 == ";" || $0 == " " }).map(String.init)
        if words.isEmpty { return true }
        let hay = row.searchable
        return words.contains { w in
            hay.range(of: w, options: .caseInsensitive) != nil
                || row.ext == w.drop(while: { $0 == "*" }).drop(while: { $0 == "." }).lowercased()
        }
    }
}

// MARK: - Adding links to the download list

/// What adding a list of links did.
struct LinkAddSummary {
    var added = 0
    var skippedExisting = 0
    var invalid = 0
    /// Files that already existed on disk and were skipped (Settings › When a file already exists = Skip).
    var skippedOnDisk = 0
    /// The links added (text form as planned), for grabber projects.
    var addedURLs: [String] = []

    /// "Added 3 downloads. 1 was already in the list and was left out."
    func message(start: Bool) -> String {
        var lines = ["Added \(added.formatted()) download\(added == 1 ? "" : "s")."]
        if skippedExisting > 0 { lines.append("\(skippedExisting.formatted()) \(skippedExisting == 1 ? "was" : "were") already in the list and \(skippedExisting == 1 ? "was" : "were") left out.") }
        if invalid > 0 { lines.append("\(invalid.formatted()) couldn't be used (not http, https, ftp or ftps links).") }
        if skippedOnDisk > 0 { lines.append("\(skippedOnDisk.formatted()) already exist in the folder and were skipped.") }
        if !start && added > 0 { lines.append("They wait in the queue until you start it.") }
        return lines.joined(separator: " ")
    }
}

@MainActor
enum LinkAdder {
    /// Haul's queues, categories and folders, for `LinkLists.plan`.
    static func context() -> LinkListContext {
        let sorted = Prefs.d.bool(forKey: Prefs.sortIntoFolders)
        let base = Prefs.folder
        return LinkListContext(
            existingURLs: Set(DownloadStore.shared.items.map(\.url.absoluteString)),
            queues: QueueStore.shared.queues.map { .init(id: $0.id, name: $0.name) },
            categories: FileCategory.allCases.map { .init(name: $0.title, folder: sorted ? base.appendingPathComponent($0.title).path : nil) },
            downloadFolder: base.path,
            defaultQuality: Prefs.d.string(forKey: Prefs.defaultQuality) ?? "1080")
    }

    /// Settings › "When a file already exists", but never a question per file: "Ask" saves under a new name.
    static var batchExistsChoice: FileExistsChoice { .fromSettings }

    /// Most nameless links whose name is asked from the server before adding (more would hammer the site; the rest
    /// are named from the link).
    static let probeLimit = 20

    /// Plans (`LinkLists.plan`) and adds the links: queues named in the list are created when asked, each link gets
    /// its referrer, cookies and user agent as headers, and passwords in links go to the Keychain
    /// (`NetworkSettings.storableLink`), never into downloads.json.
    static func add(_ entries: [LinkEntry], options: LinkAddOptions) async -> LinkAddSummary {
        let plan = LinkLists.plan(entries, options: options, context: context())
        var summary = LinkAddSummary(skippedExisting: plan.skippedExisting, invalid: plan.invalid)
        var createdQueues: [String: String] = [:]
        for name in plan.queuesToCreate { createdQueues[name.lowercased()] = QueueStore.shared.add(name: name).id }

        // Names from the server for a few nameless files (Content-Disposition), a few at a time.
        let nameless = plan.adds.filter { !$0.isVideo && ($0.fileName ?? "").isEmpty }
        var probedNames: [String: String] = [:]
        if !nameless.isEmpty && nameless.count <= probeLimit {
            probedNames = await withTaskGroup(of: (String, String?).self) { group in
                var results: [String: String] = [:]
                var next = 0
                func launch() {
                    guard next < nameless.count else { return }
                    let add = nameless[next]
                    next += 1
                    let headers = headers(for: add)
                    group.addTask {
                        guard let url = URL(string: add.url),
                              let info = try? await Prober.probe(url: url, headers: headers, timeout: 10),
                              info.mimeType != "text/html" else { return (add.url, nil) }
                        return (add.url, info.suggestedFilename)
                    }
                }
                for _ in 0..<4 { launch() }
                for await (url, name) in group {
                    if let name { results[url] = name }
                    launch()
                }
                return results
            }
        }

        let store = DownloadStore.shared
        let exists = batchExistsChoice
        for add in plan.adds {
            guard let parsed = URL(string: add.url) else { summary.invalid += 1; continue }
            let folder = add.folder.map { URL(fileURLWithPath: $0, isDirectory: true) } ?? Prefs.folder
            let queue = add.newQueueName.flatMap { createdQueues[$0.lowercased()] } ?? add.queueID
            let headers = headers(for: add)
            if add.isVideo {
                // A password in the link to the Keychain (files: `addFile` does it once it's sure to add).
                guard let url = try? NetworkSettings.shared.storableLink(parsed) else {
                    NetworkSettings.reportKeychainFailure()
                    summary.invalid += 1
                    continue
                }
                store.addMedia(url: url, title: add.title ?? url.absoluteString, option: nil,
                               qualityID: add.qualityID ?? (Prefs.d.string(forKey: Prefs.defaultQuality) ?? "1080"),
                               folder: folder, thumbnail: nil, headers: headers, start: add.start, queueID: queue)
            } else {
                let url = parsed
                let raw = add.fileName ?? probedNames[add.url] ?? nameFromLink(url)
                let name = FileNames.sanitize(raw)
                guard store.addFile(url: url, name: name, folder: folder, headers: headers, start: add.start,
                                    queueID: queue, ifExists: exists) != nil else {
                    summary.skippedOnDisk += 1
                    continue
                }
            }
            summary.added += 1
            summary.addedURLs.append(add.url)
        }
        return summary
    }

    nonisolated static func headers(for add: PlannedLinkAdd) -> [String: String] {
        var h: [String: String] = [:]
        if let r = add.referrer, !r.isEmpty { h["Referer"] = r }
        if let c = add.cookies, !c.isEmpty { h["Cookie"] = c }
        if let ua = add.userAgent, !ua.isEmpty { h["User-Agent"] = ua }
        return h
    }

    /// The link's last path part, unescaped ("download" when there is none).
    static func nameFromLink(_ url: URL) -> String {
        let last = WebLink.unescape(WebLink.path(url).split(separator: "/").last.map(String.init) ?? "")
        return last.isEmpty ? "download" : last
    }

    /// Asks before using folders from a list that are outside Haul's download folders (Windows' Yes/No/Cancel).
    /// Returns the folders the user accepted, or nil when they cancelled.
    static func confirmOutsideFolders(_ entries: [LinkEntry]) -> [String]? {
        let outside = LinkLists.foldersNeedingConfirmation(entries, context: context())
        guard !outside.isEmpty else { return [] }
        let alert = NSAlert()
        alert.alertStyle = .warning
        alert.messageText = "This list wants to save files in folders outside your download folders"
        alert.informativeText = outside.prefix(10).map { "• " + $0 }.joined(separator: "\n")
            + (outside.count > 10 ? "\n…and \(outside.count - 10) more" : "")
            + "\n\nOnly use them if you trust where this list came from. Otherwise those files go to your download folder."
        alert.addButton(withTitle: "Use Download Folder")
        alert.addButton(withTitle: "Use These Folders")
        alert.addButton(withTitle: "Cancel")
        switch alert.runModal() {
        case .alertFirstButtonReturn: return []
        case .alertSecondButtonReturn: return outside
        default: return nil
        }
    }
}

// MARK: - Export

/// What Tasks › Export List… exports: the selected downloads, else the queue shown, else all.
@MainActor
final class MainWindowState {
    static let shared = MainWindowState()
    var selection = Set<UUID>()
    var queueID: String?

    func exportCandidates() -> [DownloadItem] {
        let items = DownloadStore.shared.items
        let selected = items.filter { selection.contains($0.id) }
        if !selected.isEmpty { return selected }
        if let q = queueID { return items.filter { $0.queueKey == q } }
        return items
    }
}

@MainActor
enum ListExport {
    enum Kind: Int, CaseIterable {
        case json, text, textDetails, ef2
        var title: String {
            switch self {
            case .json: return "Haul list, to open in Haul on another Mac or PC (.json)"
            case .text: return "Text, one link per line (.txt)"
            case .textDetails: return "Text with names and folders (.txt)"
            case .ef2: return "IDM export file (.ef2)"
            }
        }
        var ext: String { self == .json ? "json" : self == .ef2 ? "ef2" : "txt" }
    }

    /// Download rows as list entries (queue by name, no cookies or passwords).
    static func entries(_ items: [DownloadItem]) -> [LinkEntry] {
        let queues = QueueStore.shared
        return LinkLists.fromItems(items.map { i in
            LinkListItem(url: i.url.absoluteString, isVideo: i.kind == .media, fileName: i.kind == .file ? i.fileName : nil,
                         folder: i.folder.path, queueName: queues.name(of: i.queueKey), category: i.category.title,
                         referrer: i.headers["Referer"], userAgent: i.headers["User-Agent"], size: i.total,
                         qualityID: i.qualityID, title: i.kind == .media ? i.title : nil)
        })
    }

    static func text(_ entries: [LinkEntry], kind: Kind) -> String {
        switch kind {
        case .json: return LinkLists.toJSON(entries)
        case .text: return LinkLists.toText(entries)
        case .textDetails: return LinkLists.toText(entries, withDetails: true)
        case .ef2: return LinkLists.toEF2(entries.filter { $0.kind != "video" })
        }
    }

    /// Asks where and in which format, then writes the list.
    static func run(_ items: [DownloadItem]) {
        guard !items.isEmpty else {
            Alerts.info("There are no downloads to export. Select some in the list first, or choose a queue that has downloads.")
            return
        }
        let panel = NSSavePanel()
        panel.title = "Export \(items.count.formatted()) download\(items.count == 1 ? "" : "s")"
        let formatter = DateFormatter()
        formatter.dateFormat = "yyyy-MM-dd"
        panel.nameFieldStringValue = "Haul links \(formatter.string(from: Date())).json"
        panel.canCreateDirectories = true
        let chooser = FormatChooser(panel: panel)
        panel.accessoryView = chooser.view
        panel.allowedContentTypes = [UTType(filenameExtension: "json") ?? .json]
        NSApp.activate(ignoringOtherApps: true)
        guard panel.runModal() == .OK, let url = panel.url else { return }
        let kind = chooser.kind
        do {
            try Data(text(entries(items), kind: kind).utf8).write(to: url, options: .atomic)
        } catch {
            Alerts.warn("Haul couldn't save the list.\n\n\(error.localizedDescription)")
        }
    }

    /// The format pop-up under the save panel; switching it changes the file's extension.
    @MainActor private final class FormatChooser: NSObject {
        let view: NSView
        private let popup = NSPopUpButton(frame: .zero, pullsDown: false)
        private weak var panel: NSSavePanel?
        var kind: Kind { Kind(rawValue: popup.indexOfSelectedItem) ?? .json }

        init(panel: NSSavePanel) {
            self.panel = panel
            let label = NSTextField(labelWithString: "Format:")
            popup.addItems(withTitles: Kind.allCases.map(\.title))
            let stack = NSStackView(views: [label, popup])
            stack.orientation = .horizontal
            stack.edgeInsets = NSEdgeInsets(top: 8, left: 12, bottom: 8, right: 12)
            view = stack
            super.init()
            popup.target = self
            popup.action = #selector(changed)
        }

        @objc private func changed() {
            guard let panel else { return }
            let ext = kind.ext
            panel.allowedContentTypes = [UTType(filenameExtension: ext) ?? .plainText]
            let base = (panel.nameFieldStringValue as NSString).deletingPathExtension
            panel.nameFieldStringValue = base + "." + ext
        }
    }
}

/// Short message boxes.
@MainActor
enum Alerts {
    static func info(_ text: String) { show(text, style: .informational) }
    static func warn(_ text: String) { show(text, style: .warning) }

    private static func show(_ text: String, style: NSAlert.Style) {
        let alert = NSAlert()
        alert.alertStyle = style
        alert.messageText = "Haul"
        alert.informativeText = text
        NSApp.activate(ignoringOtherApps: true)
        alert.runModal()
    }

    /// A one-line question; nil when cancelled or left empty.
    static func ask(_ title: String, prompt: String, initial: String) -> String? {
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = prompt
        let field = NSTextField(frame: NSRect(x: 0, y: 0, width: 320, height: 24))
        field.stringValue = initial
        alert.accessoryView = field
        alert.addButton(withTitle: "OK")
        alert.addButton(withTitle: "Cancel")
        alert.window.initialFirstResponder = field
        NSApp.activate(ignoringOtherApps: true)
        guard alert.runModal() == .alertFirstButtonReturn else { return nil }
        let text = field.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        return text.isEmpty ? nil : text
    }

    static func confirm(_ text: String, button: String) -> Bool {
        let alert = NSAlert()
        alert.messageText = text
        alert.addButton(withTitle: button)
        alert.addButton(withTitle: "Cancel")
        NSApp.activate(ignoringOtherApps: true)
        return alert.runModal() == .alertFirstButtonReturn
    }
}

// MARK: - Site grabber: network and scheduled projects

/// The grabber's way to the web: `URLSessionPageFetcher` with Settings › Network's proxy (`NetworkConfig.current`),
/// plus the saved site login (Settings › Site logins) as a Basic `Authorization` header on that site's own pages
/// (https only unless the login allows unencrypted connections; dropped by the fetcher when a redirect leaves the
/// origin).
final class AppPageFetcher: PageFetcher, @unchecked Sendable {
    private let inner: URLSessionPageFetcher
    private let network: NetworkConfig
    private let lock = NSLock()
    private var cache: [String: String?] = [:]

    init(startURL: URL, timeout: TimeInterval = 30) {
        let network = NetworkConfig.current
        self.network = network
        inner = URLSessionPageFetcher(timeout: timeout) { config in network.apply(to: config, for: startURL) }
    }

    func fetch(_ request: GrabberRequest) async throws -> GrabberResponse {
        var r = request
        if !r.headers.keys.contains(where: { $0.caseInsensitiveCompare("Authorization") == .orderedSame }),
           let auth = authorization(for: r.url) {
            r.headers["Authorization"] = auth
        }
        if !r.headers.keys.contains(where: { $0.caseInsensitiveCompare("User-Agent") == .orderedSame }),
           let ua = network.effectiveUserAgent {
            r.headers["User-Agent"] = ua
        }
        return try await inner.fetch(r)
    }

    private func authorization(for url: URL) -> String? {
        guard let login = network.savedLogin(for: url) else { return nil }
        lock.lock()
        if let cached = cache[login.account] { lock.unlock(); return cached }
        lock.unlock()
        var value: String?
        if let c = network.credential(for: url), !c.user.isEmpty {
            value = "Basic " + Data("\(c.user):\(c.password)".utf8).base64EncodedString()
        }
        lock.lock()
        cache[login.account] = value
        lock.unlock()
        return value
    }
}

/// The download list as grabber projects see it.
struct StoreGrabberList: GrabberDownloadList {
    func existingURLs() async -> Set<String> {
        await MainActor.run { Set(DownloadStore.shared.items.map(\.url.absoluteString)) }
    }

    func add(_ links: [LinkEntry], to target: GrabberAddTarget) async -> [String] {
        await LinkAdder.add(links, options: LinkAddOptions(
            folder: target.folder, queueID: target.queueID, category: target.category,
            useSavedFolders: false, useSavedQueues: false, skipExisting: true, start: target.start)).addedURLs
    }
}

/// Saved grabber projects and their schedule: one `GrabberProjects` for windows and the tick (so a project isn't run
/// twice), checked about once a minute from launch.
@MainActor
final class GrabberService: ObservableObject {
    static let shared = GrabberService()

    let projects = GrabberProjects(newGrabber: { options in
        try SiteGrabber(options: options, fetcher: AppPageFetcher(startURL: options.startURL, timeout: options.requestTimeout))
    })
    /// Changes whenever projects are saved, renamed, deleted or run (views reload `list`).
    @Published private(set) var revision = 0
    @Published private(set) var running = Set<String>()
    private var timer: Timer?
    private var ticking = false

    private init() {
        projects.onRunFinished { run in
            Task { @MainActor in GrabberService.shared.finished(run) }
        }
    }

    var list: [GrabberProject] { projects.list() }

    func changed() { revision += 1 }

    func start() {
        guard timer == nil else { return }
        let t = Timer(timeInterval: 60, repeats: true) { _ in
            Task { @MainActor in GrabberService.shared.tick() }
        }
        RunLoop.main.add(t, forMode: .common)
        timer = t
        // A first look shortly after launch (projects due while the Mac was off get their one catch-up run).
        DispatchQueue.main.asyncAfter(deadline: .now() + 15) { GrabberService.shared.tick() }
    }

    private func tick() {
        guard !ticking else { return }
        ticking = true
        Task { @MainActor in
            let due = projects.dueProjects(Date())
            running.formUnion(due.map(\.id))
            _ = await projects.tick(now: Date(), list: StoreGrabberList())
            ticking = false
        }
    }

    /// Runs a saved project now, as the schedule would (new files only).
    func runNow(_ project: GrabberProject) {
        guard !projects.isRunning(project.id) else { return }
        running.insert(project.id)
        Task { @MainActor in _ = await projects.run(project, list: StoreGrabberList()) }
    }

    private func finished(_ run: GrabberProjectRun) {
        running.remove(run.projectID)
        changed()
        guard run.added > 0 || run.error != nil else { return }
        DownloadStore.shared.notify(title: "Grabber project “\(run.projectName)”", body: run.summary)
    }
}
