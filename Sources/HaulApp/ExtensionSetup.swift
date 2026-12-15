import AppKit
import HaulCore
import SwiftUI

/// Keeps a copy of the browser extension at a fixed place the browser can load it from.
/// Browsers remember the folder an unpacked extension came from, so it must not move;
/// refreshing its files on every launch means the extension updates whenever Haul does.
enum ExtensionInstaller {
    static var folder: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Haul/Browser Extension", isDirectory: true)
    }

    /// The Firefox version of the extension (its own manifest, see BrowserExtension/FIREFOX.md), for a temporary load
    /// in about:debugging. Only in apps built with Node available (scripts/build-app.sh).
    static var firefoxFolder: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Haul/Browser Extension (Firefox)", isDirectory: true)
    }

    static func sync() {
        sync(bundledName: "BrowserExtension", to: folder)
        sync(bundledName: "BrowserExtension-Firefox", to: firefoxFolder)
    }

    private static func sync(bundledName: String, to folder: URL) {
        guard let bundled = Bundle.main.resourceURL?.appendingPathComponent(bundledName),
              FileManager.default.fileExists(atPath: bundled.path),
              let files = FileManager.default.enumerator(at: bundled, includingPropertiesForKeys: [.isDirectoryKey]) else { return }
        let fm = FileManager.default
        try? fm.createDirectory(at: folder, withIntermediateDirectories: true)
        for case let source as URL in files {
            let relative = source.path.dropFirst(bundled.path.count + 1)
            let target = folder.appendingPathComponent(String(relative))
            if (try? source.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) == true {
                try? fm.createDirectory(at: target, withIntermediateDirectories: true)
            } else if fm.contents(atPath: source.path) != fm.contents(atPath: target.path) {
                try? fm.removeItem(at: target)
                try? fm.copyItem(at: source, to: target)
            }
        }
    }

    struct Browser: Identifiable {
        let name: String
        let app: URL
        let extensionsPage: String
        var id: String { name }
    }

    /// Chromium browsers installed on this Mac, in order of popularity.
    static var installedBrowsers: [Browser] {
        let known: [(String, String, String)] = [
            ("Chrome", "com.google.Chrome", "chrome://extensions"),
            ("Edge", "com.microsoft.edgemac", "edge://extensions"),
            ("Brave", "com.brave.Browser", "brave://extensions"),
            ("Arc", "company.thebrowser.Browser", "chrome://extensions"),
            ("Vivaldi", "com.vivaldi.Vivaldi", "vivaldi://extensions"),
            ("Opera", "com.operasoftware.Opera", "opera://extensions"),
        ]
        return known.compactMap { name, bundleID, page in
            NSWorkspace.shared.urlForApplication(withBundleIdentifier: bundleID).map { Browser(name: name, app: $0, extensionsPage: page) }
        }
    }

    // --- Firefox ------------------------------------------------------------------------------------------
    // Firefox keeps only add-ons signed by Mozilla, so there is no "Load unpacked" for good. If the app carries a
    // signed copy (Haul-Firefox.xpi, see build-app.sh), Firefox installs it from the file; otherwise the add-on can
    // only be loaded until Firefox quits (about:debugging › This Firefox › Load Temporary Add-on…).

    /// Firefox, if installed.
    static var firefox: URL? {
        if let app = NSWorkspace.shared.urlForApplication(withBundleIdentifier: "org.mozilla.firefox") { return app }
        let app = URL(fileURLWithPath: "/Applications/Firefox.app")
        return FileManager.default.fileExists(atPath: app.path) ? app : nil
    }

    /// The add-on signed by Mozilla, if this build of Haul includes one.
    static var signedFirefoxAddOn: URL? { Bundle.main.url(forResource: "Haul-Firefox", withExtension: "xpi") }

    /// True if this build of Haul includes the Firefox version of the extension.
    static var hasFirefoxExtension: Bool {
        Bundle.main.resourceURL.map { FileManager.default.fileExists(atPath: $0.appendingPathComponent("BrowserExtension-Firefox").path) } ?? false
    }

    static let firefoxDebuggingPage = "about:debugging#/runtime/this-firefox"
    static var firefoxManifest: URL { firefoxFolder.appendingPathComponent("manifest.json") }

    /// Opens the signed add-on in Firefox, which asks whether to add it.
    static func installSignedFirefoxAddOn(_ xpi: URL, firefox: URL) {
        NSWorkspace.shared.open([xpi], withApplicationAt: firefox, configuration: NSWorkspace.OpenConfiguration())
    }

    /// Opens Firefox, shows the add-on's manifest.json in Finder, and copies the about:debugging address
    /// (Firefox doesn't take about: addresses from other apps, so the user pastes it).
    static func beginTemporaryFirefoxSetup(firefox: URL) {
        sync()
        copy(firefoxDebuggingPage)
        NSWorkspace.shared.activateFileViewerSelecting([firefoxManifest])
        NSWorkspace.shared.openApplication(at: firefox, configuration: NSWorkspace.OpenConfiguration())
    }

    static func copy(_ text: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
    }

    /// Opens the browser's extensions page, shows the folder in Finder next to it, and puts the
    /// folder's location on the clipboard for the "Load unpacked" dialog.
    static func beginSetup(in browser: Browser) {
        sync()
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(folder.path, forType: .string)
        NSWorkspace.shared.activateFileViewerSelecting([folder])
        if let page = URL(string: browser.extensionsPage) {
            NSWorkspace.shared.open([page], withApplicationAt: browser.app, configuration: NSWorkspace.OpenConfiguration())
        }
    }
}

