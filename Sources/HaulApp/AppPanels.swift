import AppKit
import HaulCore
import SwiftUI

// Small windows and system actions that the download queue triggers: "file already exists", "Download complete",
// sounds, the queue's "when done" (with a 30 s countdown before sleep/shut down) and the antivirus check.

/// What to do when a file to download already exists in its folder.
enum FileExistsChoice: String, CaseIterable, Identifiable {
    /// Save as "file (2).ext".
    case rename
    /// Download, then replace the existing file in one step when complete.
    case overwrite
    /// Don't add the download.
    case skip
    var id: String { rawValue }

    var title: String {
        switch self {
        case .rename: return "Save with a new name (“file (2)”)"
        case .overwrite: return "Replace the existing file"
        case .skip: return "Skip the download"
        }
    }
}

extension FileExistsChoice {
    /// Settings › "When a file already exists" for adds without a choice of their own (browser, lists, page links):
    /// never a question per file, "Ask" saves under a new name. The Add dialog asks inside the dialog instead.
    @MainActor static var fromSettings: FileExistsChoice {
        FileExistsChoice(rawValue: Prefs.d.string(forKey: Prefs.fileExistsAction) ?? "ask") ?? .rename
    }

    /// Settings says "Ask" (the Add dialog then offers the choices itself, starting with a new name).
    @MainActor static var settingAsks: Bool {
        FileExistsChoice(rawValue: Prefs.d.string(forKey: Prefs.fileExistsAction) ?? "ask") == nil
    }
}

/// Sounds and the "Download complete" box.
@MainActor
enum Feedback {
    static func completed(_ item: DownloadItem) {
        if Prefs.d.bool(forKey: Prefs.soundOnComplete) { NSSound(named: "Glass")?.play() }
        if Prefs.d.bool(forKey: Prefs.showCompleteDialog) { CompletePanel.show(item) }
    }

    static func failed() {
        if Prefs.d.bool(forKey: Prefs.soundOnFail) { NSSound(named: "Basso")?.play() }
    }
}

/// A small floating window hosting a SwiftUI view (doesn't block the app, unlike a modal alert).
@MainActor
final class FloatingPanel {
    let panel: NSPanel

    init<V: View>(title: String, view: V) {
        panel = NSPanel(contentRect: NSRect(x: 0, y: 0, width: 420, height: 160), styleMask: [.titled, .closable],
                        backing: .buffered, defer: false)
        panel.title = title
        panel.isFloatingPanel = true
        panel.level = .floating
        panel.hidesOnDeactivate = false
        panel.isReleasedWhenClosed = false
        setContent(view)
    }

    func setContent<V: View>(_ view: V) {
        let host = NSHostingController(rootView: view)
        panel.contentViewController = host
        panel.setContentSize(host.view.fittingSize)
    }

    func show() {
        panel.center()
        panel.orderFrontRegardless()
    }

    func close() { panel.close() }
}

/// "Download complete": Open, Show in Finder, Close, and "Don't show this again". One box, showing the latest file.
@MainActor
enum CompletePanel {
    private static var current: FloatingPanel?

    static func show(_ item: DownloadItem) {
        let view = CompleteView(item: item) { current?.close() }
        if let current, current.panel.isVisible {
            current.setContent(view)
            current.panel.orderFrontRegardless()
        } else {
            let p = FloatingPanel(title: "Download Complete", view: view)
            current = p
            p.show()
        }
    }
}

