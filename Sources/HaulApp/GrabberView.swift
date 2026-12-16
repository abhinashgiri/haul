import AppKit
import HaulCore
import SwiftUI

/// Tasks › Site Grabber… (IDM's Grabber, port of the Windows GrabberWindow): where to look and which files, then a
/// search that can be stopped (what was found is kept), then the files in the shared pick list. The choices can be
/// saved as a project, optionally with a schedule (run by `GrabberService`).
@MainActor
final class GrabberModel: ObservableObject {
    enum Step { case setup, searching, results }

    // Where to look
    @Published var startURL = ""
    @Published var depth = 1
    @Published var scope = GrabberScope.sameSite
    @Published var externalPages = false
    @Published var otherSiteFiles = true
    @Published var robots = true
    @Published var cookies = ""
    // Which files
    @Published var images = false
    @Published var audio = false
    @Published var video = false
    @Published var documents = false
    @Published var archives = false
    @Published var programs = false
    @Published var otherExtensions = ""
    @Published var minSize = ""
    @Published var maxSize = ""
    @Published var lookUpSizes = false
    @Published var include = ""
    @Published var exclude = ""
    @Published var maxPages = "200"
    @Published var maxFiles = "1000"
    @Published var parallel = 3
    @Published var delayMs = 250
    // Schedule
    @Published var scheduleKind = GrabberScheduleKind.off
    @Published var scheduleTime = Calendar.current.date(bySettingHour: 3, minute: 0, second: 0, of: Date()) ?? Date()
    @Published var scheduleDays = Set<Weekday>()
    @Published var scheduleHours = 24
    @Published var startDownloads = false

    // State
    @Published var step = Step.setup
    @Published private(set) var project: GrabberProject?
    @Published private(set) var progressText = ""
    @Published private(set) var currentText = ""
    @Published private(set) var stopping = false
    @Published private(set) var resultNotes: [String] = []
    let pick = PickListModel()
    var close: (() -> Void)?
    private var search: Task<Void, Never>?
    private var lastResult: GrabberResult?
    private var lastOptions: GrabberOptions?

    static let depthChoices: [(String, Int)] = [("Only the start page", 0), ("The start page and the pages it links to", 1)]
        + (2...5).map { ("\($0) links away from the start page", $0) }
    static let delayChoices: [(String, Int)] = [("none", 0), ("0.25 s", 250), ("0.5 s", 500), ("1 s", 1000), ("2 s", 2000)]

    init(project: GrabberProject?, startURL: String?) {
        pick.grabberColumns = true
        if let project {
            apply(project)
        } else {
            self.startURL = startURL ?? NSPasteboard.general.string(forType: .string).flatMap { LinkDetection.asWebLink($0) }
                .flatMap { LinkDetection.isHTTP($0) ? $0.absoluteString : nil } ?? ""
        }
        pick.onAdded = { [weak self] result in self?.recordRun(added: result.added) }
    }

    // MARK: Options

