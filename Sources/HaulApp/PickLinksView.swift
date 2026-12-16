import AppKit
import HaulCore
import SwiftUI

/// The pick list shared by Add Batch Download, Import List, the site grabber's results and the browser's
/// "Download all links on this page": links with tick boxes, a type and text filter, Select All/None (on what is
/// shown), folder, queue, and Add to Queue / Add and Start. Only links that are ticked **and shown** are added.
@MainActor
final class PickListModel: ObservableObject {
    @Published var rows: [PickRow] = []
    @Published var typeFilter = PickTypeFilter.all
    @Published var filterText = ""
    /// Empty = Haul's download folder.
    @Published var folder = ""
    @Published var queueID = DownloadQueue.mainID
    @Published var skipExisting = true
    /// Imported Haul lists: use the folder and queue saved with each link.
    @Published var useSaved = false
    @Published var adding = false
    /// Lines shown above the list (where the links came from, warnings).
    @Published var notes: [String] = []
    /// Show the "Use the folder and queue saved with each link" box (imported lists).
    var offersSavedChoices = false
    /// Show the grabber's columns (size, found on).
    var grabberColumns = false
    /// Called after links were added (the grabber records the run in its project); then the window closes.
    var onAdded: ((LinkAddSummary) -> Void)?
    /// Closes the window.
    var close: (() -> Void)?

    func setEntries(_ entries: [LinkEntry], texts: [String: String] = [:], foundOn: [String: String] = [:]) {
        rows = entries.enumerated().map { i, e in PickRow(id: i, entry: e, text: texts[e.url], foundOn: foundOn[e.url]) }
    }

    var visible: [PickRow] { rows.filter { PickFilter.shown($0, type: typeFilter, text: filterText) } }

    /// The links that will be added: ticked and passing the filter.
    var chosen: [LinkEntry] { visible.filter(\.ticked).map(\.entry) }

    func ticked(_ id: Int) -> Binding<Bool> {
        Binding(get: { [weak self] in self?.rows[safe: id]?.ticked ?? false },
                set: { [weak self] v in if let self, self.rows.indices.contains(id) { self.rows[id].ticked = v } })
    }

    func select(_ on: Bool) {
        let shown = Set(visible.map(\.id))
        for i in rows.indices where shown.contains(i) { rows[i].ticked = on }
    }

    var summary: String {
        let shown = visible
        let ticked = shown.filter(\.ticked).count
        var s = "\(rows.count.formatted()) link\(rows.count == 1 ? "" : "s")"
        if shown.count < rows.count { s += ", \(shown.count.formatted()) shown by the filter (only those are added)" }
        return s + " · \(ticked.formatted()) ticked"
    }

    func add(start: Bool) {
        let entries = chosen
        guard !entries.isEmpty else { return Alerts.info("Tick at least one link.") }
        let folderText = folder.trimmingCharacters(in: .whitespacesAndNewlines)
        var folderPath: String?
        if !folderText.isEmpty {
            let path = (folderText as NSString).expandingTildeInPath
            do { try FileManager.default.createDirectory(atPath: path, withIntermediateDirectories: true) } catch {
                return Alerts.warn("Haul can't save to that folder. Please choose another one.")
            }
            folderPath = path
        }
        let saved = offersSavedChoices && useSaved
        var confirmed: [String] = []
        if saved && folderPath == nil {
            guard let ok = LinkAdder.confirmOutsideFolders(entries) else { return }
            confirmed = ok
        }
        let options = LinkAddOptions(folder: folderPath, queueID: queueID, useSavedFolders: saved && folderPath == nil,
                                     confirmedFolders: confirmed, useSavedQueues: saved, createMissingQueues: saved,
                                     skipExisting: skipExisting, start: start)
        adding = true
        Task { @MainActor in
            let result = await LinkAdder.add(entries, options: options)
            adding = false
            onAdded?(result)
            if result.skippedExisting > 0 || result.invalid > 0 || result.skippedOnDisk > 0 || result.added == 0 {
                Alerts.info(result.message(start: start))
            }
            close?()
        }
    }

    func chooseFolder() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.canCreateDirectories = true
        panel.prompt = "Choose"
        panel.message = "Choose where to save"
        panel.directoryURL = folder.isEmpty ? Prefs.folder : URL(fileURLWithPath: (folder as NSString).expandingTildeInPath)
        if panel.runModal() == .OK, let url = panel.url { folder = url.path }
    }
}

extension Array {
    subscript(safe i: Int) -> Element? { indices.contains(i) ? self[i] : nil }
}

