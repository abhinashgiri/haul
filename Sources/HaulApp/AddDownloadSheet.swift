import AppKit
import UniformTypeIdentifiers
import HaulCore
import SwiftUI

enum VideoSites {
    static let hosts = ["youtube.com", "youtu.be", "vimeo.com", "dailymotion.com", "twitch.tv", "x.com", "twitter.com",
                        "instagram.com", "facebook.com", "fb.watch", "tiktok.com", "reddit.com", "soundcloud.com",
                        "bilibili.com", "bandcamp.com", "ted.com", "streamable.com", "rumble.com"]

    static func isVideoPage(_ url: URL) -> Bool {
        let host = url.host?.lowercased() ?? ""
        return hosts.contains { host == $0 || host.hasSuffix("." + $0) }
    }

    static func isPlaylist(_ url: URL) -> Bool {
        guard isVideoPage(url) else { return false }
        let query = url.query ?? ""
        let path = url.path.lowercased()
        if path.hasPrefix("/playlist") { return true }
        if query.contains("list=") && !query.contains("v=") { return true }
        // Whole channels: youtube.com/@name or /@name/videos
        return path.hasPrefix("/@") || path.hasPrefix("/channel/") || path.hasPrefix("/c/")
    }
}

struct AddDownloadSheet: View {
    let pending: PendingAdd
    @EnvironmentObject var store: DownloadStore
    @Environment(\.dismiss) private var dismiss
    @AppStorage(Prefs.defaultQuality) private var defaultQuality = "1080"
    @AppStorage(Prefs.connections) private var defaultConnections = 8
    @AppStorage(Prefs.adaptiveConnections) private var adaptive = true
    @AppStorage(Prefs.speedLimitKB) private var defaultLimitKB = 0
    @AppStorage(Prefs.fileExistsAction) private var fileExistsSetting = "ask"
    @AppStorage(Prefs.sortIntoFolders) private var sortIntoFolders = false
    @ObservedObject private var queues = QueueStore.shared

    private enum Phase {
        case idle, checking
        /// A video page being looked up (a few seconds). Everything but the quality can be chosen meanwhile.
        case lookingUp
        case file(RemoteInfo)
        case media(MediaInfo, [QualityOption])
        case playlist(String, [(id: String, title: String, url: String)])
        case failed(String)
    }

    @State private var link = ""
    @State private var phase: Phase = .idle
    @State private var fileName = ""
    @State private var qualityID = ""
    @State private var playlistQuality = "1080"
    @State private var folder = Prefs.folder
    @State private var checkTask: Task<Void, Never>?
    /// This download only. 0 = as in Settings.
    @State private var connectionChoice = 0
    /// This download only, KB/s. -1 = as in Settings, 0 = no limit.
    @State private var limitChoice = -1
    /// The queue the download joins ("Download Later" waits there until the queue starts).
    @State private var queueID = DownloadQueue.mainID
    /// Files only: check for new versions later ("Keep this file up to date").
    @State private var keepInSync = false
    /// When a file with this name is already in the folder. nil = as in Settings (which may ask).
    @State private var ifExists: FileExistsChoice?
    @State private var showingZipPreview = false

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(pending.fromBrowser ? "Download from Browser" : "Add Download").font(.title2.weight(.semibold))

            HStack {
                TextField("Paste a link to a file (http, https, ftp) or video page", text: $link)
                    .textFieldStyle(.roundedBorder)
                    .onSubmit(check)
                Button("Check", action: check).disabled(URL(string: link.trimmed)?.scheme == nil)
            }

            content.frame(minHeight: 120, alignment: .top)

            if ready || isLookingUp { limitsRow }

            HStack {
                Text("Save to").foregroundStyle(.secondary)
                Button {
                    chooseFolder()
                } label: {
                    Label(folder.lastPathComponent, systemImage: "folder").lineLimit(1)
                }
                Spacer()
                Picker("Queue", selection: $queueID) {
                    ForEach(queues.queues) { Text($0.name).tag($0.id) }
                }
                .fixedSize()
                .help("The queue this download belongs to. “Download Later” waits there until the queue starts.")
            }