    /// The grabber's options, or a message saying what to fix.
    func buildOptions() -> Result<GrabberOptions, Message> {
        guard let start = LinkDetection.asWebLink(startURL), LinkDetection.isHTTP(start) else {
            return .failure(Message("Type the address of a web page, starting with http:// or https://."))
        }
        var extensions = FileTypes.parseList(otherExtensions)
        for (on, list) in [(images, FileTypes.images), (audio, FileTypes.audio), (video, FileTypes.video),
                           (documents, FileTypes.documents), (archives, FileTypes.archives), (programs, FileTypes.programs)] where on {
            extensions.formUnion(list)
        }
        var min: Int64?, max: Int64?
        if !minSize.trimmingCharacters(in: .whitespaces).isEmpty {
            guard let v = Format.parseSize(minSize), v >= 0 else { return .failure(Message("Write the smallest size like 100K, 2M or 1G (or leave it empty).")) }
            min = v
        }
        if !maxSize.trimmingCharacters(in: .whitespaces).isEmpty {
            guard let v = Format.parseSize(maxSize), v >= 0 else { return .failure(Message("Write the largest size like 500M or 2G (or leave it empty).")) }
            max = v
        }
        if let min, let max, min > max { return .failure(Message("The largest size is smaller than the smallest size.")) }
        guard let pages = Int(maxPages.trimmingCharacters(in: .whitespaces)), (1...100_000).contains(pages) else {
            return .failure(Message("Pages at most: a number from 1 to 100,000."))
        }
        guard let files = Int(maxFiles.trimmingCharacters(in: .whitespaces)), (1...100_000).contains(files) else {
            return .failure(Message("Files at most: a number from 1 to 100,000."))
        }
        var o = GrabberOptions(startURL: start)
        o.depth = depth
        o.scope = scope
        o.externalPagesOneLevel = externalPages
        o.filesFromOtherSites = otherSiteFiles
        o.respectRobots = robots
        o.extensions = extensions
        o.minSize = min
        o.maxSize = max
        o.lookUpSizes = lookUpSizes
        o.include = UrlPatterns.parseList(include)
        o.exclude = UrlPatterns.parseList(exclude)
        o.maxPages = pages
        o.maxFiles = files
        o.parallel = parallel
        o.perHostDelay = Double(delayMs) / 1000
        let c = cookies.trimmingCharacters(in: .whitespacesAndNewlines)
        o.cookies = c.isEmpty || c.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) ? nil : c
        return .success(o)
    }

    struct Message: Error { let text: String; init(_ t: String) { text = t } }

    /// Fills every control from a project.
    func apply(_ p: GrabberProject) {
        project = p
        startURL = p.startURL
        depth = min(max(p.depth, 0), 5)
        scope = p.scope
        externalPages = p.externalPagesOneLevel
        otherSiteFiles = p.filesFromOtherSites
        robots = p.respectRobots
        var ext = Set(p.extensions.map { $0.lowercased() })
        func take(_ preset: [String]) -> Bool {
            let all = preset.allSatisfy(ext.contains)
            if all { ext.subtract(preset) }
            return all
        }
        images = take(FileTypes.images); audio = take(FileTypes.audio); video = take(FileTypes.video)
        documents = take(FileTypes.documents); archives = take(FileTypes.archives); programs = take(FileTypes.programs)
        otherExtensions = ext.sorted().joined(separator: ", ")
        minSize = p.minSize.map(Self.sizeText) ?? ""
        maxSize = p.maxSize.map(Self.sizeText) ?? ""
        lookUpSizes = p.lookUpSizes
        include = p.include.joined(separator: ", ")
        exclude = p.exclude.joined(separator: ", ")
        maxPages = String(p.maxPages)
        maxFiles = String(p.maxFiles)
        parallel = min(max(p.parallel, 1), 4)
        delayMs = Self.delayChoices.min(by: { abs($0.1 - p.perHostDelayMs) < abs($1.1 - p.perHostDelayMs) })?.1 ?? 250
        scheduleKind = p.schedule.kind
        scheduleTime = Calendar.current.date(bySettingHour: p.schedule.time.hour, minute: p.schedule.time.minute, second: 0, of: Date()) ?? scheduleTime
        scheduleDays = Set(p.schedule.days)
        scheduleHours = min(max(p.schedule.hours, 1), 720)
        startDownloads = p.startDownloads
        pick.folder = p.folder ?? ""
        pick.queueID = QueueStore.shared.queue(p.queueID)?.id ?? DownloadQueue.mainID
    }

    /// Copies the controls into a project (not its name, history or seen files); false after telling the user.
    func collect(into p: inout GrabberProject) -> Bool {
        switch buildOptions() {
        case .failure(let m): Alerts.info(m.text); return false
        case .success(let o): p.setOptions(o)
        }
        let parts = Calendar.current.dateComponents([.hour, .minute], from: scheduleTime)
        p.schedule = GrabberSchedule(kind: scheduleKind, time: TimeOfDay(hour: parts.hour ?? 3, minute: parts.minute ?? 0),
                                     days: Weekday.allCases.filter(scheduleDays.contains), hours: scheduleHours)
        p.startDownloads = startDownloads
        let folder = pick.folder.trimmingCharacters(in: .whitespacesAndNewlines)
        p.folder = folder.isEmpty ? nil : (folder as NSString).expandingTildeInPath
        p.queueID = pick.queueID == DownloadQueue.mainID ? nil : pick.queueID
        p.category = nil
        return true
    }

    /// 2000000 → "2M", 1500 → "1500" (read back by Format.parseSize).
    static func sizeText(_ b: Int64) -> String {
        if b != 0 && b % 1_000_000_000 == 0 { return "\(b / 1_000_000_000)G" }
        if b != 0 && b % 1_000_000 == 0 { return "\(b / 1_000_000)M" }
        if b != 0 && b % 1000 == 0 { return "\(b / 1000)K" }
        return String(b)
    }

    // MARK: Projects

    var projectInfo: String {
        guard let p = project.flatMap({ GrabberService.shared.projects.get($0.id) }) ?? project else {
            return "Choices aren't saved. Save them as a project to run the same grab again later or on a schedule."
        }
        var parts = [p.lastRun.map { "Last run \($0.formatted(date: .abbreviated, time: .shortened)): \(p.lastResult ?? "")" } ?? "Not run yet."]
        if let next = p.nextRun() { parts.append("Next run \(next.formatted(date: .abbreviated, time: .shortened)).") }
        if p.seen.count > 0 { parts.append("\(p.seen.count.formatted()) file(s) already found.") }
        return parts.joined(separator: "  ")
    }

    func saveAsProject() {
        let suggestion = project.map { $0.name + " (copy)" } ?? LinkDetection.asWebLink(startURL).map { WebLink.host($0) } ?? "Grabber project"
        guard let name = Alerts.ask("Save Grabber Project", prompt: "Name for this project:", initial: suggestion) else { return }
        var p = GrabberProject()
        p.name = name
        if let old = project.flatMap({ GrabberService.shared.projects.get($0.id) }) { p.seen = old.seen }
        guard collect(into: &p) else { return }
        do { try GrabberService.shared.projects.save(p) } catch {
            return Alerts.warn("Haul couldn't save the project.\n\n\(error.localizedDescription)")
        }
        project = p
        GrabberService.shared.changed()
    }

    func saveProject() {
        guard let current = project else { return saveAsProject() }
        var choices = GrabberProject()
        guard collect(into: &choices) else { return }
        let service = GrabberService.shared
        // Read-change-write under the projects' lock: keeps what a scheduled run recorded meanwhile.
        let saved = service.projects.update(current.id) { q in
            if let o = choices.toOptions() { q.setOptions(o) }
            q.schedule = choices.schedule
            q.startDownloads = choices.startDownloads
            q.folder = choices.folder
            q.queueID = choices.queueID
            q.category = choices.category
        }
        if let saved { project = saved } else {
            // Deleted meanwhile: save it again as shown here.
            choices.id = current.id
            choices.name = current.name
            try? service.projects.save(choices)
            project = choices
        }
        service.changed()
    }

    /// After files from a search started here were added: the open project remembers them (a scheduled run won't
    /// offer them again).
    private func recordRun(added: Int) {
        guard let p = project, let result = lastResult else { return }
        _ = GrabberService.shared.projects.update(p.id) { q in
            for f in result.files { q.seen.add(f.url.absoluteString) }
            q.seen.trim(to: GrabberProjects.maxSeen)
            q.lastRun = Date()
            q.lastResult = "\(result.files.count.formatted()) file(s) found; \(added.formatted()) added by hand."
        }
        GrabberService.shared.changed()
    }

    // MARK: Searching

    func startSearch() {
        let options: GrabberOptions
        switch buildOptions() {
        case .failure(let m): return Alerts.info(m.text)
        case .success(let o): options = o
        }
        let grabber: SiteGrabber
        do {
            grabber = try SiteGrabber(options: options, fetcher: AppPageFetcher(startURL: options.startURL, timeout: options.requestTimeout))
        } catch {
            return Alerts.info(error.localizedDescription)
        }
        lastOptions = options
        step = .searching
        stopping = false
        progressText = "Reading the start page…"
        currentText = options.startURL.absoluteString
        search?.cancel()
        let progress: @Sendable (GrabberProgress) -> Void = { [weak self] p in
            Task { @MainActor in self?.show(p) }
        }
        search = Task { @MainActor [weak self] in
            let result = await grabber.run(progress: progress)
            guard let self else { return }
            self.showResults(result)
        }
    }

    private func show(_ p: GrabberProgress) {
        guard step == .searching else { return }
        switch p.phase {
        case .checkingSizes:
            progressText = "Checking file sizes… \((p.filesFound - p.pagesWaiting).formatted()) of \(p.filesFound.formatted())"
        default:
            progressText = "\(p.pagesRead.formatted()) page\(p.pagesRead == 1 ? "" : "s") read  ·  \(p.filesFound.formatted()) file\(p.filesFound == 1 ? "" : "s") found"
        }
        if let c = p.current { currentText = c }
    }

    /// Stop: the search returns what it found so far.
    func stop() {
        stopping = true
        search?.cancel()
    }

    private func showResults(_ result: GrabberResult) {
        lastResult = result
        let origin = lastOptions.map { SiteGrabber.origin($0.startURL) }
        let cookies = lastOptions?.cookies
        var texts: [String: String] = [:], found: [String: String] = [:]
        let entries: [LinkEntry] = result.files.map { f in
            var e = f.linkEntry
            // Cookies only go back to the exact origin they are for (scheme, host and port).
            if let cookies, SiteGrabber.origin(f.url) == origin { e.cookies = cookies }
            if let t = f.linkText { texts[e.url] = t }
            found[e.url] = f.foundOn.absoluteString
            return e
        }
        pick.setEntries(entries, texts: texts, foundOn: found)
        var lines = [(result.cancelled ? "Stopped. " : "")
            + "\(result.files.count.formatted()) file\(result.files.count == 1 ? "" : "s") found on \(result.pagesRead.formatted()) page\(result.pagesRead == 1 ? "" : "s")."
            + (result.filteredBySize > 0 ? " \(result.filteredBySize.formatted()) left out by size." : "")
            + (result.blockedByRobots > 0 ? " \(result.blockedByRobots.formatted()) page(s) skipped for robots.txt." : "")]
        lines += result.notes.prefix(5)
        if result.notes.count > 5 { lines.append("…and \(result.notes.count - 5) more notes.") }
        if result.files.isEmpty { lines.append("Try going deeper, choosing more file types, or turning off a filter (Back).") }
        resultNotes = lines
        step = .results
    }
}