struct CompleteView: View {
    let item: DownloadItem
    let close: () -> Void
    @State private var dontShow = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(alignment: .top, spacing: 12) {
                FileIcon(item: item).frame(width: 40, height: 40)
                VStack(alignment: .leading, spacing: 3) {
                    Text(item.displayName).font(.headline).lineLimit(2).truncationMode(.middle)
                    Text([item.total.map(Format.bytes), item.url.host].compactMap { $0 }.joined(separator: " · "))
                        .font(.caption).foregroundStyle(.secondary)
                    Text(((item.savedPath?.deletingLastPathComponent().path ?? item.folder.path) as NSString).abbreviatingWithTildeInPath)
                        .font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                }
            }
            Toggle("Don't show this box again", isOn: $dontShow)
                .font(.caption)
            HStack {
                Spacer()
                Button("Close") { done() }.keyboardShortcut(.cancelAction)
                Button("Show in Finder") { DownloadStore.shared.reveal(item); done() }
                Button("Open") { DownloadStore.shared.open(item); done() }.keyboardShortcut(.defaultAction)
            }
        }
        .padding(16)
        .frame(width: 420)
    }

    private func done() {
        if dontShow { Prefs.d.set(false, forKey: Prefs.showCompleteDialog) }
        close()
    }
}

/// A queue's "when done": quit Haul, or sleep / shut down the Mac after a 30 s countdown that can be cancelled.
/// One countdown at a time; closing its window cancels it, and so does any download starting (`cancelCountdown`).
@MainActor
enum SystemActions {
    private static var countdown: FloatingPanel?
    /// Identifies the current countdown, so a late tick from a closed one can't act.
    private static var countdownToken: UUID?
    private static var closeWatcher: WindowCloseWatcher?

    static func whenDone(_ action: WhenDoneAction, queueNames: [String]) {
        switch action {
        case .nothing: return
        case .quit:
            DispatchQueue.main.asyncAfter(deadline: .now() + 1) { NSApp.terminate(nil) }
        case .sleep, .shutdown:
            guard countdown == nil else { return }
            let token = UUID()
            countdownToken = token
            let view = WhenDoneCountdown(action: action, queueNames: queueNames, seconds: 30) {
                guard countdownToken == token else { return }
                cancelCountdown()
                perform(action)
            } cancel: {
                guard countdownToken == token else { return }
                cancelCountdown()
            }
            let p = FloatingPanel(title: "Downloads Finished", view: view)
            countdown = p
            // The window's close button cancels too (the panel isn't released when closed, so its timer would go on).
            let watcher = WindowCloseWatcher { if countdownToken == token { cancelCountdown() } }
            closeWatcher = watcher
            p.panel.delegate = watcher
            NSApp.activate(ignoringOtherApps: true)
            p.show()
        }
    }

    /// Stops a running sleep/shut-down countdown (Cancel, its close button, or a download starting).
    static func cancelCountdown() {
        guard let p = countdown else { return }
        countdown = nil
        countdownToken = nil
        p.panel.delegate = nil
        closeWatcher = nil
        p.panel.contentViewController = nil   // ends the countdown view and its timer
        p.close()
    }

    private static func perform(_ action: WhenDoneAction) {
        DownloadStore.shared.saveNow()
        switch action {
        case .sleep: run("/usr/bin/pmset", ["sleepnow"])
        // System Events asks every app to quit (Haul saves its downloads then) and shuts down. The first time,
        // macOS asks whether Haul may control System Events.
        case .shutdown: run("/usr/bin/osascript", ["-e", "tell application \"System Events\" to shut down"])
        default: break
        }
    }

    private static func run(_ tool: String, _ arguments: [String]) {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: tool)
        p.arguments = arguments
        try? p.run()
    }
}

/// Calls `onClose` when its window is about to close.
@MainActor
final class WindowCloseWatcher: NSObject, NSWindowDelegate {
    private let onClose: () -> Void
    init(onClose: @escaping () -> Void) { self.onClose = onClose }
    func windowWillClose(_ notification: Notification) { onClose() }
}

struct WhenDoneCountdown: View {
    let action: WhenDoneAction
    let queueNames: [String]
    let seconds: Int
    let confirm: () -> Void
    let cancel: () -> Void
    @State private var remaining: Int
    private let timer = Timer.publish(every: 1, on: .main, in: .common).autoconnect()

