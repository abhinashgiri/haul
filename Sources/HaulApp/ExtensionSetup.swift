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

    static func sync() {
        guard let bundled = Bundle.main.resourceURL?.appendingPathComponent("BrowserExtension"),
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
