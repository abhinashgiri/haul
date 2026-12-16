import AppKit
import UniformTypeIdentifiers
import HaulCore
import SwiftUI

struct DownloadRow: View {
    let item: DownloadItem
    /// Show which queue it's in (not needed when the list shows one queue).
    var showQueue = true
    @EnvironmentObject var store: DownloadStore
    /// For "Checking for a new version…" while a sync check runs.
    @ObservedObject private var sync = SyncChecker.shared

    var body: some View {
        HStack(spacing: 12) {
            FileIcon(item: item)
                .frame(width: 34, height: 34)

            VStack(alignment: .leading, spacing: 4) {
                HStack(alignment: .firstTextBaseline, spacing: 6) {
                    Text(item.displayName).font(.body.weight(.medium)).lineLimit(1).truncationMode(.middle)
                    if let q = item.qualityLabel, item.kind == .media {
                        badge(q)
                    }
                    if showQueue, item.queueKey != DownloadQueue.mainID {
                        badge(QueueStore.shared.name(of: item.queueKey))
                    }
                    if item.keepsInSync {
                        Image(systemName: "arrow.triangle.2.circlepath").font(.caption2).foregroundStyle(.secondary)
                            .help("Kept up to date")
                    }
                }
                if showsBar {
                    if item.segments.count > 1, item.status == .downloading {
                        SegmentBar(segments: item.segments, total: item.total ?? 0)
                            .frame(height: 6)
                    } else {
                        ProgressView(value: item.fraction ?? 0)
                            .progressViewStyle(.linear)
                            .opacity(item.fraction == nil && item.status != .merging ? 0.3 : 1)
                    }
                }
                if item.waitingToRetry {
                    // Counts down by itself.
                    TimelineView(.periodic(from: .now, by: 1)) { context in
                        Text(retryLine(now: context.date))
                            .font(.caption).monospacedDigit().foregroundStyle(.orange).lineLimit(1)
                    }
                } else {
                    Text(statusLine)
                        .font(.caption).monospacedDigit()
                        .foregroundStyle(lineStyle)
                        .lineLimit(1)
                }
            }

            Spacer(minLength: 8)
            actions
        }
        .padding(.vertical, 4)
        .contentShape(Rectangle())
    }

    private func badge(_ text: String) -> some View {
        Text(text).font(.caption2.weight(.semibold))
            .padding(.horizontal, 5).padding(.vertical, 1)
            .background(.quaternary, in: RoundedRectangle(cornerRadius: 4))
    }

    private var lineStyle: AnyShapeStyle {
        if item.status == .failed { return AnyShapeStyle(.red) }
        if item.status == .completed, item.error != nil { return AnyShapeStyle(.orange) }   // antivirus warning
        return AnyShapeStyle(.secondary)
    }

    private var showsBar: Bool { item.status != .completed && item.status != .failed }

    @ViewBuilder private var actions: some View {
        HStack(spacing: 4) {
            switch item.status {
            case .downloading, .fetching, .merging, .queued, .scheduled:
                iconButton("pause.fill", help: "Pause") { store.pause(item.id) }
            case .paused:
                iconButton("play.fill", help: "Resume") { store.resume(item.id) }
            case .failed:
                iconButton("arrow.clockwise", help: item.waitingToRetry ? "Retry now" : "Retry") { store.resume(item.id) }
            case .completed:
                EmptyView()
            }
            iconButton("magnifyingglass", help: "Show in Finder") { store.reveal(item) }
            iconButton("xmark", help: item.status == .completed ? "Remove from list" : "Cancel and remove") {
                store.remove(item.id)
            }
        }
    }

