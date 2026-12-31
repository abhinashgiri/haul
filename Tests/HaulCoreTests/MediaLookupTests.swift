import Foundation
import Testing
@testable import HaulCore

/// One yt-dlp run per video: remembered answers, shared lookups, cancelling, and what happens when links expire.
/// yt-dlp and ffmpeg are small scripts here; the streams come from a local server.
struct MediaLookupTests {
    /// yt-dlp that logs each lookup and answers with links signed "sig=<number of the lookup>".
    /// `ffmpeg` concatenates its inputs, so the result shows whether every byte is right.
    final class Fake: @unchecked Sendable {
        let folder = TemporaryFolder()
        let video = Data((0..<3_000_000).map { UInt8(truncatingIfNeeded: $0 &* 7 &+ $0 >> 9) })
        let audio = Data((0..<400_000).map { UInt8(truncatingIfNeeded: $0 &* 13 &+ $0 >> 7) })
        var server: TestServer!
        var programs: [String: URL] = [:]
        var page: URL { server.base.appendingPathComponent("watch") }
        var lookups: Int { folder.lines("lookups").count }
        var out: URL { folder.url.appendingPathComponent("out", isDirectory: true) }

        init(proto: String = "https", delay: Double = 0, _ answer: @escaping @Sendable (Fake, TestServer.Request) -> TestServer.Answer) async throws {
            server = try await TestServer { [unowned self] in answer(self, $0) }
            let dir = folder.url.path
            programs["yt-dlp"] = folder.script("bin/yt-dlp", """
            case " $* " in
            *" --dump-json "*)
              echo "$$" >> '\(dir)/pids'
              echo look >> '\(dir)/lookups'
              n=$(wc -l < '\(dir)/lookups' | tr -d ' ')
              \(delay > 0 ? "sleep \(delay)" : "")
              cat <<JSON
            {"id":"vid","title":"T","webpage_url":"\(server.base)/watch?v=1","formats":[\
            {"format_id":"v1","ext":"mp4","vcodec":"avc1","acodec":"none","height":720,"fps":30,"filesize":\(video.count),"protocol":"\(proto)","url":"\(server.base)/v?sig=$n"},\
            {"format_id":"a1","ext":"m4a","vcodec":"none","acodec":"mp4a.40.2","abr":128,"filesize":\(audio.count),"protocol":"\(proto)","url":"\(server.base)/a?sig=$n"}]}
            JSON
              ;;
            *)
              echo "$*" >> '\(dir)/downloads'
              case " $* " in *" --load-info-json "*) cat > '\(dir)/stdin'; [ -e '\(dir)/expired' ] && exit 1 ;; esac
              while [ $# -gt 0 ]; do [ "$1" = -P ] && work=$2; shift; done
              echo done > "$work/output.mp4" ;;
            esac
            """)
            programs["ffmpeg"] = folder.script("bin/ffmpeg", """
            files=(); while [ $# -gt 1 ]; do [ "$1" = -i ] && files+=("$2"); shift; done
            cat "${files[@]}" > "$1"
            """)
        }

        func lookup(_ cache: MediaLookup, _ url: URL? = nil, refresh: Bool = false) async throws -> MediaInfo {
            try await Tools.$overrides.withValue(programs) { try await cache.info(for: url ?? page, network: Self.network, refresh: refresh) }
        }

        func job(_ cache: MediaLookup, connections: Int = 2) async throws -> MediaDownload {
            let info = try await lookup(cache)
            let option = try #require(QualityPicker.options(for: info).first)
            let job = MediaDownload(info: info, option: option, directory: out, connections: connections)
            job.network = Self.network
            let page = try #require(URL(string: info.webpage_url!))
            job.lookUpAgain = { try await cache.info(for: page, network: Self.network, refresh: true) }
            return job
        }

        func run(_ job: MediaDownload) async throws -> URL { try await Tools.$overrides.withValue(programs) { try await job.run() } }

        static let network: NetworkConfig = {
            var n = NetworkConfig()
            n.proxyMode = .none
            return n
        }()
    }

