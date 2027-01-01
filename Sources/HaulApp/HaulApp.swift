import AppKit
import HaulCore
import SwiftUI
import UserNotifications

@main
struct HaulApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var delegate
    @StateObject private var store = DownloadStore.shared

    init() {
        Prefs.registerDefaults()
        NetworkSettings.activate()   // proxy, logins, user agent for everything started from here on
    }

    var body: some Scene {
        Window("Haul", id: "main") {
            MainWindow()
                .environmentObject(store)
                .frame(minWidth: 720, minHeight: 420)
        }
        .defaultSize(width: 900, height: 560)
        .commands {
            CommandGroup(replacing: .newItem) {
                Button("Add Download…") { store.pendingAdd = PendingAdd(url: clipboardLink() ?? "") }
                    .keyboardShortcut("n")
                Button("Download Link from Clipboard") {
                    if let link = clipboardLink() { store.pendingAdd = PendingAdd(url: link) }
                }
                .keyboardShortcut("v", modifiers: [.command, .shift])
            }
            CommandGroup(after: .appInfo) {
                CheckForUpdatesButton()
            }
            CommandGroup(after: .appSettings) {
                ExtensionSetupButton()
            }
            CommandMenu("Tasks") {
                TasksCommands()
            }
            CommandMenu("Downloads") {
                Button("Resume All") { store.resumeAll() }.keyboardShortcut("r", modifiers: [.command, .shift])
                Button("Pause All") { store.pauseAll() }.keyboardShortcut("p", modifiers: [.command, .shift])
                Button("Start Scheduled Now") { store.startScheduledNow() }
                Divider()
                QueueCommands().environmentObject(store)
                Divider()
                Button("Clear Finished") { store.clearCompleted() }
            }
        }

        Settings {
            SettingsView()
        }

        Window("Set Up Browser Extension", id: ExtensionSetupView.windowID) {
            ExtensionSetupView()
        }
        .windowResizability(.contentSize)

        MenuBarExtra {
            MenuBarContent().environmentObject(store)
        } label: {
            MenuBarLabel().environmentObject(store)
        }
        .menuBarExtraStyle(.window)
    }
}

/// Tasks menu (as in Haul for Windows): batch downloads, link lists, the site grabber and its saved projects.
struct TasksCommands: View {
    @ObservedObject private var grabber = GrabberService.shared

    var body: some View {
        Button("Add Batch Download…") { TaskWindows.openBatch() }
            .keyboardShortcut("b", modifiers: [.command, .shift])
        Button("Import List…") { TaskWindows.importList() }
        Button("Export List…") { TaskWindows.exportList() }
        Divider()
        Button("Site Grabber…") { TaskWindows.openGrabber() }
            .keyboardShortcut("g", modifiers: [.command, .shift])
        Menu("Grabber Projects") {
            let projects = grabber.list
            if projects.isEmpty {
                Text("None yet — save one in the Site Grabber")
            }
            ForEach(projects) { p in
                Button(p.schedule.kind == .off ? p.name : p.name + "  ⏰") { TaskWindows.openGrabber(project: p) }
            }
            Divider()
            Button("Manage Grabber Projects…") { TaskWindows.openGrabberProjects() }
            Button("New Project…") { TaskWindows.openGrabber() }
        }
        .id(grabber.revision)
    }
}

/// Downloads menu › Start Queue / Stop Queue for each queue, and New Queue….
struct QueueCommands: View {
    @EnvironmentObject var store: DownloadStore
    @ObservedObject private var queues = QueueStore.shared

    var body: some View {
        Menu("Start Queue") {
            ForEach(queues.queues) { q in Button(q.name) { store.startQueue(q.id) } }
        }
        Menu("Stop Queue") {
            ForEach(queues.queues) { q in Button(q.name) { store.stopQueue(q.id) } }
        }
        Button("New Queue…") {
            queues.beginNewQueue()
            AppActions.showMainWindow()
        }
    }
}

struct MenuBarLabel: View {
    @EnvironmentObject var store: DownloadStore
    var body: some View {
        if store.totalSpeed > 0 {
            Label(Format.speed(store.totalSpeed), systemImage: "arrow.down.circle.fill").labelStyle(.titleAndIcon)
        } else {
            Image(systemName: "arrow.down.circle")
        }
    }
}