    private func iconButton(_ symbol: String, help: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: symbol).frame(width: 22, height: 22)
        }
        .buttonStyle(.borderless)
        .help(help)
    }

    /// "Retrying in 25 s (2/5) · <why it failed>".
    private func retryLine(now: Date) -> String {
        let tries = item.retryCount ?? 0
        let max = Swift.max(QueueStore.shared.queue(item.queueKey)?.retryCount ?? tries, tries)
        let wait = RetryPolicy.wait((item.retryAt ?? now).timeIntervalSince(now))
        return "Retrying in \(wait) (\(tries)/\(max))" + (item.error.map { " · " + $0 } ?? "")
    }

    private var statusLine: String {
        let received = Format.bytes(item.received)
        let total = item.total.map { " of " + Format.bytes($0) } ?? ""
        switch item.status {
        case .queued:
            if let note = item.phaseNote { return note }
            return (item.replace == .syncUpdate ? "New version waiting · " : "Waiting · ") + host
        case .scheduled: return "Scheduled · " + host
        case .fetching: return item.phaseNote ?? "Looking up…"
        case .merging: return item.phaseNote ?? "Finishing…"
        case .paused:
            return item.received > 0 ? "Paused · \(received)\(total)" : "Paused"
        case .failed: return item.error ?? "Failed"
        case .completed:
            if let warning = item.error { return warning }
            let size = item.total.map(Format.bytes) ?? ""
            let when = item.completed.map { date -> String in
                let f = RelativeDateTimeFormatter()
                f.dateTimeStyle = .named
                return f.localizedString(for: min(date, Date()), relativeTo: Date())
            } ?? ""
            var parts = [size, host, when]
            if item.keepsInSync {
                parts.append(sync.busy.contains(item.id) ? "Checking for a new version…" : item.sync?.lastResult ?? "Kept up to date")
            }
            return parts.filter { !$0.isEmpty }.joined(separator: " · ")
        case .downloading:
            var parts = ["\(received)\(total)", Format.speed(item.speed)]
            if let eta = item.eta { parts.append(Format.duration(eta) + " left") }
            if item.connections > 0 { parts.append("\(item.connections) connection\(item.connections == 1 ? "" : "s")") }
            if let f = item.fraction { parts.insert(String(format: "%.0f%%", f * 100), at: 0) }
            if let note = item.phaseNote { parts.append(note) }
            return parts.joined(separator: " · ")
        }
    }

    private var host: String { item.url.host ?? "" }
}

/// IDM-style bar: one strip per range, filled as its bytes arrive. Active ranges are brighter.
struct SegmentBar: View {
    let segments: [SegmentSnapshot]
    let total: Int64

    var body: some View {
        GeometryReader { geo in
            let width = geo.size.width
            ZStack(alignment: .leading) {
                RoundedRectangle(cornerRadius: 3).fill(.quaternary)
                if total > 0 {
                    ForEach(Array(segments.enumerated()), id: \.offset) { _, s in
                        let x = CGFloat(Double(s.start) / Double(total)) * width
                        let filled = CGFloat(Double(s.received) / Double(total)) * width
                        Rectangle()
                            .fill(s.active ? Color.accentColor : Color.accentColor.opacity(0.65))
                            .frame(width: max(0, filled), height: geo.size.height)
                            .offset(x: x)
                    }
                }
            }
            .clipShape(RoundedRectangle(cornerRadius: 3))
        }
    }
}

struct FileIcon: View {
    let item: DownloadItem

    var body: some View {
        if let saved = item.savedPath, FileManager.default.fileExists(atPath: saved.path) {
            Image(nsImage: NSWorkspace.shared.icon(forFile: saved.path)).resizable().interpolation(.high)
        } else if item.kind == .media, let thumb = item.thumbnail {
            AsyncImage(url: thumb) { image in
                image.resizable().aspectRatio(contentMode: .fill)
            } placeholder: {
                Image(systemName: item.category.symbol).font(.title2).foregroundStyle(.secondary)
            }
            .clipShape(RoundedRectangle(cornerRadius: 5))
        } else {
            let ext = (item.displayName as NSString).pathExtension
            Image(nsImage: NSWorkspace.shared.icon(for: .init(filenameExtension: ext.isEmpty ? "txt" : ext) ?? .data))
                .resizable().interpolation(.high)
        }
    }
}