/// The list with its filter row (no folder/queue/buttons).
struct PickListSection: View {
    @ObservedObject var model: PickListModel

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Picker("Show", selection: $model.typeFilter) {
                    ForEach(PickTypeFilter.allCases) { Text($0.title).tag($0) }
                }
                .frame(width: 210)
                TextField("Filter: words or extensions, e.g. zip, pdf", text: $model.filterText)
                    .textFieldStyle(.roundedBorder)
                    .help("Only links containing one of these words or extensions, e.g. zip, pdf or /downloads/")
                Button("Select All") { model.select(true) }
                Button("Select None") { model.select(false) }
            }
            Table(model.visible) {
                TableColumn("") { row in
                    Toggle("", isOn: model.ticked(row.id)).labelsHidden()
                }
                .width(24)
                TableColumn("Name") { row in
                    Text(row.name).lineLimit(1).truncationMode(.middle).help(row.entry.url)
                }
                .width(min: 140, ideal: 220)
                TableColumn("Type") { row in Text(row.ext.uppercased()) }
                    .width(min: 36, ideal: 50, max: 70)
                TableColumn("Size") { row in Text(row.sizeText).monospacedDigit() }
                    .width(min: 40, ideal: 70, max: 100)
                TableColumn(model.grabberColumns ? "Found on" : "Link") { row in
                    let detail = model.grabberColumns ? (row.foundOn ?? "") : (row.text.map { "\($0) — \(row.entry.url)" } ?? row.entry.url)
                    Text(detail).lineLimit(1).truncationMode(.middle).foregroundStyle(.secondary).help(detail)
                }
            }
            Text(model.summary).font(.caption).foregroundStyle(.secondary)
        }
    }
}

/// Folder, queue, options and the Add buttons.
struct PickAddBar: View {
    @ObservedObject var model: PickListModel
    @ObservedObject private var queues = QueueStore.shared
    var disabled = false

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text("Save to").frame(width: 56, alignment: .leading)
                TextField("Haul's download folder", text: $model.folder).textFieldStyle(.roundedBorder)
                    .help("Leave empty to use Haul's download folder (sorted by type if that's on in Settings).")
                Button("Choose…") { model.chooseFolder() }
            }
            HStack {
                Text("Queue").frame(width: 56, alignment: .leading)
                Picker("Queue", selection: $model.queueID) {
                    ForEach(queues.queues) { Text($0.name).tag($0.id) }
                }
                .labelsHidden()
                .frame(width: 200)
                Toggle("Leave out links that are already in Haul's list", isOn: $model.skipExisting)
            }
            if model.offersSavedChoices {
                Toggle("Use the folder and queue saved with each link (Haul lists)", isOn: $model.useSaved)
                    .help("Folders inside your download folders are used as they are; Haul asks before using any other folder.")
            }
            HStack {
                if model.adding { ProgressView().controlSize(.small); Text("Adding…").foregroundStyle(.secondary) }
                Spacer()
                Button("Cancel") { model.close?() }.keyboardShortcut(.cancelAction)
                Button("Add to Queue") { model.add(start: false) }
                    .help("Add them waiting; they start when the queue starts (Start Queue, or the scheduler).")
                Button("Add and Start") { model.add(start: true) }
                    .keyboardShortcut(.defaultAction)
                    .help("Add them and start downloading (a few at a time, as set in Settings).")
            }
            .disabled(disabled || model.adding)
        }
    }
}

/// The whole pick-links window (import, a page's links).
struct PickLinksView: View {
    @ObservedObject var model: PickListModel

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            ForEach(Array(model.notes.enumerated()), id: \.offset) { _, line in
                Text(line).font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
            PickListSection(model: model)
            Divider()
            PickAddBar(model: model, disabled: model.chosen.isEmpty)
        }
        .padding(16)
        .frame(minWidth: 640, minHeight: 460)
    }
}

// MARK: - Windows

/// Opens Haul's task windows (batch, pick links, grabber, grabber projects) as plain NSWindows hosting SwiftUI, so
/// several can be open at once with their own data.
@MainActor
enum TaskWindows {
    private static var open: [NSWindow] = []
    private static var delegates: [ObjectIdentifier: WindowCloser] = [:]