    static func stream(_ f: Fake, _ r: TestServer.Request) -> Data { r.path == "/v" ? f.video : f.audio }

    @Test func lookupAndDownloadRunYtDlpOnce() async throws {
        let fake = try await Fake { f, r in .file(Self.stream(f, r)) }
        let cache = MediaLookup()
        _ = try await fake.lookup(cache)                              // the Add dialog
        // The list keeps the page's own address (webpage_url), not the one typed.
        _ = try await fake.lookup(cache, URL(string: "\(fake.server.base)/watch?v=1"))
        let saved = try await fake.run(try await fake.job(cache))     // the download
        #expect(try Data(contentsOf: saved) == fake.video + fake.audio)
        #expect(fake.lookups == 1)
        #expect(fake.folder.lines("downloads").isEmpty)
        // Nothing signed was left on disk.
        #expect(!FileManager.default.fileExists(atPath: fake.out.appendingPathComponent(".haul-media").path))
    }

    @Test func streamedFormatsGiveTheAnswerBackToYtDlp() async throws {
        let fake = try await Fake(proto: "m3u8_native") { _, _ in .status(404) }
        let cache = MediaLookup()
        let saved = try await fake.run(try await fake.job(cache))
        #expect(saved.pathExtension == "mp4")
        #expect(fake.lookups == 1)
        let line = try #require(fake.folder.lines("downloads").first)
        #expect(line.contains("--load-info-json -"))
        #expect(!line.contains("sig="))                               // links aren't on the command line…
        #expect(fake.folder.text("stdin").contains("sig=1"))          // …but on standard input
        #expect(!fake.folder.text("stdin").contains("webpage_url"))   // so yt-dlp can't look it up by itself
    }

    @Test func expiredStreamedFormatsGoBackToThePageOnce() async throws {
        let fake = try await Fake(proto: "m3u8_native") { _, _ in .status(404) }
        fake.folder.script("expired", "")
        _ = try await fake.run(try await fake.job(MediaLookup()))
        #expect(fake.lookups == 1)                                     // Haul's; the second is yt-dlp's own, below
        let lines = fake.folder.lines("downloads")
        #expect(lines.count == 2)
        #expect(lines.last?.hasSuffix("/watch?v=1") == true)
        // A part that can't be had is an error in both runs, never a video with holes…
        #expect(lines.allSatisfy { $0.contains("--abort-on-error") && $0.contains("--abort-on-unavailable-fragments") })
        // …and the second lookup may cut the video differently, so it doesn't go on in the first run's folder.
        #expect(lines.first?.contains("/vid-720p -o ") == true)
        #expect(lines.last?.contains("/vid-720p/again -o ") == true)
    }

    @Test func onlyAFinishedFileCountsAsTheVideo() throws {
        let folder = TemporaryFolder()
        for name in ["output.f137.mp4", "output.mp4.part", "output.mp4.part-Frag3", "output.mp4.ytdl", "output.ytdl", "output.part", "stream0.mp4"] {
            try Data("x".utf8).write(to: folder.url.appendingPathComponent(name))
        }
        #expect(MediaDownload.finished(in: folder.url).isEmpty)
        try Data("x".utf8).write(to: folder.url.appendingPathComponent("output.mp4"))
        #expect(MediaDownload.finished(in: folder.url).map(\.lastPathComponent) == ["output.mp4"])
    }

    @Test func aHalfJoinedFileFromBeforeIsNotTakenAsDone() async throws {
        let fake = try await Fake(proto: "m3u8_native") { _, _ in .status(404) }
        let work = fake.out.appendingPathComponent(".haul-media/vid-720p")
        try FileManager.default.createDirectory(at: work, withIntermediateDirectories: true)
        try Data("half".utf8).write(to: work.appendingPathComponent("output.mkv"))
        let saved = try await fake.run(try await fake.job(MediaLookup()))
        #expect(try String(contentsOf: saved, encoding: .utf8) == "done\n")
    }

