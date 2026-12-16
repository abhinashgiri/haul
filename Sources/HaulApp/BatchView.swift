import AppKit
import HaulCore
import SwiftUI

/// Tasks › Add Batch Download… (IDM's batch download, port of the Windows "Add many downloads" window): a pattern
/// like file[001-100].zip — or IDM's * with from/to — or a pasted list of links, previewed as a pick list before
/// adding.
@MainActor
final class BatchModel: ObservableObject {
    enum Source: Hashable { case pattern, list }
    enum PatternMode: Hashable { case brackets, wildcard }

    @Published var source = Source.pattern { didSet { refresh() } }
    @Published var mode = PatternMode.brackets { didSet { refresh() } }
    @Published var pattern = "" { didSet { scheduleRefresh() } }
    @Published var from = "1" { didSet { scheduleRefresh() } }
    @Published var to = "10" { didSet { scheduleRefresh() } }
    @Published var zeroPad = 0 { didSet { refresh() } }
    @Published var step = "1" { didSet { scheduleRefresh() } }
    @Published var listText = "" { didSet { scheduleRefresh() } }
    /// What the preview says ("100 links…", or why the pattern can't be used).
    @Published private(set) var message = ""
    @Published private(set) var bad = false
    let pick = PickListModel()
    private var pending: DispatchWorkItem?

    init() {
        if let text = NSPasteboard.general.string(forType: .string), let link = LinkDetection.asWebLink(text) {
            pattern = link.absoluteString
        }
        refresh()
    }

    private func scheduleRefresh() {
        pending?.cancel()
        let work = DispatchWorkItem { [weak self] in self?.refresh() }
        pending = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.3, execute: work)
    }

    func refresh() {
        pending?.cancel()
        var entries: [LinkEntry] = []
        switch source {
        case .pattern:
            if pattern.trimmingCharacters(in: .whitespaces).isEmpty {
                message = mode == .wildcard ? "Type a link with a * in it."
                    : "Type a link with a range, for example https://example.com/file[001-100].zip"
                bad = true
                break
            }
            let result = mode == .wildcard
                ? Batch.expandWildcard(pattern, from: from, to: to, zeroPad: zeroPad, step: Int(step.trimmingCharacters(in: .whitespaces)) ?? 0)
                : Batch.expand(pattern)
            if let error = result.error {
                message = error
                bad = true
            } else if result.tooMany {
                entries = result.urls.map { LinkEntry(url: $0) }
                message = "This makes \(Self.count(result.total)) links. Haul adds at most \(Batch.defaultLimit.formatted()) at a time — make the range smaller, or add it in parts. The first \(Batch.defaultLimit.formatted()) are shown."
                bad = true
            } else {
                entries = result.urls.map { LinkEntry(url: $0) }
                message = "\(Self.count(result.total)) link\(result.total == 1 ? "" : "s"). Untick any you don't want."
                bad = false
            }
        case .list:
            let imported = LinkLists.parseText(listText)
            entries = imported.links
            bad = false
            message = imported.links.isEmpty
                ? (listText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? "Paste links above, one per line."
                    : "No links found. Links must start with http://, https://, ftp:// or ftps://.")
                : "\(imported.links.count.formatted()) links."
            if !imported.warnings.isEmpty {
                message += "\n" + imported.warnings.prefix(4).joined(separator: "\n")
                    + (imported.warnings.count > 4 ? "\n…and \(imported.warnings.count - 4) more notes." : "")
            }
        }
        pick.setEntries(entries)
    }

    static func count(_ n: Int64) -> String { n == Int64.max ? "more than 9 quintillion" : n.formatted() }

    func pasteList() {
        guard let text = NSPasteboard.general.string(forType: .html) ?? NSPasteboard.general.string(forType: .string) else { return }
        listText = text
    }
}

struct BatchView: View {
    @ObservedObject var model: BatchModel
    @ObservedObject private var pick: PickListModel

    init(model: BatchModel) {
        self.model = model
        pick = model.pick
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Picker("", selection: $model.source) {
                Text("Numbered files (pattern)").tag(BatchModel.Source.pattern)
                Text("List of links").tag(BatchModel.Source.list)
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .frame(maxWidth: 420)

            if model.source == .pattern { patternInput } else { listInput }

            Text(model.message)
                .font(.callout)
                .foregroundStyle(model.bad ? Color.red : Color.secondary)
                .fixedSize(horizontal: false, vertical: true)

            PickListSection(model: pick)
            Divider()
            PickAddBar(model: pick, disabled: model.bad || pick.chosen.isEmpty)
        }
        .padding(16)
        .frame(minWidth: 640, minHeight: 560)
    }

    private var patternInput: some View {
        VStack(alignment: .leading, spacing: 8) {
            Picker("", selection: $model.mode) {
                Text("Range in square brackets").tag(BatchModel.PatternMode.brackets)
                Text("Replace * with numbers or letters").tag(BatchModel.PatternMode.wildcard)
            }
            .pickerStyle(.radioGroup)
            .horizontalRadioGroupLayout()
            .labelsHidden()
            Text("Link").fontWeight(.semibold)
            TextField("https://example.com/file[001-100].zip", text: $model.pattern)
                .textFieldStyle(.roundedBorder)
                .font(.body.monospaced())
            if model.mode == .wildcard {
                HStack {
                    Text("From")
                    TextField("", text: $model.from).frame(width: 60)
                    Text("to")
                    TextField("", text: $model.to).frame(width: 60)
                    Picker("Zero padding", selection: $model.zeroPad) {
                        Text("None").tag(0)
                        ForEach(2...8, id: \.self) { Text("\($0) digits").tag($0) }
                    }
                    .frame(width: 200)
                    .help("How many digits each number gets, e.g. 3 makes 001, 002 … 010.")
                    Text("Step")
                    TextField("", text: $model.step).frame(width: 44)
                }
                .textFieldStyle(.roundedBorder)
                Text("Put a * where the number or letter goes, e.g. https://example.com/photos/img*.jpg — every * gets the same value.")
                    .font(.caption).foregroundStyle(.secondary)
            } else {
                Text("Examples: file[001-100].zip  ·  photo[a-z].jpg  ·  every 5th: img[0-100:5].png  ·  every combination: s[1-3]e[01-10].mp4  ·  choices: logo.{png,svg}")
                    .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private var listInput: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack {
                Text("Paste links (one per line; lines starting with # are skipped), any text with links in it, or a web page's HTML.")
                    .font(.caption).foregroundStyle(.secondary)
                Spacer()
                Button("Paste") { model.pasteList() }
                Button("Clear") { model.listText = "" }
            }
            TextEditor(text: $model.listText)
                .font(.body.monospaced())
                .frame(height: 110)
                .border(Color.secondary.opacity(0.3))
        }
    }
}
