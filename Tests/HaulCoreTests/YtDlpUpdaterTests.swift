import Foundation
import Testing
@testable import HaulCore

/// Haul's unpacked yt-dlp: which copy runs, and updating it safely. The releases are made up (scripts that print a
/// version) and come from a local server laid out like GitHub's release pages.
struct YtDlpUpdaterTests {
    static let old = "2026.11.01", new = "2026.12.12"

    /// A made-up releases page. `zip` can be anything; `sums` nil = the right checksum.
    final class Release: @unchecked Sendable {
        let folder = TemporaryFolder()
        var zip = Data(), sums: String?
        var newest = YtDlpUpdaterTests.new
        var server: TestServer!
        let zipRequests = Counter()

        init(_ zip: Data? = nil) async throws {
            self.zip = try zip ?? Self.pack(version: YtDlpUpdaterTests.new, in: folder)
            server = try await TestServer { [unowned self] r in
                let base = "/releases"
                switch r.path {
                case base + "/latest": return .redirect("\(base)/tag/\(newest)")
                case base + "/tag/\(newest)": return .file(Data("<html>".utf8))
                case base + "/download/\(newest)/SHA2-256SUMS": return .file(Data((sums ?? defaultSums()).utf8))
                case base + "/download/\(newest)/yt-dlp_macos.zip": zipRequests.next(); return .file(self.zip)
                default: return .status(404)
                }
            }
        }

        private func defaultSums() -> String {
            let file = folder.url.appendingPathComponent("sum-\(UUID().uuidString)")
            try! zip.write(to: file)
            let hash = try! YtDlpUpdater.sha256(of: file)
            return "\(String(repeating: "0", count: 64))  yt-dlp\n\(hash)  yt-dlp_macos.zip\n\(String(repeating: "1", count: 64))  yt-dlp_macos\n"
        }

        static func pack(version: String, in folder: TemporaryFolder, body: String? = nil, extra: String = "") throws -> Data {
            let name = "pack-\(UUID().uuidString)"
            folder.script("\(name)/yt-dlp_macos", body ?? "[ -r \"$(dirname \"$0\")/_internal/lib\" ] && echo \(version)")
            let make = folder.script("\(name).sh", """
            cd '\(folder.url.path)/\(name)' && mkdir -p _internal && echo lib > _internal/lib && ln -s lib _internal/link
            \(extra)
            /usr/bin/zip -qry ../\(name).zip .
            """)
            let p = Process()
            p.executableURL = make
            try p.run()
            p.waitUntilExit()
            return try Data(contentsOf: folder.url.appendingPathComponent("\(name).zip"))
        }

        func updater(_ store: YtDlpStore, timeout: TimeInterval = 30) -> YtDlpUpdater {
            var network = NetworkConfig()
            network.proxyMode = .none
            return YtDlpUpdater(store: store, releases: server.base.appendingPathComponent("releases"), network: network, startTimeout: timeout)
        }
    }