    /// Error texts are shown and saved with the download; video links in them are signed.
    @Test func errorTextsDontCarryPrivateLinks() {
        let text = MediaDownload.cleanError("WARNING: x\nERROR: [generic] abc: Unable to download 'https://me:pw@cdn.example:8443/v/1.ts?sig=SECRET&e=1' (HTTP Error 403), see https://help.example")
        #expect(text == "Unable to download 'https://cdn.example:8443/…' (HTTP Error 403), see https://help.example")
        #expect(MediaDownload.hideLinks("no links here: 50/50?") == "no links here: 50/50?")
    }

    @Test func rememberedOnlyForAWhileAndOnlyForTheSameSettings() async throws {
        let count = Counter(), clock = Clock()
        let cache = MediaLookup(lifetime: 600, now: { clock.now }) { url, _ in
            count.next()
            return try JSONDecoder().decode(MediaInfo.self, from: Data(#"{"id":"x","webpage_url":"https://v.example/watch?v=1"}"#.utf8))
        }
        let page = URL(string: "https://short.example/1")!, network = NetworkConfig()
        _ = try await cache.info(for: page, network: network)
        clock.now += 599
        _ = try await cache.info(for: page, network: network)
        _ = try await cache.info(for: URL(string: "https://v.example/watch?v=1")!, network: network)
        #expect(count.value == 1)
        var other = network
        other.userAgent = "Test/1"
        _ = try await cache.info(for: page, network: other)
        #expect(count.value == 2)
        other.proxyMode = .none
        _ = try await cache.info(for: page, network: other)
        #expect(count.value == 3)
        other.logins = [SiteLogin(site: "v.example", username: "me")]
        _ = try await cache.info(for: page, network: other)
        #expect(count.value == 4)
        clock.now += 2                                                // 601 s after the first
        _ = try await cache.info(for: page, network: network)
        #expect(count.value == 5)
        await cache.forget(page, network: network)
        _ = try await cache.info(for: page, network: network)
        #expect(count.value == 6)
        _ = try await cache.info(for: page, network: network, refresh: true)
        #expect(count.value == 7)
        // The key is a hash: it shows neither the address nor a proxy password.
        #expect(!MediaLookup.key(page, network).contains("example"))
    }

    final class Clock: @unchecked Sendable { var now = Date(timeIntervalSince1970: 1_800_000_000) }

    @Test func expiredLinksAreLookedUpOnceMoreAndTheDownloadContinues() async throws {
        // The first links stop working (403) after 1 MB of the video; the audio was complete by then.
        let sent = Counter()
        let fake = try await Fake { f, r in
            if r.query == "sig=1", r.path == "/v", r.headers["range"] != "bytes=0-0" {
                return sent.next() == 1 ? .partOf(f.video, thenDrop: 1_000_000) : .status(403)
            }
            return .file(Self.stream(f, r))
        }
        let job = try await fake.job(MediaLookup(), connections: 1)
        let saved = try await fake.run(job)
        #expect(try Data(contentsOf: saved) == fake.video + fake.audio)
        #expect(fake.lookups == 2)
        #expect(fake.folder.lines("downloads").isEmpty)
        // The second links were asked only for what was missing.
        let again = fake.server.requests.filter { $0.query == "sig=2" && $0.headers["range"] != "bytes=0-0" }
        let starts = again.filter { $0.path == "/v" }.compactMap { $0.headers["range"].flatMap { Int($0.dropFirst(6).split(separator: "-")[0]) } }
        #expect(!starts.isEmpty && starts.allSatisfy { $0 >= 900_000 })
        #expect(fake.server.requests.filter { $0.path == "/a" && $0.query == "sig=2" }.isEmpty)
    }

    @Test func linksRefusedTwiceGoToYtDlpWithoutAnotherLookup() async throws {
        let fake = try await Fake { _, _ in .status(410) }
        _ = try await fake.run(try await fake.job(MediaLookup()))
        #expect(fake.lookups == 2)
        let line = try #require(fake.folder.lines("downloads").first)
        #expect(line.hasSuffix("/watch?v=1"))                         // the page, not the refused links
    }

    @Test func otherErrorsDontLookUpAgain() async throws {
        let fake = try await Fake { _, _ in .status(404) }
        _ = try await fake.run(try await fake.job(MediaLookup()))
        #expect(fake.lookups == 1)
        #expect(fake.folder.lines("downloads").count == 1)
    }

    @Test func aFinishedStreamIsKeptWhenPaused() async throws {
        // Audio arrives, the video never does; after a pause only the video is fetched.
        let blocked = Flag(true)
        let fake = try await Fake { f, r in
            r.path == "/v" && blocked.on && r.headers["range"] != "bytes=0-0" ? .partOf(f.video, thenDrop: 100_000) : .file(Self.stream(f, r))
        }
        let cache = MediaLookup()
        let job = try await fake.job(cache, connections: 1)
        let task = Task { try await fake.run(job) }
        let mark = fake.out.appendingPathComponent(".haul-media/vid-720p/stream1.m4a.haul-done")
        #expect(await waitUntil { FileManager.default.fileExists(atPath: mark.path) })
        job.pause()
        await #expect(throws: HaulError.paused) { _ = try await task.value }
        // The saved state has no signed link in it.
        let state = fake.folder.text("out/.haul-media/vid-720p/stream0.mp4.haul-state")
        #expect(state.contains("vid-v1") && !state.contains("sig="))
        blocked.on = false
        let before = fake.server.requests.filter { $0.path == "/a" }.count
        let saved = try await fake.run(try await fake.job(cache, connections: 1))
        #expect(try Data(contentsOf: saved) == fake.video + fake.audio)
        #expect(fake.server.requests.filter { $0.path == "/a" }.count == before)
        #expect(fake.lookups == 1)
    }

    final class Flag: @unchecked Sendable { var on: Bool; init(_ on: Bool) { self.on = on } }

    @Test func twoRequestsShareOneLookupAndOneMayLeave() async throws {
        let fake = try await Fake(delay: 0.6) { _, _ in .status(404) }
        let cache = MediaLookup()
        let first = Task { try await fake.lookup(cache) }, second = Task { try await fake.lookup(cache) }
        #expect(await waitUntil { fake.lookups == 1 })
        first.cancel()
        await #expect(throws: CancellationError.self) { _ = try await first.value }
        #expect(try await second.value.id == "vid")                   // still running for the second
        #expect(fake.lookups == 1)
    }

    @Test func closingTheDialogStopsYtDlpAndWhatItStarted() async throws {
        let fake = try await Fake(delay: 30) { _, _ in .status(404) }
        let cache = MediaLookup()
        let task = Task { try await fake.lookup(cache) }
        #expect(await waitUntil { !fake.folder.lines("pids").isEmpty })
        let pid = try #require(fake.folder.lines("pids").first.flatMap { Int32($0) })
        var children = [pid_t](repeating: 0, count: 8)
        #expect(await waitUntil { proc_listchildpids(pid, &children, 32) > 0 })   // its "sleep"
        let child = children[0]
        let start = Date()
        task.cancel()
        await #expect(throws: CancellationError.self) { _ = try await task.value }
        #expect(await waitUntil(5) { kill(pid, 0) != 0 && kill(child, 0) != 0 })
        #expect(Date().timeIntervalSince(start) < 5)
        // Asking again starts afresh instead of joining the stopped one.
        let again = Task { try await fake.lookup(cache) }
        #expect(await waitUntil { fake.lookups == 2 })
        again.cancel()
        _ = try? await again.value
    }

    @Test func stoppedBeforeItStartsNeverStarts() async throws {
        let folder = TemporaryFolder()
        let child = ChildProcess(folder.script("p", "echo x > '\(folder.url.path)/ran'"), [])
        child.terminate()
        await #expect(throws: CancellationError.self) { _ = try await child.run() }
        #expect(folder.text("ran").isEmpty)
    }

    @Test func bigInputToAProgramThatDoesntReadIt() async throws {
        let folder = TemporaryFolder()
        let child = ChildProcess(folder.script("p", "exit 3"), [], input: Data(count: 5_000_000))
        #expect(try await child.run().status == 3)                    // no SIGPIPE, no hang
    }
}