    @discardableResult
    static func show<V: View>(_ title: String, size: NSSize, id: String? = nil, _ view: V) -> NSWindow {
        if let id, let existing = open.first(where: { $0.identifier?.rawValue == id }) {
            existing.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps: true)
            return existing
        }
        let window = NSWindow(contentRect: NSRect(origin: .zero, size: size),
                              styleMask: [.titled, .closable, .resizable, .miniaturizable], backing: .buffered, defer: false)
        window.title = title
        window.isReleasedWhenClosed = false
        if let id { window.identifier = NSUserInterfaceItemIdentifier(id) }
        window.contentViewController = NSHostingController(rootView: view.environmentObject(DownloadStore.shared))
        window.setContentSize(size)
        window.center()
        let closer = WindowCloser()
        window.delegate = closer
        delegates[ObjectIdentifier(window)] = closer
        open.append(window)
        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
        return window
    }

    fileprivate static func closed(_ window: NSWindow) {
        open.removeAll { $0 === window }
        delegates[ObjectIdentifier(window)] = nil
    }

    private final class WindowCloser: NSObject, NSWindowDelegate {
        func windowWillClose(_ notification: Notification) {
            guard let w = notification.object as? NSWindow else { return }
            MainActor.assumeIsolated { TaskWindows.closed(w) }
        }
    }

    /// Shows a pick list in its own window; the model's close button closes it.
    static func showPickList(_ model: PickListModel, title: String) {
        let window = show(title, size: NSSize(width: 820, height: 600), PickLinksView(model: model))
        model.close = { [weak window] in window?.close() }
    }

    // MARK: Tasks menu

    static func openBatch() {
        let model = BatchModel()
        let window = show("Add Batch Download", size: NSSize(width: 820, height: 680), BatchView(model: model))
        model.pick.close = { [weak window] in window?.close() }
    }

    /// Tasks › Import List…: a text file, a Haul .json list or an IDM .ef2 file, shown in a pick list.
    static func importList() {
        let panel = NSOpenPanel()
        panel.title = "Import a List of Links"
        panel.message = "A text file (one link per line), a Haul list (.json) or an IDM export file (.ef2)"
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false
        NSApp.activate(ignoringOtherApps: true)
        guard panel.runModal() == .OK, let url = panel.url else { return }
        let size = (try? FileManager.default.attributesOfItem(atPath: url.path)[.size] as? Int64) ?? 0
        guard size <= 50_000_000 else { return Alerts.warn("That file is too big to be a list of links (over 50 MB).") }
        let imported: LinkImport
        do { imported = try LinkLists.readFile(url.path) } catch {
            return Alerts.warn("Haul couldn't read “\(url.lastPathComponent)”.\n\n\(error.localizedDescription)")
        }
        guard !imported.links.isEmpty else {
            return Alerts.info("No links found in “\(url.lastPathComponent)”. Links must start with http://, https://, ftp:// or ftps://."
                + (imported.warnings.isEmpty ? "" : "\n\n" + imported.warnings.prefix(4).joined(separator: "\n")))
        }
        let model = PickListModel()
        model.offersSavedChoices = true
        model.setEntries(imported.links)
        model.notes = ["\(imported.links.count.formatted()) links from \(url.lastPathComponent)."]
            + imported.warnings.prefix(4) + (imported.warnings.count > 4 ? ["…and \(imported.warnings.count - 4) more notes."] : [])
        showPickList(model, title: "Import \(url.lastPathComponent)")
    }

    static func exportList() { ListExport.run(MainWindowState.shared.exportCandidates()) }

    static func openGrabber(project: GrabberProject? = nil, startURL: String? = nil) {
        let model = GrabberModel(project: project, startURL: startURL)
        let window = show(project.map { "Site Grabber — \($0.name)" } ?? "Site Grabber", size: NSSize(width: 820, height: 700),
                          GrabberView(model: model))
        model.close = { [weak window] in window?.close() }
        model.pick.close = { [weak window] in window?.close() }
        GrabberWindowRegistry.attach(model, to: window)
    }

    static func openGrabberProjects() {
        show("Grabber Projects", size: NSSize(width: 640, height: 420), id: "grabber-projects", GrabberProjectsView())
    }

    /// The browser sent a page's links (POST /links): pick which to download.
    static func showPageLinks(_ request: BrowserBridge.LinksRequest) {
        let (entries, texts, skipped) = PageLinks.entries(
            request.links.map { (url: Optional($0.url), text: $0.text) },
            referrer: request.referrer ?? request.pageURL,
            cookiesFor: PageLinks.sameOriginCookies(page: request.pageURL, cookies: request.cookies),
            userAgent: request.userAgent)
        let page = request.pageURL.flatMap { LinkDetection.asWebLink($0) }
        let label = request.pageTitle?.trimmingCharacters(in: .whitespacesAndNewlines).nilIfEmpty
            ?? page.map { WebLink.host($0) } ?? "the page"
        guard !entries.isEmpty else { return Alerts.info("Haul can't download any of the links on \(label).") }
        let model = PickListModel()
        model.setEntries(entries, texts: texts)
        model.notes = ["\(entries.count.formatted()) links on \(label). Tick the ones to download."]
            + (skipped > 0 ? ["\(skipped) link(s) Haul can't download (mail, script or other links) were left out."] : [])
        showPickList(model, title: "Links on \(label)")
    }
}

/// Stops a grabber window's search when the window closes.
@MainActor
enum GrabberWindowRegistry {
    private static var models: [ObjectIdentifier: GrabberModel] = [:]
    private static var observers: [ObjectIdentifier: NSObjectProtocol] = [:]

    static func attach(_ model: GrabberModel, to window: NSWindow) {
        let key = ObjectIdentifier(window)
        models[key] = model
        observers[key] = NotificationCenter.default.addObserver(forName: NSWindow.willCloseNotification, object: window, queue: .main) { _ in
            MainActor.assumeIsolated {
                models[key]?.stop()
                models[key] = nil
                if let o = observers.removeValue(forKey: key) { NotificationCenter.default.removeObserver(o) }
            }
        }
    }
}

extension String {
    var nilIfEmpty: String? { isEmpty ? nil : self }
}
