import AppKit
import HaulCore
import SwiftUI

struct SettingsView: View {
    var body: some View {
        TabView {
            GeneralSettings().tabItem { Label("General", systemImage: "gearshape") }
            VideoSettings().tabItem { Label("Video", systemImage: "film") }
            BrowserSettings().tabItem { Label("Browser", systemImage: "globe") }
            ScheduleSettings().tabItem { Label("Schedule", systemImage: "clock") }
        }
        .frame(width: 520)
        .padding(20)
    }
}

struct GeneralSettings: View {
    @AppStorage(Prefs.downloadFolder) private var folder = ""
    @AppStorage(Prefs.maxSimultaneous) private var maxSimultaneous = 3
    @AppStorage(Prefs.connections) private var connections = 8
    @AppStorage(Prefs.speedLimitKB) private var speedLimitKB = 0
    @AppStorage(Prefs.totalSpeedLimitKB) private var totalSpeedLimitKB = 0
    @AppStorage(Prefs.adaptiveConnections) private var adaptive = true
    @AppStorage(Prefs.maxConnectionsPerServer) private var perServer = 0
    @AppStorage(Prefs.sortIntoFolders) private var sortIntoFolders = false
    @AppStorage(Prefs.watchClipboard) private var watchClipboard = true
    @AppStorage(Prefs.notifyOnComplete) private var notify = true

