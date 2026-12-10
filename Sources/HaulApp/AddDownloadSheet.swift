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

    private enum Phase {
        case idle, checking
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

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(pending.fromBrowser ? "Download from Browser" : "Add Download").font(.title2.weight(.semibold))

            HStack {
                TextField("Paste a link to a file or video page", text: $link)
                    .textFieldStyle(.roundedBorder)
                    .onSubmit(check)
                Button("Check", action: check).disabled(URL(string: link.trimmed)?.scheme == nil)
            }

            content.frame(minHeight: 120, alignment: .top)

            if ready { limitsRow }

            HStack {
                Text("Save to").foregroundStyle(.secondary)
                Button {
                    chooseFolder()
                } label: {
                    Label(folder.lastPathComponent, systemImage: "folder").lineLimit(1)
                }
                Spacer()
            }

            HStack {
                Spacer()
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Download Later") { add(start: false) }.disabled(!ready)
                    .help("Add it as scheduled; start it from the list or at the scheduled time")
                Button("Download") { add(start: true) }.keyboardShortcut(.defaultAction).disabled(!ready)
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
    }

    @ViewBuilder private var content: some View {
        switch phase {
        case .idle:
            Text("Haul splits files across several connections, and picks the best quality on video pages (YouTube and about 1,000 other sites).")
                .font(.callout).foregroundStyle(.secondary)
        case .checking:
            HStack(spacing: 8) { ProgressView().controlSize(.small); Text("Checking the link…").foregroundStyle(.secondary) }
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
            }
        }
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
        guard let url = URL(string: link.trimmed), ["http", "https"].contains(url.scheme?.lowercased() ?? "") else {
            phase = .failed("That does not look like a web link.")
            return
        }
        checkTask?.cancel()
        phase = .checking
        checkTask = Task { @MainActor in
            do {
                if VideoSites.isPlaylist(url) {
                    let list = try await MediaDownload.fetchPlaylist(url: url)
                    phase = .playlist(list.title, list.entries)
                } else if VideoSites.isVideoPage(url) {
                    try await loadMedia(url)
                } else {
                    let info = try await Prober.probe(url: url, headers: pending.headers)
                    if info.mimeType == "text/html" {
                        // A web page: look for a video on it, otherwise offer to save the page.
                        do { try await loadMedia(url); return } catch {}
                    }
                    if fileName.isEmpty { fileName = info.suggestedFilename }
                    phase = .file(info)
                }
            } catch is CancellationError {
            } catch {
                phase = .failed(error.localizedDescription)
            }
        }
    }

    private func loadMedia(_ url: URL) async throws {
        let info = try await MediaDownload.fetchInfo(url: url)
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
        switch phase {
        case .file:
            store.addFile(url: url, name: Prober.sanitizeFilename(fileName), folder: folder, headers: pending.headers,
                          start: start, connections: connections, speedLimitKB: limitKB)
        case .media(let info, let options):
            let option = options.first { $0.id == qualityID }
            store.addMedia(url: URL(string: info.webpage_url ?? "") ?? url, title: info.displayTitle, option: option,
                           qualityID: qualityID, folder: folder, thumbnail: info.thumbnail.flatMap(URL.init(string:)),
                           headers: pending.headers, start: start, connections: connections, speedLimitKB: limitKB)
        case .playlist(_, let entries):
            for entry in entries {
                guard let videoURL = URL(string: entry.url) else { continue }
                store.addMedia(url: videoURL, title: entry.title, option: nil, qualityID: playlistQuality,
                               folder: folder, thumbnail: nil, start: start, connections: connections, speedLimitKB: limitKB)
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
