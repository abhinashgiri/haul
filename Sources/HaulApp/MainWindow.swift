import AppKit
import HaulCore
import SwiftUI

enum SidebarFilter: Hashable {
    case all, active, completed, unfinished
    case category(FileCategory)
    case queue(String)
    /// Files kept up to date (IDM's synchronization queue).
    case synced

    @MainActor var title: String {
        switch self {
        case .all: return "All Downloads"
        case .active: return "In Progress"
        case .completed: return "Finished"
        case .unfinished: return "Paused & Failed"
        case .category(let c): return c.title
        case .queue(let id): return QueueStore.shared.name(of: id)
        case .synced: return "Kept Up to Date"
        }
    }

    var symbol: String {
        switch self {
        case .all: return "tray.full"
        case .active: return "arrow.down.circle"
        case .completed: return "checkmark.circle"
        case .unfinished: return "pause.circle"
        case .category(let c): return c.symbol
        case .queue: return "list.bullet"
        case .synced: return "arrow.triangle.2.circlepath"
        }
    }

    var queueID: String? {
        if case .queue(let id) = self { return id }
        return nil
    }

    func includes(_ item: DownloadItem) -> Bool {
        switch self {
        case .all: return true
        case .active: return item.status.isActive || item.status == .queued || item.status == .scheduled
        case .completed: return item.status == .completed
        case .unfinished: return item.status == .paused || item.status == .failed
        case .category(let c): return item.category == c
        case .queue(let id): return item.queueKey == id
        case .synced: return item.keepsInSync
        }
    }
}

struct MainWindow: View {
    @EnvironmentObject var store: DownloadStore
    @ObservedObject private var queues = QueueStore.shared
    @Environment(\.openWindow) private var openWindow
    @State private var filter: SidebarFilter = .all
    @State private var search = ""
    @State private var selection = Set<UUID>()

    private var visible: [DownloadItem] {
        // A queue shows its downloads in start order (first to start on top); other views newest first.
        let source = filter.queueID.map { store.queueOrder($0) } ?? store.items
        return source.filter { filter.includes($0) }
            .filter { search.isEmpty || $0.displayName.localizedCaseInsensitiveContains(search) || $0.url.absoluteString.localizedCaseInsensitiveContains(search) }
    }

    var body: some View {
        NavigationSplitView {
            List(selection: Binding(get: { filter }, set: { if let f = $0 { filter = f } })) {
                Section {
                    ForEach([SidebarFilter.all, .active, .completed, .unfinished], id: \.self) { f in
                        sidebarRow(f)
                    }
                }
                Section {
                    ForEach(queues.queues) { q in
                        QueueSidebarRow(queue: q, count: store.items.filter { $0.queueKey == q.id && $0.status != .completed }.count)
                            .tag(SidebarFilter.queue(q.id))
                    }
                    sidebarRow(.synced)
                } header: {
                    HStack {
                        Text("Queues")
                        Spacer()
                        Button {
                            queues.beginNewQueue()
                        } label: { Image(systemName: "plus") }
                        .buttonStyle(.borderless)
                        .help("New queue")
                    }
                }
                Section("Categories") {
                    ForEach(FileCategory.allCases) { c in sidebarRow(.category(c)) }
                }
            }
            .navigationSplitViewColumnWidth(min: 180, ideal: 210)
            .onAppear {
                // First launch: walk the user through adding the browser extension.
                if !Prefs.d.bool(forKey: ExtensionSetupView.shownKey) {
                    Prefs.d.set(true, forKey: ExtensionSetupView.shownKey)
                    openWindow(id: ExtensionSetupView.windowID)
                }
            }
            .onChange(of: filter) { f in MainWindowState.shared.queueID = f.queueID }
            .onChange(of: queues.queues) { list in
                // The queue shown was deleted.
                if let id = filter.queueID, !list.contains(where: { $0.id == id }) { filter = .all }
            }
        } detail: {
            VStack(spacing: 0) {
                UpdateBanner()
                if let link = store.clipboardSuggestion {
                    ClipboardBanner(url: link)
                }
                if visible.isEmpty {
                    EmptyState(filter: filter)
                } else {
                    List(selection: $selection) {
                        ForEach(visible) { item in
                            DownloadRow(item: item, showQueue: filter.queueID == nil)
                                .tag(item.id)
                        }
                    }
                    .listStyle(.inset(alternatesRowBackgrounds: true))
                    .contextMenu(forSelectionType: UUID.self) { ids in
                        SelectionMenu(ids: ids, inQueue: filter.queueID != nil)
                    } primaryAction: { ids in
                        for item in store.items where ids.contains(item.id) && item.status == .completed { store.open(item) }
                    }
                    .onDeleteCommand { store.remove(selection) }
                }
                StatusBar(shown: visible.count, selected: selection.intersection(visible.map(\.id)).count)
            }
            .navigationTitle(filter.title)
            .navigationSubtitle(subtitle)
            .searchable(text: $search, placement: .toolbar)
            .toolbar {
                ToolbarItemGroup {
                    Button { store.pendingAdd = PendingAdd(url: clipboardLink() ?? "") } label: {
                        Label("Add Download", systemImage: "plus")
                    }
                    .help("Add a download (⌘N)")
                    Button { TaskWindows.openBatch() } label: { Label("Batch", systemImage: "square.stack.3d.down.right") }
                        .help("Add numbered files or a list of links")
                    Button { TaskWindows.openGrabber() } label: { Label("Grabber", systemImage: "globe") }
                        .help("Find files on a website")
                    if let id = filter.queueID {
                        if store.isQueueRunning(id) {
                            Button { store.stopQueue(id) } label: { Label("Stop Queue", systemImage: "stop.fill") }
                                .help("Stop this queue: its downloads wait until it starts again")
                        } else {
                            Button { store.startQueue(id) } label: { Label("Start Queue", systemImage: "play.fill") }
                                .help("Start this queue's waiting, paused and failed downloads")
                        }
                        Button { queues.editingQueueID = id } label: { Label("Queue Settings", systemImage: "slider.horizontal.3") }
                            .help("Files at a time, schedule, when done, retries")
                    } else {
                        Button { store.resumeAll(); store.startScheduledNow() } label: {
                            Label("Resume All", systemImage: "play.fill")
                        }
                        .help("Resume all paused downloads")
                        Button { store.pauseAll() } label: {
                            Label("Pause All", systemImage: "pause.fill")
                        }
                        .help("Pause all downloads")
                    }
                    Button { store.clearCompleted() } label: {
                        Label("Clear Finished", systemImage: "checkmark.circle.badge.xmark")
                    }
                    .help("Remove finished downloads from the list (files stay on disk)")
                }
            }
        }
        .onChange(of: selection) { MainWindowState.shared.selection = $0 }
        .sheet(item: $store.pendingAdd) { pending in
            // A second link while the dialog is open: SwiftUI keeps the open sheet and only swaps its content, so without
            // its own identity the content would go on showing the first link.
            AddDownloadSheet(pending: pending).id(pending.id)
        }
        .sheet(isPresented: Binding(get: { queues.editingQueueID != nil }, set: { if !$0 { queues.endEditing() } })) {
            if let id = queues.editingQueueID, let q = queues.editable(id) {
                QueueEditor(queue: q) { queues.endEditing() }
            } else {
                Color.clear.frame(width: 1, height: 1).onAppear { queues.endEditing() }
            }
        }
    }