    /// An installed Haul: an app with a bundled copy, and a support folder.
    final class Home: @unchecked Sendable {
        let folder = TemporaryFolder()
        let store: YtDlpStore
        init(bundled: String? = YtDlpUpdaterTests.old) {
            let f = folder.url
            if let bundled {
                folder.script("app/yt-dlp/yt-dlp_macos", "echo \(bundled)")
                try! Data((bundled + "\n").utf8).write(to: f.appendingPathComponent("app/yt-dlp/VERSION"))
            }
            store = YtDlpStore(root: f.appendingPathComponent("bin/ytdlp"), legacy: f.appendingPathComponent("bin/yt-dlp"),
                               bundled: [f.appendingPathComponent("app/yt-dlp")])
        }
        func addOwn(_ version: String, verified: Bool = true, current: Bool = false) {
            folder.script("bin/ytdlp/\(version)/yt-dlp_macos", "echo \(version)")
            try! store.createRoot()
            if verified { try! Data("{}".utf8).write(to: store.root.appendingPathComponent("\(version)/verified.json")) }
            if current { try! Data(#"{"version":"\#(version)"}"#.utf8).write(to: store.root.appendingPathComponent("current.json")) }
        }
        /// Everything in the folder except locks.
        var left: Set<String> {
            Set((try? FileManager.default.contentsOfDirectory(atPath: store.root.path)) ?? []).subtracting(["locks"])
        }
    }

    @Test func versions() {
        #expect(YtDlpStore.isNewer("2026.12.12", than: "2026.12.06"))
        #expect(YtDlpStore.isNewer("2026.12.12.1", than: "2026.12.12"))
        #expect(YtDlpStore.isNewer("2027.1.2", than: "2026.12.12"))
        #expect(!YtDlpStore.isNewer("2026.12.12", than: "2026.12.12"))
        #expect(YtDlpStore.isNewer("2026.12.12", than: nil))
        #expect(!YtDlpStore.isNewer(nil, than: "2026.12.12"))
        for bad in ["..", "2026.12", "2026..12", "2026.12.12/..", "latest", "", "2026.12.a"] { #expect(!YtDlpStore.isVersion(bad)) }
    }

    @Test func updatesToTheNewestVersion() async throws {
        let home = Home(), release = try await Release()
        #expect(home.store.resolve()?.kind == .bundled)
        #expect(await release.updater(home.store).update() == .updated(Self.new))
        let copy = try #require(home.store.resolve())
        #expect(copy.kind == .own && copy.version == Self.new)
        #expect(home.left == ["current.json", Self.new])
        let folder = home.store.root.appendingPathComponent(Self.new)
        #expect(try FileManager.default.destinationOfSymbolicLink(atPath: folder.appendingPathComponent("_internal/link").path) == "lib")
        #expect(FileManager.default.isExecutableFile(atPath: folder.appendingPathComponent("yt-dlp_macos").path))
        // Again: nothing to do, nothing downloaded.
        #expect(await release.updater(home.store).update() == .upToDate(Self.new))
        #expect(release.zipRequests.value == 1)
        // A newer Haul ships that version itself: its copy is used and Haul's own is deleted.
        try Data(Self.new.utf8).write(to: home.folder.url.appendingPathComponent("app/yt-dlp/VERSION"))
        #expect(home.store.resolve()?.kind == .bundled)
        home.store.cleanUp()
        #expect(home.left.isEmpty)
    }

    @Test func badDownloadsKeepTheOldVersion() async throws {
        let home = Home(bundled: nil)
        home.addOwn(Self.old, current: true)
        func expectKept(_ release: Release, _ why: String, timeout: TimeInterval = 30) async {
            let outcome = await release.updater(home.store, timeout: timeout).update()
            guard case .failed(let message) = outcome else { Issue.record("\(why): \(outcome)"); return }
            #expect(message.contains(why))
            #expect(home.store.resolve()?.version == Self.old)
            #expect(home.left == ["current.json", Self.old])
        }
        let release = try await Release()
        release.sums = "\(String(repeating: "a", count: 64))  yt-dlp_macos.zip\n"
        await expectKept(release, "checksum")
        release.sums = "nothing here\n"
        await expectKept(release, "no checksum")
        release.sums = nil

        release.zip = Data("not a zip at all, but long enough to have an end record".utf8)
        await expectKept(release, "ZIP")
        release.zip = try Release.pack(version: Self.new, in: release.folder, body: "exit 1")
        await expectKept(release, "doesn't start")
        release.zip = try Release.pack(version: "2026.12.11", in: release.folder)      // not the version it claims to be
        await expectKept(release, "doesn't start")
        release.zip = try Release.pack(version: Self.new, in: release.folder, body: "sleep 60")
        await expectKept(release, "doesn't start", timeout: 1)
        release.zip = try Release.pack(version: Self.new, in: release.folder, extra: "rm yt-dlp_macos")
        await expectKept(release, "no yt-dlp_macos")
        release.newest = "../../evil"
        await expectKept(release, "no version")
        release.newest = "nightly"
        await expectKept(release, "no version")
    }

    @Test func archivesThatEscapeTheirFolderAreRefused() async throws {
        let home = Home(bundled: nil)
        home.addOwn(Self.old, current: true)
        let release = try await Release()
        func expectRefused(_ zip: Data) async {
            release.zip = zip
            guard case .failed(let message) = await release.updater(home.store).update() else { Issue.record("accepted"); return }
            #expect(message.contains("outside"))
            #expect(home.left == ["current.json", Self.old])
            #expect(!FileManager.default.fileExists(atPath: home.store.root.appendingPathComponent("evil.txt").path))
            #expect(!FileManager.default.fileExists(atPath: home.folder.url.appendingPathComponent("evil.txt").path))
        }
        // ".." and absolute names: the zip tool won't write them, so rename an entry of the same length.
        let plain = try Release.pack(version: Self.new, in: release.folder, extra: "mkdir xx && echo x > xx/evil.txt")
        for name in ["../evil.txt", "/x/evil.txt", "xx/..\\evil.t".padding(toLength: 11, withPad: "x", startingAt: 0)] {
            var zip = plain
            while let range = zip.range(of: Data("xx/evil.txt".utf8)) { zip.replaceSubrange(range, with: Data(name.utf8)) }
            await expectRefused(zip)
        }
        // Links out of the folder, relative and absolute, and a file "inside" such a link.
        await expectRefused(try Release.pack(version: Self.new, in: release.folder, extra: "ln -s ../../.. _internal/out"))
        await expectRefused(try Release.pack(version: Self.new, in: release.folder, extra: "ln -s /tmp _internal/out"))
    }

    @Test func noSwitchWhileInUse() async throws {
        let home = Home(bundled: nil), release = try await Release()
        home.addOwn(Self.old, current: true)
        var lease: YtDlpStore.Lease? = try await home.store.lease()
        #expect(await release.updater(home.store).update() == .waiting(Self.new))
        #expect(home.store.resolve()?.version == Self.old)            // still the old one, and its files are there
        #expect(FileManager.default.isExecutableFile(atPath: lease!.executable.path))
        try await Task.sleep(nanoseconds: 1_300_000_000)
        #expect(home.store.resolve()?.version == Self.old)
        lease = nil                                                    // the download ends
        #expect(await waitUntil { home.store.resolve()?.version == Self.new && home.left == ["current.json", Self.new] })
        #expect(try await home.store.lease().copy.version == Self.new)
        #expect(release.zipRequests.value == 1)
    }

    @Test func aWaitingUpdateIsFinishedAtTheNextLaunch() async throws {
        // Haul quit between unpacking and switching: the checked version is taken without downloading.
        let home = Home(bundled: nil)
        home.addOwn(Self.old, current: true)
        home.addOwn(Self.new)
        #expect(home.store.resolve()?.version == Self.old)
        #expect(await home.store.prepare())
        #expect(home.store.resolve()?.version == Self.new)
        #expect(home.left == ["current.json", Self.new])
    }

    @Test func interruptedUpdatesLeaveAWorkingCopy() async throws {
        let home = Home(bundled: nil), release = try await Release()
        home.addOwn(Self.old, current: true)
        // Killed while unpacking (staging), while deleting (trash), and a version folder that was never checked.
        home.folder.script("bin/ytdlp/.staging-1/unpacked/yt-dlp_macos", "echo half")
        home.folder.script("bin/ytdlp/.trash-1/yt-dlp_macos", "echo half")
        home.addOwn(Self.new, verified: false)
        #expect(home.store.resolve()?.version == Self.old)
        #expect(await home.store.prepare())
        #expect(home.store.resolve()?.version == Self.old)
        #expect(home.left.isSubset(of: ["current.json", Self.old, Self.new]))
        #expect(await release.updater(home.store).update() == .updated(Self.new))
        #expect(home.left == ["current.json", Self.new])

        // Cancelled during the download or the check.
        let other = Home(bundled: nil)
        other.addOwn(Self.old, current: true)
        release.zip = try Release.pack(version: Self.new, in: release.folder, body: "sleep 30")
        let task = Task { await release.updater(other.store).update() }
        #expect(await waitUntil { release.zipRequests.value == 2 && other.left.contains { $0.hasPrefix(".staging-") } })
        task.cancel()
        guard case .failed = await task.value else { Issue.record("not cancelled"); return }
        #expect(other.left == ["current.json", Self.old])

        // current.json damaged: the newest checked version is used.
        try Data("{".utf8).write(to: other.store.root.appendingPathComponent("current.json"))
        #expect(other.store.resolve()?.version == Self.old)
    }

    @Test func movesOnFromTheOneFileCopy() async throws {
        // The app's unpacked copy is as new as the old one-file copy: that one goes.
        let same = Home(bundled: Self.new)
        same.folder.script("bin/yt-dlp", "echo \(Self.new)")
        #expect(same.store.resolve()?.kind == .bundled)               // fast from the first start
        #expect(await same.store.prepare())
        #expect(!FileManager.default.fileExists(atPath: same.store.legacy.path))
        #expect(same.store.resolve()?.kind == .bundled)

        // The one-file copy had updated itself past the app's: it stays in use until its successor is unpacked.
        let ahead = Home(), release = try await Release()
        ahead.folder.script("bin/yt-dlp", "echo \(Self.new)")
        #expect(await ahead.store.prepare() == false)                 // = update now
        #expect(ahead.store.resolve()?.kind == .legacy)
        let lease = try await ahead.store.lease()
        #expect(await release.updater(ahead.store).update() == .waiting(Self.new))
        #expect(FileManager.default.fileExists(atPath: ahead.store.legacy.path))
        lease.release()
        #expect(await waitUntil { ahead.left == ["current.json", Self.new] })
        #expect(!FileManager.default.fileExists(atPath: ahead.store.legacy.path))
        #expect(ahead.store.resolve()?.kind == .own)

        // Only a one-file copy (no app copy): it keeps working until then.
        let only = Home(bundled: nil)
        only.folder.script("bin/yt-dlp", "echo \(Self.old)")
        #expect(try await only.store.lease().copy.kind == .legacy)
    }

    @Test func aCopyThatDoesntStartIsPassedOver() async throws {
        let home = Home(), release = try await Release()
        home.folder.script("app/yt-dlp/yt-dlp_macos", "exit 1")
        #expect(await home.store.prepare() == false)                  // = update now
        #expect(home.store.resolve() == nil)
        #expect(await release.updater(home.store).update() == .updated(Self.new))
        #expect(home.store.resolve()?.version == Self.new)
    }

    @Test func neverTwoUpdatesAtOnce() async throws {
        let home = Home(), release = try await Release()
        release.zip = try Release.pack(version: Self.new, in: release.folder, body: "sleep 1; echo \(Self.new)")
        let first = Task { await release.updater(home.store).update() }
        #expect(await waitUntil { release.zipRequests.value == 1 })
        #expect(await release.updater(home.store).update() == .busy)
        #expect(await first.value == .updated(Self.new))
        #expect(release.zipRequests.value == 1)
    }

    @Test func outsideCopiesAreLeftAlone() async throws {
        let folder = TemporaryFolder(), release = try await Release()
        let brew = folder.script("brew/yt-dlp", "echo \(Self.old)")
        let store = YtDlpStore(root: folder.url.appendingPathComponent("bin/ytdlp"), legacy: folder.url.appendingPathComponent("bin/yt-dlp"),
                               bundled: [], external: { brew })
        #expect(await store.prepare())
        #expect(await release.updater(store).update() == .managedElsewhere)
        #expect(try await store.lease().executable == brew)
        #expect(release.server.requests.isEmpty)
    }
}
