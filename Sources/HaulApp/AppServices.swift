import AppKit
import Foundation
import HaulCore
import UserNotifications

/// Things that happen from outside the window: links from the browser, haul:// links, the clipboard.
@MainActor
enum AppActions {
    static func showMainWindow() {
        NSApp.activate(ignoringOtherApps: true)
        if let window = NSApp.windows.first(where: { $0.identifier?.rawValue.contains("main") == true || $0.title == "Haul" || $0.canBecomeMain }) {
            window.makeKeyAndOrderFront(nil)
        }
    }

    static func receivedFromBrowser(url: URL, headers: [String: String], filename: String?, direct: Bool) {
        let store = DownloadStore.shared
        let ask = Prefs.d.bool(forKey: Prefs.askBeforeBrowserDownloads)
        if direct || !ask, !VideoSites.isVideoPage(url) {
            Task { @MainActor in
                // Ask the server for the real file name (Content-Disposition) unless the browser knew it.
                if let info = try? await Prober.probe(url: url, headers: headers), info.mimeType != "text/html" {
                    let name = filename?.isEmpty == false ? filename! : info.suggestedFilename
                    // No choice of its own: Settings › "When a file already exists" ("Ask" = a new name, no question).
                    store.addFile(url: url, name: Prober.sanitizeFilename(name), folder: Prefs.folder, headers: headers)
                } else {
                    store.pendingAdd = PendingAdd(url: url.absoluteString, headers: headers, suggestedName: filename, fromBrowser: true)
                    showMainWindow()
                }
            }
            return
        }
        store.pendingAdd = PendingAdd(url: url.absoluteString, headers: headers, suggestedName: filename, fromBrowser: true)
        showMainWindow()
    }

    /// haul://add?url=<link> — for bookmarklets and Safari's share/services menu.
    static func open(_ url: URL) {
        guard url.scheme == "haul", let items = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems,
              let link = items.first(where: { $0.name == "url" })?.value else { return }
        DownloadStore.shared.pendingAdd = PendingAdd(url: link)
        showMainWindow()
    }
}

/// Offers to download links the user copies, if they point at a file or a video page.
@MainActor
final class ClipboardWatcher {
    static let shared = ClipboardWatcher()
    private var timer: Timer?
    private var lastChange = NSPasteboard.general.changeCount
    private var lastOffered: String?

    func start() {
        timer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { _ in
            Task { @MainActor in ClipboardWatcher.shared.check() }
        }
    }

    private func check() {
        let pasteboard = NSPasteboard.general
        guard pasteboard.changeCount != lastChange else { return }
        lastChange = pasteboard.changeCount
        guard Prefs.d.bool(forKey: Prefs.watchClipboard), let text = clipboardLink(), text != lastOffered,
              let url = URL(string: text) else { return }
        let ext = url.pathExtension.lowercased()
        guard FileCategory.downloadableExtensions.contains(ext) || VideoSites.isVideoPage(url) else { return }
        lastOffered = text
        DownloadStore.shared.clipboardSuggestion = url
        notify(url)
    }

    private func notify(_ url: URL) {
        guard Bundle.main.bundleIdentifier != nil, !NSApp.isActive else { return }
        let content = UNMutableNotificationContent()
        content.title = "Download copied link?"
        content.body = url.lastPathComponent.isEmpty || url.lastPathComponent == "/" ? url.absoluteString : url.lastPathComponent
        content.categoryIdentifier = "clipboard"
        content.userInfo = ["url": url.absoluteString]
        UNUserNotificationCenter.current().add(UNNotificationRequest(identifier: "clipboard", content: content, trigger: nil))
    }
}

/// Keeps Haul's own copy of yt-dlp current, since video sites change often.
enum ToolUpdater {
    static let lastCheckKey = "toolsLastUpdateCheck"

    /// Copies the helpers shipped inside the app into Application Support on first run, so they
    /// can update themselves there without touching the signed app.
    static func installBundledTools() {
        guard let bundled = Bundle.main.resourceURL?.appendingPathComponent("bin"),
              FileManager.default.fileExists(atPath: bundled.path) else { return }
        let fm = FileManager.default
        try? fm.createDirectory(at: Tools.binDirectory, withIntermediateDirectories: true)
        for name in (try? fm.contentsOfDirectory(atPath: bundled.path)) ?? [] {
            let target = Tools.binDirectory.appendingPathComponent(name)
            let source = bundled.appendingPathComponent(name)
            let bundledDate = (try? fm.attributesOfItem(atPath: source.path)[.modificationDate] as? Date) ?? .distantPast
            let installedDate = (try? fm.attributesOfItem(atPath: target.path)[.modificationDate] as? Date)
            // Install if missing, or if the app shipped a newer copy than the one installed.
            if installedDate == nil || name != "yt-dlp" && bundledDate > installedDate! {
                try? fm.removeItem(at: target)
                try? fm.copyItem(at: source, to: target)
            }
        }
    }

    /// Updates yt-dlp at most once a day, in the background.
    static func updateIfDue(force: Bool = false) async -> String? {
        let last = Prefs.d.object(forKey: lastCheckKey) as? Date ?? .distantPast
        guard force || Date().timeIntervalSince(last) > 24 * 3600 else { return nil }
        Prefs.d.set(Date(), forKey: lastCheckKey)
        let own = Tools.binDirectory.appendingPathComponent("yt-dlp")
        guard FileManager.default.isExecutableFile(atPath: own.path) else {
            return "yt-dlp is managed outside Haul (for example by Homebrew)."
        }
        guard let result = try? await ChildProcess(own, ["--update-to", "stable"]).run() else { return "Update failed to start." }
        let text = String(decoding: result.stdout, as: UTF8.self) + result.stderr
        return text.split(separator: "\n").last.map(String.init) ?? "Done."
    }

    static func version(of tool: String) async -> String {
        guard let url = Tools.find(tool) else { return "not found" }
        let args = tool == "ffmpeg" ? ["-version"] : ["--version"]
        guard let result = try? await ChildProcess(url, args).run() else { return "not working" }
        let first = String(decoding: result.stdout, as: UTF8.self).split(separator: "\n").first.map(String.init) ?? "?"
        let where_ = url.path.hasPrefix(Tools.binDirectory.path) ? "Haul" : url.path.contains("homebrew") ? "Homebrew" : url.deletingLastPathComponent().path
        return "\(first.replacingOccurrences(of: "ffmpeg version ", with: "").components(separatedBy: " Copyright").first ?? first)  (\(where_))"
    }
}