struct GrabberView: View {
    @ObservedObject var model: GrabberModel
    @ObservedObject private var pick: PickListModel
    @ObservedObject private var service = GrabberService.shared

    init(model: GrabberModel) {
        self.model = model
        pick = model.pick
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            projectBar
            Divider()
            switch model.step {
            case .setup: setup
            case .searching: searching
            case .results: results
            }
        }
        .padding(16)
        .frame(minWidth: 640, minHeight: 560)
    }

    private var projectBar: some View {
        HStack(alignment: .top) {
            VStack(alignment: .leading, spacing: 2) {
                Text(model.project.map { "Project: \($0.name)" } ?? "New grab").font(.headline)
                Text(model.projectInfo).font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    .id(service.revision)
            }
            Spacer()
            if model.project != nil {
                Button("Save") { model.saveProject() }.help("Save these choices (and schedule) in this project")
            }
            Button("Save as Project…") { model.saveAsProject() }.help("Save these choices as a new project")
        }
        .disabled(model.step == .searching)
    }

    // MARK: Setup

    private var setup: some View {
        VStack(spacing: 10) {
            Form {
                Section("Where to look") {
                    TextField("Start page", text: $model.startURL)
                    Picker("How deep", selection: $model.depth) {
                        ForEach(GrabberModel.depthChoices, id: \.1) { Text($0.0).tag($0.1) }
                    }
                    Picker("Which pages", selection: $model.scope) {
                        Text("Pages on this site").tag(GrabberScope.sameSite)
                        Text("Only pages in the start page's folder and below it").tag(GrabberScope.sameFolder)
                    }
                    .pickerStyle(.radioGroup)
                    Toggle("Also look at pages on other sites that this site links to (one step only)", isOn: $model.externalPages)
                    Toggle("Include files stored on other sites (for example pictures on a CDN)", isOn: $model.otherSiteFiles)
                    Toggle("Follow the site's robots.txt (pages it asks programs not to read are skipped)", isOn: $model.robots)
                }
                Section("Which files") {
                    HStack {
                        Toggle("Pictures", isOn: $model.images)
                        Toggle("Music and audio", isOn: $model.audio)
                        Toggle("Video", isOn: $model.video)
                    }
                    HStack {
                        Toggle("Documents (PDF, Word…)", isOn: $model.documents)
                        Toggle("Archives (ZIP, RAR…)", isOn: $model.archives)
                        Toggle("Programs", isOn: $model.programs)
                    }
                    TextField("Other extensions", text: $model.otherExtensions, prompt: Text("for example: torrent, srt, psd"))
                    Text("Tick nothing and leave the box empty to list every file that isn't a web page.")
                        .font(.caption).foregroundStyle(.secondary)
                    HStack {
                        TextField("At least", text: $model.minSize, prompt: Text("e.g. 100K")).frame(width: 170)
                        TextField("At most", text: $model.maxSize, prompt: Text("e.g. 2G")).frame(width: 170)
                        Toggle("Show every file's size", isOn: $model.lookUpSizes)
                            .help("Asks the server about each file, which takes a little longer. Always done when a size limit is set.")
                    }
                    TextField("Only files matching", text: $model.include, prompt: Text("*/wallpapers/*, *_large.jpg"))
                        .help("Words or patterns, separated by commas. * means anything.")
                    TextField("Skip anything matching", text: $model.exclude, prompt: Text("thumb, */comments/*"))
                        .help("Pages and files whose address matches are skipped.")
                }
                Section("Limits and politeness") {
                    HStack {
                        TextField("Pages at most", text: $model.maxPages).frame(width: 160)
                        TextField("Files at most", text: $model.maxFiles).frame(width: 160)
                    }
                    HStack {
                        Picker("Pages at a time", selection: $model.parallel) {
                            ForEach(1...4, id: \.self) { Text("\($0)").tag($0) }
                        }
                        .frame(width: 180)
                        Picker("Pause between requests", selection: $model.delayMs) {
                            ForEach(GrabberModel.delayChoices, id: \.1) { Text($0.0).tag($0.1) }
                        }
                        .frame(width: 260)
                    }
                }
                Section("Pages behind a login") {
                    Text("Saved site logins (Settings › Network) are sent to their sites. If the site needs you to be signed in with the browser, paste its cookies here (the value of the Cookie header). They are only sent to the start page's site and are not saved.")
                        .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    TextField("Cookies", text: $model.cookies)
                }
                Section("Run on a schedule") {
                    Text("Haul runs a saved project by itself while it is running and adds only files it hasn't found before, to the folder and queue chosen below. Save the project after changing this.")
                        .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    Picker("Schedule", selection: $model.scheduleKind) {
                        Text("Off").tag(GrabberScheduleKind.off)
                        Text("Every day").tag(GrabberScheduleKind.daily)
                        Text("On chosen days").tag(GrabberScheduleKind.weekly)
                        Text("Every few hours").tag(GrabberScheduleKind.everyHours)
                    }
                    if model.scheduleKind == .daily || model.scheduleKind == .weekly {
                        DatePicker("At", selection: $model.scheduleTime, displayedComponents: .hourAndMinute)
                    }
                    if model.scheduleKind == .weekly {
                        HStack {
                            ForEach(Weekday.allCases, id: \.self) { day in
                                Toggle(String(day.name.prefix(3)), isOn: Binding(
                                    get: { model.scheduleDays.contains(day) },
                                    set: { if $0 { model.scheduleDays.insert(day) } else { model.scheduleDays.remove(day) } }))
                            }
                        }
                    }
                    if model.scheduleKind == .everyHours {
                        Stepper("\(model.scheduleHours) hour\(model.scheduleHours == 1 ? "" : "s") between runs",
                                value: $model.scheduleHours, in: 1...720)
                    }
                    Toggle("Start downloading new files right away (otherwise they wait in the queue)", isOn: $model.startDownloads)
                        .disabled(model.scheduleKind == .off)
                }
                Section("Where files go") {
                    PickTargetFields(model: pick)
                }
            }
            .formStyle(.grouped)
            HStack {
                Text("Haul reads the start page, follows its links as far as you choose, and lists the files it finds. Nothing is downloaded until you pick the files.")
                    .font(.caption).foregroundStyle(.secondary)
                Spacer()
                Button("Cancel") { model.close?() }.keyboardShortcut(.cancelAction)
                Button("Search") { model.startSearch() }.keyboardShortcut(.defaultAction)
            }
        }
    }

    // MARK: Searching

    private var searching: some View {
        VStack(alignment: .leading, spacing: 12) {
            Spacer()
            Text("Searching…").font(.title2)
            ProgressView().progressViewStyle(.linear)
            Text(model.progressText).fontWeight(.semibold).monospacedDigit()
            Text(model.currentText).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
            Text("You can stop at any time; the files found so far are kept.").font(.caption).foregroundStyle(.secondary)
            Spacer()
            HStack {
                Spacer()
                Button(model.stopping ? "Stopping…" : "Stop") { model.stop() }
                    .disabled(model.stopping)
                    .keyboardShortcut(.cancelAction)
            }
        }
    }

    // MARK: Results

    private var results: some View {
        VStack(alignment: .leading, spacing: 10) {
            ForEach(Array(model.resultNotes.enumerated()), id: \.offset) { _, line in
                Text(line).font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
            PickListSection(model: pick)
            Divider()
            HStack {
                Button("‹ Back") { model.step = .setup }
                Spacer()
            }
            PickAddBar(model: pick, disabled: pick.chosen.isEmpty)
        }
    }
}

