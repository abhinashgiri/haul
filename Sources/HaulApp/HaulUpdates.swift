import AppKit
import HaulCore
import SwiftUI
import UserNotifications

/// Tells the user when a newer Haul is out (weekly, or Haul › Check for Updates…). It only opens the download page:
/// Haul isn't signed, so it can't safely replace itself.
@MainActor
final class HaulUpdates: ObservableObject {
    static let shared = HaulUpdates()
    nonisolated static let notificationID = "haulUpdate"

    /// Shown in the main window until the user installs it or chooses Skip This Version. Kept across launches.
    @Published private(set) var offered: HaulUpdate?
    @Published private(set) var checking = false
    private var timer: Timer?

    private let current = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "dev"

    func start() {
        if let data = Prefs.d.data(forKey: Prefs.foundUpdate), let found = try? JSONDecoder().decode(HaulUpdate.self, from: data),
           let mine = AppVersion(current), found.version > mine, !isSkipped(found) {
            offered = found
        }
        // Haul often stays open for weeks in the menu bar, so looking at launch isn't enough. Failed checks are repeated too.
        timer = Timer.scheduledTimer(withTimeInterval: 6 * 3600, repeats: true) { _ in
            Task { @MainActor in await HaulUpdates.shared.checkIfDue() }
        }
        Task { await checkIfDue() }
    }

    private func checkIfDue() async {
        guard Prefs.d.bool(forKey: Prefs.checkForUpdates), !checking,
              UpdateChecker.isDue(last: Prefs.d.object(forKey: Prefs.lastUpdateCheck) as? Date) else { return }
        if case .available(let update) = await check(), !isSkipped(update) {
            let isNews = offered != update
            offered = update
            if isNews { notify(update) }
        }
    }

    /// Haul › Check for Updates… and the button in Settings: always answers, also for a skipped version.
    func checkNow() {
        guard !checking else { return }
        Task {
            let outcome = await check()
            NSApp.activate(ignoringOtherApps: true)
            let alert = NSAlert()
            switch outcome {
            case .available(let update):
                offered = update
                Prefs.d.removeObject(forKey: Prefs.skippedUpdate)
                alert.messageText = "Haul \(update.version) is available"
                alert.informativeText = "You have \(current). Download the new version from its page, quit Haul, then drag the new Haul "
                    + "into Applications and choose Replace. Your downloads and settings stay."
                alert.addButton(withTitle: "Open Download Page")
                alert.addButton(withTitle: "Later")
                if alert.runModal() == .alertFirstButtonReturn { openPage() }
                return
            case .upToDate:
                alert.messageText = "Haul is up to date"
                alert.informativeText = "You have the newest version (\(current))."
            case .failed(let why):
                alert.alertStyle = .warning
                alert.messageText = "Haul couldn't check for updates"
                alert.informativeText = why
            }
            alert.runModal()
        }
    }

    private func check() async -> UpdateChecker.Outcome {
        checking = true
        defer { checking = false }
        let outcome = await UpdateChecker().check(current: current)
        switch outcome {
        case .available(let update):
            Prefs.d.set(try? JSONEncoder().encode(update), forKey: Prefs.foundUpdate)
            Prefs.d.set(Date(), forKey: Prefs.lastUpdateCheck)
        case .upToDate:
            offered = nil
            Prefs.d.removeObject(forKey: Prefs.foundUpdate)
            Prefs.d.set(Date(), forKey: Prefs.lastUpdateCheck)
        case .failed: break
        }
        return outcome
    }

    func openPage() {
        let page = offered?.page ?? UpdateChecker.releasesPage
        NSWorkspace.shared.open(UpdateChecker.isReleasePage(page) ? page : UpdateChecker.releasesPage)
    }

    func skip() {
        if let offered { Prefs.d.set(offered.version.description, forKey: Prefs.skippedUpdate) }
        offered = nil
    }

    private func isSkipped(_ update: HaulUpdate) -> Bool {
        Prefs.d.string(forKey: Prefs.skippedUpdate) == update.version.description
    }

    private func notify(_ update: HaulUpdate) {
        guard Bundle.main.bundleIdentifier != nil, !NSApp.isActive else { return }   // the window shows it
        let content = UNMutableNotificationContent()
        content.title = "Haul \(update.version) is available"
        content.body = "Click to open the download page."
        UNUserNotificationCenter.current().add(UNNotificationRequest(identifier: Self.notificationID, content: content, trigger: nil))
    }
}

struct CheckForUpdatesButton: View {
    @ObservedObject private var updates = HaulUpdates.shared

    var body: some View {
        Button(updates.checking ? "Checking for Updates…" : "Check for Updates…") { updates.checkNow() }
            .disabled(updates.checking)
    }
}

struct UpdateBanner: View {
    @ObservedObject private var updates = HaulUpdates.shared

    var body: some View {
        if let update = updates.offered {
            HStack(spacing: 10) {
                Image(systemName: "arrow.down.app").foregroundStyle(.tint)
                VStack(alignment: .leading, spacing: 1) {
                    Text("Haul \(update.version.description) is available").font(.callout.weight(.medium))
                    Text("Download it, quit Haul, then replace the app in Applications. Your downloads and settings stay.")
                        .font(.caption).foregroundStyle(.secondary).lineLimit(2)
                }
                Spacer()
                Button("Skip This Version") { updates.skip() }
                Button("Open Download Page") { updates.openPage() }
                    .buttonStyle(.borderedProminent)
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 9)
            .background(.bar)
            .overlay(alignment: .bottom) { Divider() }
        }
    }
}