            HStack {
                Spacer()
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Download Later") { add(start: false) }.disabled(!ready)
                    .help("Add it to “\(queues.name(of: queueID))” without starting it; it starts with the queue (or from the list)")
                Button("Download Now") { add(start: true) }.keyboardShortcut(.defaultAction).disabled(!ready)
            }
        }
        .padding(20)
        .frame(width: 560)
        .onAppear {
            link = pending.url
            if let name = pending.suggestedName { fileName = name }
            playlistQuality = defaultQuality
            if !link.isEmpty { check() }
        }
        .onDisappear { checkTask?.cancel() }
        .sheet(isPresented: $showingZipPreview) {
            if let url = URL(string: link.trimmed) {
                ZipPreviewView(url: url, headers: pending.headers, fileName: fileName.trimmed)
            }
        }
    }

    @ViewBuilder private var content: some View {
        switch phase {
        case .idle:
            Text("Haul splits files across several connections, and picks the best quality on video pages (YouTube and about 1,000 other sites).")
                .font(.callout).foregroundStyle(.secondary)
        case .checking:
            HStack(spacing: 8) { ProgressView().controlSize(.small); Text("Checking the link…").foregroundStyle(.secondary) }
        case .lookingUp:
            HStack(alignment: .top, spacing: 12) {
                RoundedRectangle(cornerRadius: 6).fill(.quaternary).frame(width: 160, height: 90)
                    .overlay { ProgressView().controlSize(.small) }
                VStack(alignment: .leading, spacing: 4) {
                    Text("Looking up the video…").font(.headline)
                    Text("The qualities appear here in a few seconds. You can already choose the folder and the queue.")
                        .font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }
            }
        case .failed(let message):
            Label(message, systemImage: "exclamationmark.triangle").foregroundStyle(.red)
        case .file(let info):
            fileDetails(info)
        case .media(let info, let options):
            mediaDetails(info, options)
        case .playlist(let title, let entries):
            playlistDetails(title, entries)
        }
    }

    private func fileDetails(_ info: RemoteInfo) -> some View {
        HStack(alignment: .top, spacing: 12) {
            Image(nsImage: NSWorkspace.shared.icon(for: .init(filenameExtension: (fileName as NSString).pathExtension) ?? .data))
                .resizable().frame(width: 48, height: 48)
            VStack(alignment: .leading, spacing: 6) {
                TextField("File name", text: $fileName).textFieldStyle(.roundedBorder)
                HStack(spacing: 14) {
                    Label(info.size.map(Format.bytes) ?? "Unknown size", systemImage: "internaldrive")
                    Label(info.acceptsRanges ? "Resumable, multi-connection" : "Single connection, not resumable",
                          systemImage: info.acceptsRanges ? "bolt.horizontal" : "exclamationmark.circle")
                }
                .font(.caption).foregroundStyle(.secondary)
                Text(info.finalURL.host ?? "").font(.caption).foregroundStyle(.tertiary)
                HStack(spacing: 12) {
                    Toggle("Keep this file up to date", isOn: $keepInSync)
                        .help("Haul checks now and then whether the file changed on the server and downloads the new version (Settings › Sync)")
                    if canPreviewZip {
                        Button("Preview contents…") { showingZipPreview = true }
                            .help("List the files in this ZIP archive without downloading it")
                    }
                }
                .font(.callout)
                if fileExists { fileExistsRow }
            }
        }
    }

    /// Shown when a file with this name is already in the folder. When Settings says "Ask", this is the question
    /// (starting at "new name"), so nothing asks again after Download.
    @ViewBuilder private var fileExistsRow: some View {
        if let setting = FileExistsChoice(rawValue: fileExistsSetting) {
            Picker("“\(savedName)” already exists:", selection: $ifExists) {
                Text("As in Settings (\(setting.title.lowercased()))").tag(FileExistsChoice?.none)
                Divider()
                ForEach(FileExistsChoice.allCases) { Text($0.title).tag(Optional($0)) }
            }
            .font(.callout)
        } else {
            Picker("“\(savedName)” already exists:", selection: Binding(get: { ifExists ?? .rename }, set: { ifExists = $0 })) {
                ForEach(FileExistsChoice.allCases) { Text($0.title).tag($0) }
            }
            .font(.callout)
        }
    }

    private var savedName: String { Prober.sanitizeFilename(fileName.trimmed) }

    /// A file with the chosen name is already where this download would be saved.
    private var fileExists: Bool {
        let name = savedName
        guard !name.isEmpty else { return false }
        let dir = sortIntoFolders ? folder.appendingPathComponent(FileCategory.forFile(named: name).title, isDirectory: true) : folder
        return FileManager.default.fileExists(atPath: dir.appendingPathComponent(name).path)
    }

    /// ZIP archives over http(s) can be listed before downloading.
    private var canPreviewZip: Bool {
        guard let url = URL(string: link.trimmed), LinkDetection.isHTTP(url) else { return false }
        return savedName.lowercased().hasSuffix(".zip")
    }

    private func mediaDetails(_ info: MediaInfo, _ options: [QualityOption]) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .top, spacing: 12) {
                AsyncImage(url: info.thumbnail.flatMap(URL.init(string:))) { image in
                    image.resizable().aspectRatio(16 / 9, contentMode: .fill)
                } placeholder: {
                    Rectangle().fill(.quaternary)
                }
                .frame(width: 160, height: 90)
                .clipShape(RoundedRectangle(cornerRadius: 6))
                VStack(alignment: .leading, spacing: 4) {
                    Text(info.displayTitle).font(.headline).lineLimit(3)
                    Text([info.uploader, info.duration.map { Format.duration($0) }].compactMap { $0 }.joined(separator: " · "))
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
            Picker("Quality", selection: $qualityID) {
                ForEach(options) { option in
                    Text("\(option.label)   \(option.detail)").tag(option.id)
                }
            }
            if let chosen = options.first(where: { $0.id == qualityID }), !chosen.playsInQuickTime {
                Label("This format does not play in QuickTime on this Mac. IINA or VLC play it.", systemImage: "info.circle")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
    }

    private func playlistDetails(_ title: String, _ entries: [(id: String, title: String, url: String)]) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Label("\(title) — \(entries.count) videos", systemImage: "list.and.film").font(.headline)
            Picker("Quality for each video", selection: $playlistQuality) {
                Text("Best available").tag("best")
                Text("Up to 4K").tag("2160")
                Text("Up to 1440p").tag("1440")
                Text("Up to 1080p").tag("1080")
                Text("Up to 720p").tag("720")
                Text("Up to 480p").tag("480")
                Text("Audio only (M4A)").tag("audio")
                Text("Audio only (MP3)").tag("mp3")
            }
            ScrollView {
                VStack(alignment: .leading, spacing: 2) {
                    ForEach(Array(entries.prefix(200).enumerated()), id: \.offset) { i, e in
                        Text("\(i + 1). \(e.title)").font(.caption).lineLimit(1)
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .frame(height: 110)
        }
    }

    /// Connections and speed limit for this download only (like IDM's per-download settings).
    private var limitsRow: some View {
        HStack(spacing: 16) {
            Picker("Connections", selection: $connectionChoice) {
                Text("Default (\(connectionText(defaultConnections)))").tag(0)
                Divider()
                ForEach([1, 2, 4, 8, 12, 16, 24, 32], id: \.self) { Text(connectionText($0)).tag($0) }
            }
            .fixedSize()
            .disabled(!multiConnection)
            .help(multiConnection ? "How many connections this download may use"
                                  : "This server sends the file over one connection only")
            Picker("Speed limit", selection: $limitChoice) {
                Text("Default (\(defaultLimitKB > 0 ? Format.speed(Double(defaultLimitKB) * 1000) : "none"))").tag(-1)
                Divider()
                Text("None").tag(0)
                ForEach(Prefs.speedLimitChoicesKB, id: \.self) { kb in Text(Format.speed(Double(kb) * 1000)).tag(kb) }
            }
            .fixedSize()
            Spacer()
        }
        .font(.callout)
    }

    private func connectionText(_ n: Int) -> String { adaptive ? "up to \(n)" : "\(n)" }

    private var multiConnection: Bool {
        if case .file(let info) = phase { return info.acceptsRanges && info.size != nil }
        return true
    }

    private var isLookingUp: Bool { if case .lookingUp = phase { return true } else { return false } }

    private var ready: Bool {
        switch phase {
        case .file: return !fileName.trimmed.isEmpty
        case .media: return !qualityID.isEmpty
        case .playlist(_, let entries): return !entries.isEmpty
        default: return false
        }
    }

    // MARK: - Actions

    private func check() {
        guard let url = URL(string: link.trimmed), LinkDetection.isSupported(url) else {
            phase = .failed(LinkDetection.unsupportedMessage)
            return
        }
        checkTask?.cancel()
        phase = VideoSites.isVideoPage(url) && !VideoSites.isPlaylist(url) ? .lookingUp : .checking
        checkTask = Task { @MainActor in
            do {
                if LinkDetection.isFTP(url) {
                    // FTP links are always files.
                    let info = try await Prober.probe(url: url)
                    if fileName.isEmpty { fileName = info.suggestedFilename }
                    phase = .file(info)
                } else if VideoSites.isPlaylist(url) {
                    let list = try await MediaDownload.fetchPlaylist(url: url)
                    phase = .playlist(list.title, list.entries)
                } else if VideoSites.isVideoPage(url) {
                    try await loadMedia(url)
                } else {
                    let info = try await Prober.probe(url: url, headers: pending.headers)
                    if info.mimeType == "text/html" {
                        // A web page: look for a video on it, otherwise offer to save the page.
                        do { try await loadMedia(url); return } catch { try Task.checkCancellation() }
                    }
                    if fileName.isEmpty { fileName = info.suggestedFilename }
                    phase = .file(info)
                }
            } catch is CancellationError {
            } catch {
                if Task.isCancelled { return }   // another check has started, or the dialog is closed
                phase = .failed(LinkCredentials.redact(error.localizedDescription, password: url.password(percentEncoded: false)))
            }
        }
    }

    private func loadMedia(_ url: URL) async throws {
        // Shared with the download that follows (and with another dialog for the same page). Closing this dialog
        // cancels `checkTask`, which stops yt-dlp unless someone else is waiting for the same lookup.
        let info = try await MediaLookup.shared.info(for: url)
        try Task.checkCancellation()
        let options = QualityPicker.options(for: info)
        guard !options.isEmpty else { throw HaulError.tool("No downloadable video on this page.") }
        let preferred = QualityPicker.match(defaultQuality, in: options) ?? QualityPicker.defaultOption(options)
        qualityID = preferred?.id ?? options[0].id
        phase = .media(info, options)
    }

    private func add(start: Bool) {
        guard let url = URL(string: link.trimmed) else { return }
        let connections = connectionChoice > 0 ? connectionChoice : nil
        let limitKB = limitChoice >= 0 ? limitChoice : nil
        let queue = queueID == DownloadQueue.mainID ? nil : queueID
        switch phase {
        case .file:
            // A password in the link goes to the Keychain (in addFile, once it's added), never into the list.
            store.addFile(url: url, name: savedName, folder: folder, headers: pending.headers,
                          start: start, connections: connections, speedLimitKB: limitKB, queueID: queue,
                          keepInSync: keepInSync,
                          ifExists: fileExists ? (ifExists ?? (FileExistsChoice.settingAsks ? .rename : nil)) : nil)
            NetworkSettings.shared.forgetUnusedLinks()   // in case the add was skipped
        case .media(let info, let options):
            let option = options.first { $0.id == qualityID }
            let page = URL(string: info.webpage_url ?? "") ?? url
            store.addMedia(url: LinkCredentials.strip(page).url, title: info.displayTitle, option: option,
                           qualityID: qualityID, folder: folder, thumbnail: info.thumbnail.flatMap(URL.init(string:)),
                           headers: pending.headers, start: start, connections: connections, speedLimitKB: limitKB,
                           queueID: queue)
        case .playlist(_, let entries):
            for entry in entries {
                guard let videoURL = URL(string: entry.url) else { continue }
                store.addMedia(url: LinkCredentials.strip(videoURL).url, title: entry.title, option: nil, qualityID: playlistQuality,
                               folder: folder, thumbnail: nil, start: start, connections: connections, speedLimitKB: limitKB,
                               queueID: queue)
            }
        default: return
        }
        dismiss()
    }

    private func chooseFolder() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.canCreateDirectories = true
        panel.directoryURL = folder
        if panel.runModal() == .OK, let url = panel.url { folder = url }
    }
}

extension String {
    var trimmed: String { trimmingCharacters(in: .whitespacesAndNewlines) }
}