/// Folder and queue only (the grabber's setup page, for projects).
struct PickTargetFields: View {
    @ObservedObject var model: PickListModel
    @ObservedObject private var queues = QueueStore.shared

    var body: some View {
        HStack {
            TextField("Save to", text: $model.folder, prompt: Text("Haul's download folder"))
            Button("Choose…") { model.chooseFolder() }
        }
        Picker("Queue", selection: $model.queueID) {
            ForEach(queues.queues) { Text($0.name).tag($0.id) }
        }
    }
}

/// Tasks › Grabber Projects: saved projects with their schedule and last run; run now, edit, rename, delete.
struct GrabberProjectsView: View {
    @ObservedObject private var service = GrabberService.shared
    @State private var selection: String?

    var body: some View {
        let projects = service.list
        VStack(alignment: .leading, spacing: 10) {
            if projects.isEmpty {
                VStack(spacing: 8) {
                    Text("No grabber projects yet").font(.title3)
                    Text("Open the Site Grabber, choose what to look for, and use “Save as Project…”.")
                        .foregroundStyle(.secondary)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                List(projects, selection: $selection) { p in
                    VStack(alignment: .leading, spacing: 2) {
                        HStack {
                            Text(p.name).fontWeight(.medium)
                            if p.schedule.kind != .off { Image(systemName: "clock").foregroundStyle(.secondary) }
                            if service.running.contains(p.id) { ProgressView().controlSize(.small); Text("Running…").font(.caption) }
                        }
                        Text(p.startURL).font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                        Text(Self.info(p)).font(.caption).foregroundStyle(.secondary).lineLimit(2)
                    }
                    .padding(.vertical, 2)
                    .tag(p.id)
                    .contextMenu { menu(p) }
                }
                .id(service.revision)
            }
            HStack {
                Button("New Project…") { TaskWindows.openGrabber() }
                Spacer()
                let chosen = projects.first { $0.id == selection }
                Button("Run Now") { if let p = chosen { service.runNow(p) } }
                    .disabled(chosen == nil || chosen.map { service.running.contains($0.id) } == true)
                    .help("Search the site now and add the files no earlier run has found")
                Button("Edit…") { if let p = chosen { TaskWindows.openGrabber(project: p) } }.disabled(chosen == nil)
                Button("Rename…") { if let p = chosen { rename(p) } }.disabled(chosen == nil)
                Button("Delete") { if let p = chosen { delete(p) } }.disabled(chosen == nil)
            }
        }
        .padding(16)
        .frame(minWidth: 520, minHeight: 320)
    }

    @ViewBuilder private func menu(_ p: GrabberProject) -> some View {
        Button("Run Now") { service.runNow(p) }.disabled(service.running.contains(p.id))
        Button("Edit…") { TaskWindows.openGrabber(project: p) }
        Button("Rename…") { rename(p) }
        Divider()
        Button("Delete") { delete(p) }
    }

    static func info(_ p: GrabberProject) -> String {
        var parts = [p.lastRun.map { "Last run \($0.formatted(date: .abbreviated, time: .shortened)): \(p.lastResult ?? "")" } ?? "Not run yet."]
        if let next = p.nextRun() { parts.append("Next run \(next.formatted(date: .abbreviated, time: .shortened)).") }
        return parts.joined(separator: "  ")
    }

    private func rename(_ p: GrabberProject) {
        guard let name = Alerts.ask("Rename Grabber Project", prompt: "New name:", initial: p.name) else { return }
        _ = service.projects.rename(p.id, to: name)
        service.changed()
    }

    private func delete(_ p: GrabberProject) {
        guard Alerts.confirm("Delete the project “\(p.name)”? Its schedule stops. Downloads it already added stay in the list.", button: "Delete") else { return }
        _ = service.projects.delete(p.id)
        if selection == p.id { selection = nil }
        service.changed()
    }
}