/// Remembers when the extension last talked to Haul, so the app can show that setup worked.
@MainActor
final class ExtensionStatus: ObservableObject {
    static let shared = ExtensionStatus()
    private static let key = "extensionLastSeen"
    @Published private(set) var lastSeen: Date? = Prefs.d.object(forKey: key) as? Date

    nonisolated static func noteContact() {
        Task { @MainActor in
            shared.lastSeen = Date()
            Prefs.d.set(shared.lastSeen, forKey: key)
        }
    }

    var isConnected: Bool { lastSeen != nil }
}

struct ExtensionSetupView: View {
    @ObservedObject private var status = ExtensionStatus.shared
    @State private var browsers = ExtensionInstaller.installedBrowsers
    @State private var firefox = ExtensionInstaller.firefox
    @State private var started = false

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack(spacing: 12) {
                Image(systemName: "puzzlepiece.extension.fill").font(.system(size: 30)).foregroundStyle(.blue)
                VStack(alignment: .leading, spacing: 2) {
                    Text("Catch downloads in your browser").font(.title2.bold())
                    Text("A one-time setup for Chrome, Edge, Brave or Arc. It takes about a minute.")
                        .foregroundStyle(.secondary)
                }
            }

            if browsers.isEmpty {
                Text("No Chrome, Edge, Brave or Arc found. In Safari or any other app, copy a link and Haul offers to download it.")
                    .padding(10).frame(maxWidth: .infinity, alignment: .leading)
                    .background(.quaternary, in: RoundedRectangle(cornerRadius: 8))
            } else {
                step(1, "Open your browser's extensions page") {
                    HStack {
                        ForEach(browsers) { browser in
                            Button("Open in \(browser.name)") {
                                ExtensionInstaller.beginSetup(in: browser)
                                started = true
                            }
                        }
                    }
                    Text("Haul also opens a Finder window with the “Browser Extension” folder.")
                        .font(.caption).foregroundStyle(.secondary)
                }
                step(2, "Turn on **Developer mode**") {
                    Text("It's the switch at the top right of the extensions page (in Edge, on the left).")
                        .font(.callout).foregroundStyle(.secondary)
                }
                step(3, "Click **Load unpacked** and choose the folder") {
                    Text("In the window that opens, press **⌘⇧G**, then **⌘V** to paste the location Haul copied, press **Return**, and click **Select**.")
                        .font(.callout).foregroundStyle(.secondary)
                    Text("Or simply drag the “Browser Extension” folder from Finder onto the extensions page.")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }

            if let firefox {
                Divider()
                firefoxSetup(firefox)
            }

            HStack(spacing: 8) {
                if status.isConnected {
                    Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
                    Text("Connected. You’re all set.")
                } else if started {
                    ProgressView().controlSize(.small)
                    Text("Waiting for the extension to connect…").foregroundStyle(.secondary)
                } else {
                    Image(systemName: "circle.dashed").foregroundStyle(.secondary)
                    Text("Not set up yet").foregroundStyle(.secondary)
                }
                Spacer()
                Button("Show Folder") { ExtensionInstaller.sync(); NSWorkspace.shared.activateFileViewerSelecting([ExtensionInstaller.folder]) }
                Button(status.isConnected ? "Done" : "Later") { NSApp.keyWindow?.close() }
                    .keyboardShortcut(.defaultAction)
            }
            .padding(.top, 4)
        }
        .padding(24)
        .frame(width: 560)
        .onAppear { ExtensionInstaller.sync() }
    }

    /// Firefox can't keep an unpacked extension: install the signed add-on if this Haul has one, otherwise explain
    /// the temporary load.
    @ViewBuilder
    private func firefoxSetup(_ firefox: URL) -> some View {
        Text("Firefox").font(.headline)
        if let xpi = ExtensionInstaller.signedFirefoxAddOn {
            step(1, "Install the Haul add-on") {
                Button("Install in Firefox") {
                    ExtensionInstaller.installSignedFirefoxAddOn(xpi, firefox: firefox)
                    started = true
                }
                Text("Firefox asks whether to add “Haul Download Manager”: click **Add**. It stays installed. After you update Haul, click this button again to get the newest add-on.")
                    .font(.callout).foregroundStyle(.secondary)
            }
        } else if ExtensionInstaller.hasFirefoxExtension {
            Text("Firefox only keeps add-ons that Mozilla has signed, and Haul’s isn’t signed yet. Until it is, Firefox can load it only until you quit Firefox: you repeat these steps after each Firefox restart.")
                .font(.callout).foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            step(1, "Open Firefox’s add-on debugging page") {
                Button("Open Firefox") {
                    ExtensionInstaller.beginTemporaryFirefoxSetup(firefox: firefox)
                    started = true
                }
                Text("Haul copies the page’s address. In Firefox, press **⌘L**, then **⌘V**, and **Return**. (The address is \(ExtensionInstaller.firefoxDebuggingPage).)")
                    .font(.callout).foregroundStyle(.secondary)
            }
            step(2, "Click **Load Temporary Add-on…** and choose manifest.json") {
                Button("Copy File Location") { ExtensionInstaller.sync(); ExtensionInstaller.copy(ExtensionInstaller.firefoxManifest.path) }
                Text("In the window that opens, press **⌘⇧G**, then **⌘V**, press **Return**, and click **Open**.")
                    .font(.callout).foregroundStyle(.secondary)
            }
        } else {
            Text("This copy of Haul doesn’t include the Firefox add-on. In Firefox, copy a link and Haul offers to download it.")
                .font(.callout).foregroundStyle(.secondary)
        }
    }

    private func step<Content: View>(_ number: Int, _ title: LocalizedStringKey, @ViewBuilder content: () -> Content) -> some View {
        HStack(alignment: .top, spacing: 12) {
            Text("\(number)").font(.headline).foregroundStyle(.white)
                .frame(width: 24, height: 24).background(Circle().fill(.blue))
            VStack(alignment: .leading, spacing: 6) {
                Text(title).font(.headline)
                content()
            }
            .fixedSize(horizontal: false, vertical: true)
        }
    }
}

/// Menu item and settings button that open the setup window.
struct ExtensionSetupButton: View {
    @Environment(\.openWindow) private var openWindow
    var title = "Set Up Browser Extension…"
    var body: some View {
        Button(title) { openWindow(id: ExtensionSetupView.windowID) }
    }
}

extension ExtensionSetupView {
    static let windowID = "extension-setup"
    static let shownKey = "extensionSetupShown"
}