    private var subtitle: String {
        let active = store.items.filter { $0.status == .downloading }.count
        if let id = filter.queueID, let q = queues.queue(id) {
            let schedule = QueueScheduler.summary(q.schedule)
            return active > 0 ? "\(active) downloading · \(Format.speed(store.totalSpeed))" : schedule
        }
        return active > 0 ? "\(active) downloading · \(Format.speed(store.totalSpeed))" : ""
    }

    private func sidebarRow(_ f: SidebarFilter) -> some View {
        let count = store.items.filter { f.includes($0) }.count
        return Label(f.title, systemImage: f.symbol)
            .badge(count)
            .tag(f)
    }
}

/// A queue in the sidebar: shows whether it's running or scheduled; right-click to start, stop, edit or delete it.
struct QueueSidebarRow: View {
    let queue: DownloadQueue
    let count: Int
    @EnvironmentObject var store: DownloadStore

    var body: some View {
        let running = store.isQueueRunning(queue.id)
        Label(queue.name, systemImage: running ? "play.circle" : queue.schedule.enabled ? "clock" : "list.bullet")
            .badge(count)
            .help(QueueScheduler.summary(queue.schedule))
            .contextMenu {
                if running {
                    Button("Stop Queue") { store.stopQueue(queue.id) }
                } else {
                    Button("Start Queue") { store.startQueue(queue.id) }
                }
                Button("Queue Settings…") { QueueStore.shared.editingQueueID = queue.id }
                if !queue.isMain {
                    Divider()
                    Button("Move Up") { QueueStore.shared.move(queue.id, by: -1) }
                    Button("Move Down") { QueueStore.shared.move(queue.id, by: 1) }
                    Divider()
                    Button("Delete Queue") { store.deleteQueue(queue.id) }
                }
            }
    }
}

/// Bottom bar: how many downloads are shown and selected, the quota wait, the total speed.
struct StatusBar: View {
    let shown: Int
    let selected: Int
    @EnvironmentObject var store: DownloadStore

    var body: some View {
        HStack(spacing: 12) {
            Text("\(shown) download\(shown == 1 ? "" : "s")" + (selected > 0 ? " · \(selected) selected" : ""))
            Spacer()
            if let until = store.quotaUntil {
                Label(DownloadStore.quotaNote(until), systemImage: "hourglass").foregroundStyle(.orange)
            }
            if store.totalSpeed > 0 { Text(Format.speed(store.totalSpeed)).monospacedDigit() }
        }
        .font(.caption)
        .foregroundStyle(.secondary)
        .padding(.horizontal, 12)
        .padding(.vertical, 5)
        .frame(maxWidth: .infinity)
        .background(.bar)
        .overlay(alignment: .top) { Divider() }
    }
}