struct MenuBarContent: View {
    @EnvironmentObject var store: DownloadStore
    @Environment(\.openWindow) private var openWindow

    private var recent: [DownloadItem] {
        let active = store.items.filter { $0.status.isActive || $0.status == .queued }
        return Array((active.isEmpty ? store.items : active).prefix(6))
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("Haul").font(.headline)
                Spacer()
                if store.totalSpeed > 0 {
                    Text(Format.speed(store.totalSpeed)).font(.caption).monospacedDigit().foregroundStyle(.secondary)
                }
            }
            if recent.isEmpty {
                Text("No downloads").foregroundStyle(.secondary).frame(maxWidth: .infinity).padding(.vertical, 8)
            } else {
                ForEach(recent) { item in
                    VStack(alignment: .leading, spacing: 3) {
                        Text(item.displayName).font(.callout).lineLimit(1).truncationMode(.middle)
                        if item.status == .completed {
                            Text("Finished").font(.caption2).foregroundStyle(.secondary)
                        } else {
                            ProgressView(value: item.fraction ?? 0).controlSize(.small)
                            Text(item.status == .downloading ? Format.speed(item.speed) : item.status.rawValue.capitalized)
                                .font(.caption2).monospacedDigit().foregroundStyle(.secondary)
                        }
                    }
                }
            }
            Divider()
            HStack {
                Button("Add from Clipboard") {
                    if let link = clipboardLink() { store.pendingAdd = PendingAdd(url: link) }
                    openMain()
                }
                .disabled(clipboardLink() == nil)
                Spacer()
                Button("Open Haul") { openMain() }
            }
            HStack {
                Button("Pause All") { store.pauseAll() }
                Button("Resume All") { store.resumeAll() }
                Spacer()
                Button("Quit") { NSApp.terminate(nil) }
            }
        }
        .padding(12)
        .frame(width: 300)
    }

    private func openMain() {
        openWindow(id: "main")
        NSApp.activate(ignoringOtherApps: true)
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate, UNUserNotificationCenterDelegate {
    func applicationDidFinishLaunching(_ notification: Notification) {
        Prefs.registerDefaults()
        ToolUpdater.installBundledTools()
        ExtensionInstaller.sync()
        if Prefs.d.bool(forKey: Prefs.browserIntegration) { BrowserBridge.shared.start() }
        Task { @MainActor in
            ClipboardWatcher.shared.start()
            _ = DownloadStore.shared
            QueueScheduler.shared.start()
            SyncChecker.shared.start()
            GrabberService.shared.start()
            HaulUpdates.shared.start()
        }
        Task.detached(priority: .utility) { await ToolUpdater.launch() }
        if Bundle.main.bundleIdentifier != nil {
            let center = UNUserNotificationCenter.current()
            center.delegate = self
            center.requestAuthorization(options: [.alert, .sound]) { _, _ in }
        }
    }

    func application(_ application: NSApplication, open urls: [URL]) {
        Task { @MainActor in
            for url in urls {
                if url.scheme == "haul" {
                    AppActions.open(url)
                } else if url.scheme == "http" || url.scheme == "https" {
                    DownloadStore.shared.pendingAdd = PendingAdd(url: url.absoluteString)
                    AppActions.showMainWindow()
                }
            }
        }
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }

    func applicationWillTerminate(_ notification: Notification) {
        MainActor.assumeIsolated { DownloadStore.shared.prepareForQuit() }
        // Give the engines a moment to write their progress files.
        Thread.sleep(forTimeInterval: 0.3)
    }

    // Clicking the "Download copied link?" notification opens the add dialog; the one about a new Haul its page.
    func userNotificationCenter(_ center: UNUserNotificationCenter, didReceive response: UNNotificationResponse,
                                withCompletionHandler completionHandler: @escaping () -> Void) {
        if response.notification.request.identifier == HaulUpdates.notificationID {
            Task { @MainActor in HaulUpdates.shared.openPage() }
        } else if let link = response.notification.request.content.userInfo["url"] as? String {
            Task { @MainActor in
                DownloadStore.shared.pendingAdd = PendingAdd(url: link)
                DownloadStore.shared.clipboardSuggestion = nil
                AppActions.showMainWindow()
            }
        }
        completionHandler()
    }

    func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification,
                                withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void) {
        completionHandler([.banner])
    }
}
