import AppKit
import HaulCore
import SwiftUI

struct SettingsView: View {
    var body: some View {
        TabView {
            GeneralSettings().tabItem { Label("General", systemImage: "gearshape") }
            VideoSettings().tabItem { Label("Video", systemImage: "film") }
            BrowserSettings().tabItem { Label("Browser", systemImage: "globe") }
            NetworkSettingsView().tabItem { Label("Network", systemImage: "network") }
            QueuesSettings().tabItem { Label("Queues", systemImage: "list.bullet") }
            SyncSettingsView().tabItem { Label("Sync", systemImage: "arrow.triangle.2.circlepath") }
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
    @AppStorage(Prefs.checkForUpdates) private var checkForUpdates = true
    @AppStorage(Prefs.fileExistsAction) private var fileExists = "ask"
    @AppStorage(Prefs.showCompleteDialog) private var completeDialog = true
    @AppStorage(Prefs.soundOnComplete) private var soundOnComplete = true
    @AppStorage(Prefs.soundOnFail) private var soundOnFail = true
    @AppStorage(Prefs.antivirusEnabled) private var antivirus = false
    @AppStorage(Prefs.antivirusProgram) private var antivirusProgram = ""
    @AppStorage(Prefs.antivirusArguments) private var antivirusArguments = "[File]"
    @AppStorage(Prefs.quotaEnabled) private var quota = false
    @AppStorage(Prefs.quotaMB) private var quotaMB = 500
    @AppStorage(Prefs.quotaMinutes) private var quotaMinutes = 60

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
            Toggle("Notify when downloads finish or fail", isOn: $notify)
            Picker("When a file already exists", selection: $fileExists) {
                Text("Ask in the Add dialog (otherwise a new name)").tag("ask")
                ForEach(FileExistsChoice.allCases) { Text($0.title).tag($0.rawValue) }
            }

            Section("Updates") {
                Toggle("Tell me when a new version of Haul is out", isOn: $checkForUpdates)
                CheckForUpdatesButton()
                Text("Haul asks GitHub once a week and never installs anything by itself.")
                    .font(.caption).foregroundStyle(.secondary)
            }

            Section("After downloading") {
                Toggle("Show the “Download complete” box", isOn: $completeDialog)
                Toggle("Play a sound when a download finishes", isOn: $soundOnComplete)
                Toggle("Play a sound when a download fails", isOn: $soundOnFail)
                Toggle("Check finished files with my antivirus program", isOn: $antivirus)
                if antivirus {
                    LabeledContent("Program") {
                        HStack {
                            Text(antivirusProgram.isEmpty ? "None" : (antivirusProgram as NSString).abbreviatingWithTildeInPath)
                                .lineLimit(1).truncationMode(.middle)
                            Button("Choose…") { chooseProgram() }
                        }
                    }
                    TextField("Arguments", text: $antivirusArguments)
                }
                Text("macOS already checks downloaded files with its built-in protection (XProtect) when you open them. "
                     + "Turn this on only to run another scanner too; “[File]” in the arguments is replaced by the file. "
                     + "A problem it reports is shown on the download.")
                    .font(.caption).foregroundStyle(.secondary)
            }

            Section("Download quota") {
                Toggle("Limit how much is downloaded", isOn: $quota)
                Stepper("At most \(quotaMB) MB", value: $quotaMB, in: 10...100_000, step: quotaMB >= 1000 ? 500 : 50)
                    .disabled(!quota)
                Picker("Every", selection: $quotaMinutes) {
                    ForEach([15, 30, 60, 120, 180, 360, 720, 1440], id: \.self) { m in
                        Text(m < 60 ? "\(m) minutes" : m == 60 ? "hour" : m == 1440 ? "day" : "\(m / 60) hours").tag(m)
                    }
                }
                .disabled(!quota)
                Text("When the quota is reached, downloads wait and continue by themselves when the period ends.")
                    .font(.caption).foregroundStyle(.secondary)
            }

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

    private func chooseProgram() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = false
        panel.canChooseFiles = true
        panel.treatsFilePackagesAsDirectories = true
        panel.message = "Choose the scanner's command-line program"
        if panel.runModal() == .OK, let url = panel.url { antivirusProgram = url.path }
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

/// Settings › Queues: the queues with their schedules; edit, add, delete.
struct QueuesSettings: View {
    @ObservedObject private var queues = QueueStore.shared
    @State private var editing: DownloadQueue?

    var body: some View {
        Form {
            Section {
                ForEach(queues.queues) { q in
                    HStack {
                        VStack(alignment: .leading, spacing: 2) {
                            Text(q.name)
                            Text(QueueScheduler.summary(q.schedule) + (q.whenDone == .nothing ? "" : " · then: " + q.whenDone.title.lowercased()))
                                .font(.caption).foregroundStyle(.secondary)
                        }
                        Spacer()
                        Button("Edit…") { editing = q }
                        if !q.isMain {
                            Button(role: .destructive) { DownloadStore.shared.deleteQueue(q.id) } label: { Image(systemName: "trash") }
                                .buttonStyle(.borderless)
                                .help("Delete the queue (its downloads move to the main queue)")
                        }
                    }
                }
                Button("New Queue") { editing = queues.newDraft() }   // added to the list only on Save
            } footer: {
                Text("Each queue can start and stop at set times, download a set number of files at a time and do something when it's done. "
                     + "Right-click downloads in the list to move them to another queue.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .sheet(item: $editing) { q in
            QueueEditor(queue: q) { editing = nil }
        }
        .frame(minHeight: 430)   // room for the queue editor sheet (the Settings window is only as tall as its tab)
    }
}

/// A queue's settings: name, files at a time, retries, schedule, when done.
struct QueueEditor: View {
    @State var queue: DownloadQueue
    /// The sheet's height: the form scrolls inside it and Cancel/Save stay below it. Fits the main window's smallest
    /// size (420) and the Settings window's Queues tab.
    var height: CGFloat = 400
    let close: () -> Void
    @AppStorage(Prefs.maxSimultaneous) private var globalMax = 3

    private enum Repeat: Hashable { case daily, days, once }

    private var repeatMode: Binding<Repeat> {
        Binding(get: { queue.schedule.onceOn != nil ? .once : queue.schedule.days.isEmpty ? .daily : .days },
                set: { mode in
                    switch mode {
                    case .daily: queue.schedule.onceOn = nil; queue.schedule.days = []
                    case .days:
                        queue.schedule.onceOn = nil
                        if queue.schedule.days.isEmpty { queue.schedule.days = [2, 3, 4, 5, 6] }
                    case .once: queue.schedule.onceOn = queue.schedule.onceOn ?? QueueScheduler.nextStart(
                        { var s = queue.schedule; s.enabled = true; s.days = []; s.onceOn = nil; return s }()) ?? Date()
                    }
                })
    }

    private func time(_ minutes: Binding<Int>) -> Binding<Date> {
        Binding(get: { QueueTimer.time(minutesAfterMidnight: minutes.wrappedValue, on: Date(), calendar: .current) ?? Date() },
                set: {
                    let c = Calendar.current.dateComponents([.hour, .minute], from: $0)
                    minutes.wrappedValue = (c.hour ?? 0) * 60 + (c.minute ?? 0)
                })
    }

    private var hasStop: Binding<Bool> {
        Binding(get: { queue.schedule.stopMinutes != nil },
                set: { queue.schedule.stopMinutes = $0 ? (queue.schedule.startMinutes + 6 * 60) % (24 * 60) : nil })
    }

    private var stopMinutes: Binding<Int> {
        Binding(get: { queue.schedule.stopMinutes ?? 0 }, set: { queue.schedule.stopMinutes = $0 })
    }

    private var onceDate: Binding<Date> {
        Binding(get: { queue.schedule.onceOn ?? Date() }, set: { queue.schedule.onceOn = $0 })
    }

    var body: some View {
        VStack(spacing: 0) {
            Form {
                TextField("Name", text: $queue.name)
                Picker("Files at a time", selection: $queue.maxSimultaneous) {
                    Text("Shared (\(globalMax), from Settings › General)").tag(0)
                    ForEach(1...10, id: \.self) { Text("\($0)").tag($0) }
                }
                Section("Schedule") {
                    Toggle("Start this queue at a set time", isOn: $queue.schedule.enabled)
                    Group {
                        DatePicker("Start at", selection: time($queue.schedule.startMinutes), displayedComponents: .hourAndMinute)
                        Toggle("Stop at a set time", isOn: hasStop)
                        if queue.schedule.stopMinutes != nil {
                            DatePicker("Stop at", selection: time(stopMinutes), displayedComponents: .hourAndMinute)
                        }
                        Picker("Repeat", selection: repeatMode) {
                            Text("Every day").tag(Repeat.daily)
                            Text("On these days").tag(Repeat.days)
                            Text("Once").tag(Repeat.once)
                        }
                        if queue.schedule.onceOn != nil {
                            DatePicker("On", selection: onceDate, displayedComponents: .date)
                        } else if !queue.schedule.days.isEmpty {
                            WeekdayPicker(days: $queue.schedule.days)
                        }
                    }
                    .disabled(!queue.schedule.enabled)
                    Text(queue.schedule.enabled
                         ? (QueueScheduler.nextStart(queue.schedule).map { "Next start: " + $0.formatted(date: .abbreviated, time: .shortened) } ?? "No start time ahead.")
                         : "Start it by hand: right-click the queue in the sidebar › Start Queue. “Download Later” puts new downloads in the main queue to wait.")
                        .font(.caption).foregroundStyle(.secondary)
                }
                Section("When the queue is done") {
                    Picker("Then", selection: $queue.whenDone) {
                        ForEach(WhenDoneAction.allCases) { Text($0.title).tag($0) }
                    }
                    Text("Haul asks for 30 seconds before the Mac goes to sleep or shuts down, so you can cancel. Not when you stop the queue yourself.")
                        .font(.caption).foregroundStyle(.secondary)
                }
                Section("Retries") {
                    Stepper(queue.retryCount == 0 ? "Don't retry failed downloads" : "Retry failed downloads up to \(queue.retryCount) times",
                            value: $queue.retryCount, in: 0...20)
                    Stepper("Wait \(RetryPolicy.wait(TimeInterval(queue.retryDelaySeconds))) between tries",
                            value: $queue.retryDelaySeconds, in: 5...3600, step: queue.retryDelaySeconds >= 120 ? 60 : 5)
                    Text("Only for problems that may pass: the network dropped, timeouts, a busy server. Not for missing files or a full disk.")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
            .formStyle(.grouped)   // a grouped Form scrolls by itself
            .frame(maxHeight: .infinity)
            Divider()
            HStack {
                Spacer()
                Button("Cancel") { close() }.keyboardShortcut(.cancelAction)
                Button("Save") {
                    let moves = QueueStore.shared.update(queue)
                    if !moves.isEmpty { DownloadStore.shared.moveToQueue(moves, queueID: queue.id) }
                    DownloadStore.shared.queuesChanged()
                    close()
                }
                .keyboardShortcut(.defaultAction)
            }
            .padding(12)
        }
        .frame(width: 480, height: height)
    }
}

/// S M T W T F S toggles (Calendar weekdays 1…7, in the user's first-weekday order).
struct WeekdayPicker: View {
    @Binding var days: [Int]

    var body: some View {
        let cal = Calendar.current
        let order = (0..<7).map { (cal.firstWeekday - 1 + $0) % 7 + 1 }
        HStack(spacing: 4) {
            ForEach(order, id: \.self) { day in
                Toggle(cal.veryShortWeekdaySymbols[day - 1], isOn: Binding(
                    get: { days.contains(day) },
                    set: { on in
                        if on { days = Array(Set(days + [day])).sorted() } else if days.count > 1 { days.removeAll { $0 == day } }
                    }))
                .toggleStyle(.button)
                .help(cal.weekdaySymbols[day - 1])
            }
        }
    }
}

/// Settings › Sync: the synchronization queue ("Keep this file up to date").
struct SyncSettingsView: View {
    @AppStorage(Prefs.syncEnabled) private var enabled = true
    @AppStorage(Prefs.syncIntervalMinutes) private var interval = 1440
    @AppStorage(Prefs.syncKeepBackup) private var keepBackup = false

    var body: some View {
        Form {
            Toggle("Check files kept up to date for new versions", isOn: $enabled)
            Picker("How often", selection: $interval) {
                ForEach(SyncSettings.intervalChoices, id: \.minutes) { Text($0.label).tag($0.minutes) }
            }
            .disabled(!enabled)
            Toggle("Keep the previous version (“name (previous).ext”)", isOn: $keepBackup)
            Text("Right-click a finished download › Keep Up to Date. Haul asks the server whether the file changed "
                 + "(its tag, date or size) and downloads the new version, which replaces the old file once it's complete. "
                 + "Files kept up to date are listed under Queues › Kept Up to Date.")
                .font(.caption).foregroundStyle(.secondary)
        }
        .formStyle(.grouped)
    }
}
