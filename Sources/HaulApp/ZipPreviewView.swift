import HaulCore
import SwiftUI

/// "Preview contents…" for a ZIP link in the Add dialog: lists what's inside by reading only the end of the archive
/// (`ZipPreview.list`), before downloading it.
struct ZipPreviewView: View {
    let url: URL
    let headers: [String: String]
    let fileName: String
    @Environment(\.dismiss) private var dismiss

    private enum Phase {
        case loading
        case failed(String)
        case listed(ZipListing)
    }

    @State private var state: Phase = .loading

    private struct Row: Identifiable {
        let id: Int
        let entry: ZipEntry
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Contents of “\(fileName)”").font(.headline).lineLimit(1).truncationMode(.middle)
            switch state {
            case .loading:
                HStack(spacing: 8) { ProgressView().controlSize(.small); Text("Reading the archive's list of files…").foregroundStyle(.secondary) }
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
            case .failed(let message):
                Label(message, systemImage: "exclamationmark.triangle").foregroundStyle(.red)
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            case .listed(let listing):
                if listing.canPreview {
                    listed(listing)
                } else {
                    Label(listing.problem ?? "The contents can't be listed.", systemImage: "info.circle")
                        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                }
            }
            HStack {
                Spacer()
                Button("Close") { dismiss() }.keyboardShortcut(.defaultAction)
            }
        }
        .padding(20)
        .frame(width: 560, height: 440)
        .task {
            do {
                state = .listed(try await ZipPreview.list(url: url, headers: headers))
            } catch is CancellationError {
            } catch {
                state = .failed(LinkCredentials.redact(error.localizedDescription, password: url.password(percentEncoded: false)))
            }
        }
    }

    @ViewBuilder private func listed(_ listing: ZipListing) -> some View {
        let rows = listing.entries.enumerated().map { Row(id: $0.offset, entry: $0.element) }
        Table(rows) {
            TableColumn("Name") { row in
                Label(row.entry.name + (row.entry.isEncrypted ? " (encrypted)" : ""),
                      systemImage: row.entry.isFolder ? "folder" : "doc")
                    .lineLimit(1).truncationMode(.middle)
            }
            TableColumn("Size") { row in
                Text(row.entry.isFolder ? "" : ZipPreview.sizeText(row.entry.size)).monospacedDigit()
            }
            .width(90)
        }
        Text(Self.summary(listing)).font(.caption).foregroundStyle(.secondary)
        if !listing.comment.isEmpty {
            Text(listing.comment).font(.caption).foregroundStyle(.secondary).lineLimit(3)
        }
    }

    /// "12 files in 3 folders, 48.2 MB unpacked (20.1 MB to download)".
    static func summary(_ listing: ZipListing) -> String {
        let files = listing.entries.filter { !$0.isFolder }
        let folders = listing.entries.count - files.count
        let unpacked = ZipPreview.unpackedSize(listing.entries)   // saturating: crafted ZIP64 sizes can't overflow
        var text = "\(files.count) file\(files.count == 1 ? "" : "s")"
        if folders > 0 { text += " in \(folders) folder\(folders == 1 ? "" : "s")" }
        text += ", \(Format.bytes(unpacked)) unpacked"
        if let size = listing.fileSize { text += " (\(Format.bytes(size)) to download)" }
        return text
    }
}