/// The text on the clipboard if it is a web link.
func clipboardLink() -> String? {
    guard let text = NSPasteboard.general.string(forType: .string)?.trimmingCharacters(in: .whitespacesAndNewlines),
          let url = URL(string: text), ["http", "https"].contains(url.scheme?.lowercased() ?? "") else { return nil }
    return text
}

struct EmptyState: View {
    let filter: SidebarFilter
    @EnvironmentObject var store: DownloadStore

    var body: some View {
        VStack(spacing: 12) {
            Image(systemName: filter.symbol).font(.system(size: 40)).foregroundStyle(.tertiary)
            Text(filter == .all ? "No downloads yet" : "Nothing here").font(.title3)
            if filter == .all {
                Text("Copy a link, click a download in your browser, or press ⌘N.")
                    .foregroundStyle(.secondary)
                Button("Add Download") { store.pendingAdd = PendingAdd(url: clipboardLink() ?? "") }
                    .keyboardShortcut(.defaultAction)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

struct ClipboardBanner: View {
    let url: URL
    @EnvironmentObject var store: DownloadStore

    var body: some View {
        HStack(spacing: 10) {
            Image(systemName: "doc.on.clipboard").foregroundStyle(.tint)
            VStack(alignment: .leading, spacing: 1) {
                Text("Download the link you copied?").font(.callout.weight(.medium))
                Text(url.absoluteString).font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
            }
            Spacer()
            Button("Not Now") { store.clipboardSuggestion = nil }
            Button("Download…") {
                store.pendingAdd = PendingAdd(url: url.absoluteString)
                store.clipboardSuggestion = nil
            }
            .buttonStyle(.borderedProminent)
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 9)
        .background(.bar)
        .overlay(alignment: .bottom) { Divider() }
    }
}

/// Right-click menu for the list: acts on every selected download (or the one clicked).
struct SelectionMenu: View {
    let ids: Set<UUID>
    /// The list shows one queue in start order (so "Start Earlier/Later" make sense).
    let inQueue: Bool
    @EnvironmentObject var store: DownloadStore
    @ObservedObject private var queues = QueueStore.shared

    private var chosen: [DownloadItem] { store.items.filter { ids.contains($0.id) } }

    var body: some View {
        let items = chosen
        let single = items.count == 1 ? items.first : nil
        if let item = single {
            if item.status == .completed { Button("Open") { store.open(item) } }
            Button("Show in Finder") { store.reveal(item) }
            Divider()
        }
        if items.contains(where: { $0.status.isActive || $0.status == .queued || $0.status == .scheduled || $0.waitingToRetry }) {
            Button("Pause") { store.pause(ids) }
        }
        if items.contains(where: { [.paused, .failed, .scheduled].contains($0.status) }) {
            Button(items.allSatisfy { $0.status == .failed } ? "Retry" : "Resume") { store.resume(ids) }
        }
        if !items.isEmpty {
            Button("Redownload") { store.redownload(ids) }
        }
        Menu("Move to Queue") {
            ForEach(queues.queues) { q in
                Button {
                    store.moveToQueue(ids, queueID: q.id)
                } label: {
                    if items.allSatisfy({ $0.queueKey == q.id }) { Label(q.name, systemImage: "checkmark") } else { Text(q.name) }
                }
            }
            Divider()
            Button("New Queue…") { queues.beginNewQueue(moving: ids) }
        }
        if inQueue, let item = single, item.status != .completed {
            Button("Start Earlier") { store.moveInQueue(item.id, up: true) }
            Button("Start Later") { store.moveInQueue(item.id, up: false) }
        }
        let files = items.filter { $0.kind == .file }
        if !files.isEmpty {
            Divider()
            if files.allSatisfy(\.keepsInSync) {
                Button("Stop Keeping Up to Date") { store.setSync(ids, enabled: false) }
            } else {
                Button("Keep Up to Date") { store.setSync(ids, enabled: true) }
            }
            if files.contains(where: SyncChecker.isEligible) {
                Button("Check for New Version Now") { SyncChecker.shared.checkNow(ids) }
            }
        }
        Divider()
        Button(items.count > 1 ? "Copy Links" : "Copy Link") {
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(items.map(\.url.absoluteString).joined(separator: "\n"), forType: .string)
        }
        Divider()
        Button("Remove from List") { store.remove(ids) }
        if items.contains(where: { $0.status == .completed }) {
            Button(items.count > 1 ? "Move Files to Trash" : "Move File to Trash", role: .destructive) {
                store.remove(Set(items.filter { $0.status == .completed }.map(\.id)), deleteFile: true)
            }
        }
    }
}
