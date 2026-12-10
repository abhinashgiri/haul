import AppKit
import HaulCore
import SwiftUI

enum SidebarFilter: Hashable {
    case all, active, completed, unfinished
    case category(FileCategory)

    var title: String {
        switch self {
        case .all: return "All Downloads"
        case .active: return "In Progress"
        case .completed: return "Finished"
        case .unfinished: return "Paused & Failed"
        case .category(let c): return c.title
        }
    }

    var symbol: String {
        switch self {
        case .all: return "tray.full"
        case .active: return "arrow.down.circle"
        case .completed: return "checkmark.circle"
        case .unfinished: return "pause.circle"
        case .category(let c): return c.symbol
        }
    }

    func includes(_ item: DownloadItem) -> Bool {
        switch self {
        case .all: return true
        case .active: return item.status.isActive || item.status == .queued || item.status == .scheduled
        case .completed: return item.status == .completed
        case .unfinished: return item.status == .paused || item.status == .failed
        case .category(let c): return item.category == c
        }
    }
}

struct MainWindow: View {
    @EnvironmentObject var store: DownloadStore
    @Environment(\.openWindow) private var openWindow
    @State private var filter: SidebarFilter = .all
    @State private var search = ""
    @State private var selection = Set<UUID>()

    private var visible: [DownloadItem] {
        store.items.filter { filter.includes($0) }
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
                Section("Categories") {
                    ForEach(FileCategory.allCases) { c in sidebarRow(.category(c)) }
                }
            }
            .navigationSplitViewColumnWidth(min: 180, ideal: 200)
            .onAppear {
                // First launch: walk the user through adding the browser extension.
                if !Prefs.d.bool(forKey: ExtensionSetupView.shownKey) {
                    Prefs.d.set(true, forKey: ExtensionSetupView.shownKey)
                    openWindow(id: ExtensionSetupView.windowID)
                }
            }
        } detail: {
            VStack(spacing: 0) {
                if let link = store.clipboardSuggestion {
                    ClipboardBanner(url: link)
                }
                if visible.isEmpty {
                    EmptyState(filter: filter)
                } else {
                    List(selection: $selection) {
                        ForEach(visible) { item in
                            DownloadRow(item: item)
                                .tag(item.id)
                                .contextMenu { RowMenu(item: item) }
                        }
                    }
                    .listStyle(.inset(alternatesRowBackgrounds: true))
                    .onDeleteCommand { selection.forEach { store.remove($0) } }
                }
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
                    Button { store.resumeAll(); store.startScheduledNow() } label: {
                        Label("Resume All", systemImage: "play.fill")
                    }
                    .help("Resume all paused downloads")
                    Button { store.pauseAll() } label: {
                        Label("Pause All", systemImage: "pause.fill")
                    }
                    .help("Pause all downloads")
                    Button { store.clearCompleted() } label: {
                        Label("Clear Finished", systemImage: "checkmark.circle.badge.xmark")
                    }
                    .help("Remove finished downloads from the list (files stay on disk)")
                }
            }
        }
        .sheet(item: $store.pendingAdd) { pending in
            AddDownloadSheet(pending: pending)
        }
    }

    private var subtitle: String {
        let active = store.items.filter { $0.status == .downloading }.count
        return active > 0 ? "\(active) downloading · \(Format.speed(store.totalSpeed))" : ""
    }

    private func sidebarRow(_ f: SidebarFilter) -> some View {
        let count = store.items.filter { f.includes($0) }.count
        return Label(f.title, systemImage: f.symbol)
            .badge(count)
            .tag(f)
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

struct RowMenu: View {
    let item: DownloadItem
    @EnvironmentObject var store: DownloadStore

    var body: some View {
        if item.status == .completed {
            Button("Open") { store.open(item) }
        }
        Button("Show in Finder") { store.reveal(item) }
        Divider()
        if item.status.isActive || item.status == .queued || item.status == .scheduled {
            Button("Pause") { store.pause(item.id) }
        }
        if item.status == .paused || item.status == .failed || item.status == .scheduled {
            Button(item.status == .failed ? "Retry" : "Resume") { store.resume(item.id) }
        }
        Button("Copy Link") {
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(item.url.absoluteString, forType: .string)
        }
        Divider()
        Button("Remove from List") { store.remove(item.id) }
        if item.status == .completed {
            Button("Move File to Trash", role: .destructive) { store.remove(item.id, deleteFile: true) }
        }
    }
}