    var body: some View {
        Form {
            LabeledContent("Save downloads to") {
                HStack {
                    Text((folder as NSString).abbreviatingWithTildeInPath).lineLimit(1).truncationMode(.middle)
                    Button("Change…") { chooseFolder() }
                }
            }
            Toggle("Sort into folders by type (Video, Music, Documents…)", isOn: $sortIntoFolders)
            Toggle("Offer to download links I copy", isOn: $watchClipboard)
            Toggle("Notify when downloads finish", isOn: $notify)

            Section("Connections") {
                Stepper("Download \(maxSimultaneous) file\(maxSimultaneous == 1 ? "" : "s") at a time", value: $maxSimultaneous, in: 1...10)
                Picker("Connections per download", selection: $connections) {
                    ForEach([1, 2, 4, 8, 12, 16, 24, 32], id: \.self) { Text(adaptive ? "Up to \($0)" : "\($0)").tag($0) }
                }
                Toggle("Adapt connections automatically", isOn: $adaptive)
                Text(adaptive
                     ? "Haul starts with one connection and adds more only while they make the download faster, so servers that limit connections are not hit hard."
                     : "Haul opens all \(connections) connections at once. Fastest on servers that allow it; some servers slow down or block you for this.")
                    .font(.caption).foregroundStyle(.secondary)
                Picker("Max connections per server", selection: $perServer) {
                    Text("No limit").tag(0)
                    ForEach([1, 2, 4, 8, 16, 32], id: \.self) { Text("\($0)").tag($0) }
                }
                Text("Counts all downloads from the same site together. Each download always gets at least one; extra downloads from a full site wait their turn.")
                    .font(.caption).foregroundStyle(.secondary)
            }

            Section("Speed limits") {
                SpeedLimitPicker(title: "Per download", kb: $speedLimitKB)
                SpeedLimitPicker(title: "Total (all downloads)", kb: $totalSpeedLimitKB)
                Text("Changes apply to downloads that are already running. A video's picture and sound share its limit.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
    }

    private func chooseFolder() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.canCreateDirectories = true
        if panel.runModal() == .OK, let url = panel.url { folder = url.path }
    }
}

/// "None" plus the usual speed limits. Shows a value that is not in the list too (set elsewhere).
struct SpeedLimitPicker: View {
    let title: String
    @Binding var kb: Int

    var body: some View {
        Picker(title, selection: $kb) {
            Text("None").tag(0)
            ForEach(choices, id: \.self) { kb in Text(Format.speed(Double(kb) * 1000)).tag(kb) }
        }
    }

    private var choices: [Int] {
        Prefs.speedLimitChoicesKB.contains(kb) || kb <= 0 ? Prefs.speedLimitChoicesKB
            : (Prefs.speedLimitChoicesKB + [kb]).sorted()
    }
}

struct VideoSettings: View {
    @AppStorage(Prefs.defaultQuality) private var quality = "1080"
    @AppStorage(Prefs.autoUpdateTools) private var autoUpdate = true
    @State private var versions: [String: String] = [:]
    @State private var updateMessage = ""
    @State private var updating = false

    var body: some View {
        Form {
            Picker("Preferred quality", selection: $quality) {
                Text("Best available").tag("best")
                Text("Up to 4K (2160p)").tag("2160")
                Text("Up to 2K (1440p)").tag("1440")
                Text("Up to 1080p").tag("1080")
                Text("Up to 720p").tag("720")
                Text("Up to 480p").tag("480")
                Text("Audio only (M4A)").tag("audio")
                Text("Audio only (MP3)").tag("mp3")
            }
            Text(QualityPicker.macPlaysAV1
                 ? "This Mac plays AV1, so 2K and 4K videos are saved in a format QuickTime can open."
                 : "This Mac cannot play AV1 in QuickTime, so 2K and 4K videos are saved as VP9. Use IINA or VLC to watch them.")
                .font(.caption).foregroundStyle(.secondary)

            Section("Helpers") {
                LabeledContent("yt-dlp", value: versions["yt-dlp"] ?? "…")
                LabeledContent("ffmpeg", value: versions["ffmpeg"] ?? "…")
                Toggle("Keep yt-dlp up to date automatically (daily)", isOn: $autoUpdate)
                HStack {
                    Button(updating ? "Updating…" : "Update yt-dlp Now") {
                        updating = true
                        Task {
                            updateMessage = await ToolUpdater.updateIfDue(force: true) ?? ""
                            versions["yt-dlp"] = await ToolUpdater.version(of: "yt-dlp")
                            updating = false
                        }
                    }
                    .disabled(updating)
                    Text(updateMessage).font(.caption).foregroundStyle(.secondary).lineLimit(2)
                }
                Text("YouTube changes often. When videos stop downloading, updating yt-dlp usually fixes it.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .task {
            versions["yt-dlp"] = await ToolUpdater.version(of: "yt-dlp")
            versions["ffmpeg"] = await ToolUpdater.version(of: "ffmpeg")
        }
    }
}

struct BrowserSettings: View {
    @AppStorage(Prefs.browserIntegration) private var enabled = true
    @AppStorage(Prefs.askBeforeBrowserDownloads) private var ask = true

    var body: some View {
        Form {
            Toggle("Accept downloads from the Haul browser extension", isOn: $enabled)
                .onChange(of: enabled) { on in on ? BrowserBridge.shared.start() : BrowserBridge.shared.stop() }
            Toggle("Show the download dialog before starting", isOn: $ask)
            LabeledContent("Status", value: BrowserBridge.shared.isRunning ? "Listening on this Mac only (port \(BrowserBridge.port))" : "Off")
            Section("Install the extension") {
                LabeledContent("Extension", value: ExtensionStatus.shared.lastSeen.map { "Connected (last seen \($0.formatted(.relative(presentation: .named))))" } ?? "Not connected yet")
                ExtensionSetupButton(title: "Set Up Browser Extension…")
                Text("Safari and other apps: copy a link and Haul offers to download it, or drag a link onto the Haul icon.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
    }
}

struct ScheduleSettings: View {
    @AppStorage(Prefs.scheduleEnabled) private var enabled = false
    @AppStorage(Prefs.scheduleTime) private var seconds = 2 * 3600
    @AppStorage(Prefs.whenDone) private var whenDone = "nothing"

    private var time: Binding<Date> {
        Binding(
            get: { Calendar.current.startOfDay(for: Date()).addingTimeInterval(TimeInterval(seconds)) },
            set: { seconds = Int($0.timeIntervalSince(Calendar.current.startOfDay(for: $0))) })
    }

    var body: some View {
        Form {
            Toggle("Start scheduled downloads every day at", isOn: $enabled)
            DatePicker("Time", selection: time, displayedComponents: .hourAndMinute).disabled(!enabled)
            Text("Use “Download Later” when adding a download to schedule it.").font(.caption).foregroundStyle(.secondary)
            Picker("When all downloads finish", selection: $whenDone) {
                Text("Do nothing").tag("nothing")
                Text("Put the Mac to sleep").tag("sleep")
            }
            Text("While downloading, Haul keeps the Mac from sleeping on its own.").font(.caption).foregroundStyle(.secondary)
        }
        .formStyle(.grouped)
    }
}