    init(action: WhenDoneAction, queueNames: [String], seconds: Int, confirm: @escaping () -> Void, cancel: @escaping () -> Void) {
        self.action = action
        self.queueNames = queueNames
        self.seconds = seconds
        self.confirm = confirm
        self.cancel = cancel
        _remaining = State(initialValue: seconds)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(queueNames.count == 1 ? "“\(queueNames[0])” has finished" : "The queues have finished: " + queueNames.joined(separator: ", "))
                .font(.headline)
            Text(action == .shutdown ? "The Mac will shut down in \(remaining) s." : "The Mac will go to sleep in \(remaining) s.")
                .monospacedDigit()
            ProgressView(value: Double(seconds - remaining), total: Double(seconds))
            HStack {
                Spacer()
                Button("Cancel") { cancel() }.keyboardShortcut(.cancelAction)
                Button(action == .shutdown ? "Shut Down Now" : "Sleep Now") { confirm() }.keyboardShortcut(.defaultAction)
            }
        }
        .padding(16)
        .frame(width: 380)
        .onReceive(timer) { _ in
            remaining -= 1
            if remaining <= 0 { confirm() }
        }
    }
}

/// Runs the user's own checker on a finished file (IDM's "virus checker"): Settings › General › After downloading.
/// The program gets its arguments as a list (no shell), "[File]" replaced by the file's path (added at the end when
/// missing). A non-zero exit is shown on the download. macOS itself checks quarantined files (XProtect) when opened.
@MainActor
enum Antivirus {
    static let token = "[File]"

    static func scanIfEnabled(_ file: URL, itemID: UUID) {
        guard Prefs.d.bool(forKey: Prefs.antivirusEnabled) else { return }
        let program = (Prefs.d.string(forKey: Prefs.antivirusProgram) ?? "").trimmingCharacters(in: .whitespaces)
        guard !program.isEmpty else { return }
        guard FileManager.default.isExecutableFile(atPath: program) else {
            DownloadStore.shared.antivirusResult(itemID, problem: "Antivirus check skipped: “\(program)” isn't a program that can run.")
            return
        }
        let args = arguments(Prefs.d.string(forKey: Prefs.antivirusArguments), path: file.path)
        let name = (program as NSString).lastPathComponent
        DispatchQueue.global(qos: .utility).async {
            let p = Process()
            p.executableURL = URL(fileURLWithPath: program)
            p.arguments = args
            let pipe = Pipe()
            p.standardOutput = pipe
            p.standardError = pipe
            var problem: String?
            do {
                try p.run()
                // Give up after 10 minutes.
                DispatchQueue.global().asyncAfter(deadline: .now() + 600) { if p.isRunning { p.terminate() } }
                let output = String(decoding: pipe.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
                p.waitUntilExit()
                if p.terminationStatus != 0 {
                    let said = output.trimmingCharacters(in: .whitespacesAndNewlines).prefix(300)
                    problem = "\(name) reported a problem (exit code \(p.terminationStatus))" + (said.isEmpty ? "." : ": \(said)")
                }
            } catch {
                problem = "Antivirus check couldn't run: \(error.localizedDescription)"
            }
            let result = problem
            Task { @MainActor in DownloadStore.shared.antivirusResult(itemID, problem: result) }
        }
    }

    /// The template split like a shell would (spaces separate, "…" or '…' group), without running a shell.
    static func arguments(_ template: String?, path: String) -> [String] {
        let text = (template ?? "").trimmingCharacters(in: .whitespaces).isEmpty ? token : template!
        var args: [String] = []
        var current = ""
        var quote: Character?
        var any = false
        for c in text {
            if let q = quote {
                if c == q { quote = nil } else { current.append(c) }
            } else if c == "\"" || c == "'" {
                quote = c
                any = true
            } else if c.isWhitespace {
                if any { args.append(current); current = ""; any = false }
            } else {
                current.append(c)
                any = true
            }
        }
        if any { args.append(current) }
        var used = false
        for i in args.indices where args[i].range(of: token, options: .caseInsensitive) != nil {
            args[i] = args[i].replacingOccurrences(of: token, with: path, options: .caseInsensitive)
            used = true
        }
        if !used { args.append(path) }
        return args
    }
}
