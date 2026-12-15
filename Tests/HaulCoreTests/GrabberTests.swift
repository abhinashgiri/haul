import Foundation
import Testing
@testable import HaulCore

/// Port of the Windows GrabberTests (robots.txt, patterns, charsets, crawling the test site). The site is served in
/// memory by `FakeSite` instead of siteserver.py.
struct GrabberTests {
    // MARK: Charsets, robots.txt, patterns

    @Test func decodesCharsets() {
        let latin = Data([UInt8(ascii: "<"), UInt8(ascii: "p"), UInt8(ascii: ">"), 0xE9])
        #expect(SiteGrabber.decode(latin, charset: "iso-8859-1").hasSuffix("é"))
        #expect(SiteGrabber.decode(latin, charset: "windows-1252").hasSuffix("é"))
        #expect(SiteGrabber.decode(Data("<p>é".utf8), charset: nil).hasSuffix("é"))
        #expect(SiteGrabber.decode(Data("<meta charset=\"latin1\"><p>".utf8) + Data([0xE9]), charset: nil).contains("é"))
    }

    private func u(_ s: String) -> URL { WebLink.parse(s)! }

    @Test func robotsRules() {
        let r = Robots.parse("""
            User-agent: googlebot
            Disallow: /

            User-agent: *
            User-agent: otherbot
            Disallow: /private/
            Allow: /private/open
            Disallow: /*.pdf$
            Disallow: /tmp
            Crawl-delay: 2
            Sitemap: https://x.test/sitemap.xml
            """)
        #expect(r.isAllowed(u("https://x.test/")))
        #expect(!r.isAllowed(u("https://x.test/private/a.html")))
        #expect(r.isAllowed(u("https://x.test/private/open.html")))
        #expect(!r.isAllowed(u("https://x.test/docs/a.pdf")))
        #expect(r.isAllowed(u("https://x.test/docs/a.pdf?x=1")))
        #expect(!r.isAllowed(u("https://x.test/tmp-files/x")))
        #expect(r.crawlDelay == 2)

        let mine = Robots.parse("User-agent: *\nDisallow: /\n\nUser-agent: Haul\nDisallow: /no-haul\n", userAgent: "Haul/0.1.0")
        #expect(mine.isAllowed(u("https://x.test/page")))      // our own group replaces "*"
        #expect(!mine.isAllowed(u("https://x.test/no-haul/x")))

        #expect(Robots.parse("User-agent: *\nDisallow:\n").isAllowed(u("https://x.test/a")))
        #expect(Robots.parse("garbage\n<html>").isAllowed(u("https://x.test/a")))
        #expect(Robots.allowAll.isAllowed(u("https://x.test/a")))
        #expect(!Robots.parse("User-agent: *\nDisallow: /a%20b\n").isAllowed(u("https://x.test/a b/c")))
        #expect(!Robots.parse("User-agent: *\r\nDisallow: /x\r\n").isAllowed(u("https://x.test/x")))   // CRLF files
    }

    @Test func urlPatternsAndExtensions() {
        #expect(UrlPatterns.matches("*.jpg", "https://x.test/a/B.JPG"))
        #expect(!UrlPatterns.matches("*.jpg", "https://x.test/a.jpg?x=1"))
        #expect(UrlPatterns.matches("thumb", "https://x.test/thumbs/a.jpg"))
        #expect(UrlPatterns.matches("https://x.test/img?/*", "https://x.test/img1/a.png"))
        #expect(!UrlPatterns.matches("", "https://x.test/"))
        #expect(UrlPatterns.parseList("*.jpg\r\n thumb ;") == ["*.jpg", "thumb"])
        #expect(FileTypes.parseList(".JPG, *.png;gif") == ["jpg", "png", "gif"])
        #expect(FileTypes.fileExtension(u("https://x.test/a.b/file.ZIP?x=1")) == "zip")
        #expect(FileTypes.fileExtension(u("https://x.test/a.b/")) == "")
    }

    // MARK: Crawling the test site

    static let depth0Files = [
        "/images/favicon.ico", "/files/a.zip", "/files/b.pdf?x=1&y=2", "/images/photo.jpg", "/images/small.png", "/images/large.png",
        "/images/lazy.webp", "/images/poster.jpg", "/media/clip.mp4", "/media/song.mp3",
    ]

    static let depth1Files = depth0Files + [
        "/files/manual.pdf", "/docs/notes.txt", "/files/open.zip", "/download.php?f=report.zip", "/gallery/g1.jpg",
    ]

    final class ProgressLog: @unchecked Sendable {
        private let lock = NSLock()
        private var list: [GrabberProgress] = []
        func add(_ p: GrabberProgress) { lock.lock(); list.append(p); lock.unlock() }
        var all: [GrabberProgress] { lock.lock(); defer { lock.unlock() }; return list }
    }

    private func grab(_ site: FakeSite, _ start: URL, progress: ProgressLog? = nil, _ change: (inout GrabberOptions) -> Void = { _ in }) async throws -> GrabberResult {
        var o = GrabberOptions(startURL: start)
        o.depth = 0
        o.perHostDelay = 0
        o.requestTimeout = 10
        change(&o)
        let grabber = try SiteGrabber(options: o, fetcher: site)
        if let progress { return await grabber.run { progress.add($0) } }
        return await grabber.run()
    }

    private func paths(_ r: GrabberResult) -> [String] { r.files.map { WebLink.path($0.url) + WebLink.query($0.url) } }

    @Test func depthZeroReadsOnlyTheStartPage() async throws {
        let site = FakeSite()
        let r = try await grab(site, site.url())
        #expect(paths(r) == Self.depth0Files)
        #expect(r.pagesRead == 1)
        #expect(!r.cancelled)
        let b = try #require(r.files.first { WebLink.path($0.url) == "/files/b.pdf" })
        #expect(b.fileName == "b.pdf")
        #expect(b.linkText == "Manual & guide")
        #expect(b.foundOn.absoluteString == site.url().absoluteString)
        // No page was requested but the start page (robots.txt is only read for further pages).
        #expect(site.log == ["GET 127.0.0.1:\(FakeSite.port) /"])
    }

    @Test func depthOneFollowsLinksRespectsRobotsAndFindsDynamicFiles() async throws {
        let site = FakeSite()
        let progress = ProgressLog()
        let r = try await grab(site, site.url("index.html"), progress: progress) { $0.depth = 1 }
        #expect(paths(r) == Self.depth1Files)
        #expect(r.pagesRead == 7)   // index, about, docs, open, download.php, missing, gallery
        #expect(r.blockedByRobots == 1)
        #expect(r.notes.contains { $0.contains("missing.html") && $0.contains("404") })
        #expect(r.notes.contains { $0.contains("robots.txt") })

        let log = site.log
        #expect(!log.contains { $0.contains("/private/secret.html") })
        #expect(log.contains { $0.contains("/private/open.html") })
        #expect(log.filter { $0.contains("/robots.txt") }.count == 1)
        #expect(log.filter { $0.hasSuffix(" /about.html") }.count == 1)     // the #fragment copy isn't read twice
        #expect(!log.contains { $0.contains("localhost") })                 // other sites aren't read
        #expect(!log.contains { $0.contains("commented") || $0.contains("script-link") || $0.contains("not-a-link") })
        #expect(!log.contains { $0.contains("/files/") })                   // files are listed, not fetched

        let report = try #require(r.files.first { WebLink.path($0.url) == "/download.php" })
        #expect(report.fileName == "report.zip")                            // from Content-Disposition
        #expect(report.size == 1500)
        #expect(report.foundOn.absoluteString == site.url("index.html").absoluteString)
        #expect(r.files.first { $0.fileName == "manual.pdf" }?.foundOn.absoluteString == site.url("docs/index.html").absoluteString)

        let all = progress.all
        #expect(all.last?.phase == .done)
        #expect(all.last?.filesFound == 15)
        #expect(all.contains { $0.phase == .readingPages && $0.current != nil })
    }

    @Test func deeperFollowsMetaRefreshAndRobotsCanBeIgnored() async throws {
        let site = FakeSite()
        let r = try await grab(site, site.url()) { $0.depth = 3; $0.respectRobots = false }
        let p = paths(r)
        for expected in ["/files/deep.zip", "/files/deepest.zip", "/files/refresh.7z", "/gallery/sub/g2.jpg", "/files/secret.zip"] {
            #expect(p.contains(expected), "\(expected)")
        }
        #expect(r.blockedByRobots == 0)
        #expect(!site.log.contains { $0.contains("robots.txt") })
        #expect(p.count == Set(p).count)
    }

    @Test func fileTypeFilterIncludeAndExclude() async throws {
        let site = FakeSite()
        let zips = try await grab(site, site.url()) { $0.depth = 1; $0.extensions = FileTypes.parseList("zip") }
        #expect(paths(zips) == ["/files/a.zip", "/files/open.zip", "/download.php?f=report.zip"])

        let images = try await grab(site, site.url()) { $0.depth = 1; $0.extensions = Set(FileTypes.images); $0.include = ["*/images/*"] }
        #expect(paths(images) == ["/images/favicon.ico", "/images/photo.jpg", "/images/small.png", "/images/large.png", "/images/lazy.webp", "/images/poster.jpg"])

        let css = try await grab(site, site.url()) { $0.extensions = FileTypes.parseList("css") }
        #expect(paths(css) == ["/style.css"])

        let noDeep = try await grab(site, site.url()) { $0.depth = 3; $0.exclude = ["deep", "*.mp?"] }
        #expect(!paths(noDeep).contains { $0.contains("deep") || $0.hasSuffix(".mp4") || $0.hasSuffix(".mp3") })
        #expect(!site.log.contains { $0.contains("/deep/") })
    }

    @Test func sameFolderScope() async throws {
        let site = FakeSite()
        let r = try await grab(site, site.url("gallery/index.html")) { $0.depth = 5; $0.scope = .sameFolder }
        #expect(paths(r) == ["/gallery/g1.jpg", "/gallery/sub/g2.jpg"])
        #expect(!site.log.contains { $0.contains("about.html") })

        let wide = try await grab(site, site.url("gallery/index.html")) { $0.depth = 1; $0.scope = .sameSite }
        #expect(paths(wide).contains("/images/photo.jpg"))   // from ../about.html
    }

    @Test func externalPagesOneLevelOnly() async throws {
        let site = FakeSite()
        let r = try await grab(site, site.url()) { $0.depth = 1; $0.externalPagesOneLevel = true }
        let ext = try #require(r.files.first { WebLink.path($0.url) == "/files/ext.zip" })
        #expect(WebLink.host(ext.url) == "localhost")
        #expect(!paths(r).contains { $0.contains("ext2") })
        let log = site.log
        #expect(log.contains { $0.contains("localhost") && $0.hasSuffix("/ext.html") })
        #expect(!log.contains { $0.contains("ext2.html") })

        let sameSiteFiles = try await grab(site, site.url()) { $0.depth = 1; $0.externalPagesOneLevel = true; $0.filesFromOtherSites = false }
        #expect(!sameSiteFiles.files.contains { WebLink.host($0.url) == "localhost" })
    }

    @Test(arguments: [false, true])
    func sizeFilterWithHeadAndWithoutHead(noHead: Bool) async throws {
        let site = FakeSite(noHead: noHead)
        let r = try await grab(site, site.url()) { $0.depth = 1; $0.minSize = 1000; $0.maxSize = 25000 }
        #expect(paths(r) == ["/files/b.pdf?x=1&y=2", "/images/photo.jpg", "/images/large.png", "/images/poster.jpg", "/media/song.mp3",
                             "/files/manual.pdf", "/download.php?f=report.zip", "/gallery/g1.jpg"])
        #expect(r.filteredBySize == 7)   // favicon, a.zip, small, lazy, clip (too big), notes, open.zip
        #expect(r.files.allSatisfy { $0.size != nil })
        #expect(r.files.first { $0.fileName == "photo.jpg" }?.size == 20000)
    }

    @Test func lookUpSizesFillsSizeAndType() async throws {
        let site = FakeSite()
        let r = try await grab(site, site.url("gallery/index.html")) { $0.lookUpSizes = true }
        #expect(paths(r) == ["/gallery/g1.jpg"])
        #expect(r.files.first?.size == 1100)
        #expect(r.files.first?.mimeType == "image/jpeg")
    }

    @Test func pageAndFileLimits() async throws {
        let site = FakeSite()
        let pages = try await grab(site, site.url()) { $0.depth = 3; $0.maxPages = 2; $0.parallel = 1 }
        #expect(pages.pagesRead == 2)
        #expect(paths(pages) == Self.depth0Files)   // about.html adds no new files
        #expect(pages.notes.contains { $0.contains("page limit") })

        let files = try await grab(site, site.url()) { $0.depth = 3; $0.maxFiles = 3 }
        #expect(paths(files) == Array(Self.depth0Files.prefix(3)))
        #expect(files.pagesRead == 1)   // the limit stopped it before reading more pages
        #expect(files.notes.contains { $0.contains("file limit") })
    }

    @Test func cancelReturnsWhatWasFound() async throws {
        let site = FakeSite(delay: 0.4)
        var o = GrabberOptions(startURL: site.url())
        o.depth = 3
        o.parallel = 2
        o.perHostDelay = 0
        let grabber = try SiteGrabber(options: o, fetcher: site)
        let started = Date()
        let task = Task { await grabber.run() }
        try await Task.sleep(nanoseconds: 1_200_000_000)   // after the start page, during the next level
        task.cancel()
        let r = await task.value
        #expect(r.cancelled)
        #expect(Date().timeIntervalSince(started) < 5)
        #expect(Array(paths(r).prefix(Self.depth0Files.count)) == Self.depth0Files)
    }

    @Test func politeParallelismAndPerHostDelay() async throws {
        let site = FakeSite(delay: 0.2)
        _ = try await grab(site, site.url()) { $0.depth = 2; $0.parallel = 2; $0.respectRobots = false }
        #expect((1...2).contains(site.maxConcurrent))

        let slow = FakeSite()
        let started = Date()
        _ = try await grab(slow, slow.url()) { $0.depth = 1; $0.parallel = 4; $0.perHostDelay = 0.15 }
        let requests = slow.log.count   // robots.txt + 7 pages
        #expect(requests >= 8, "\(slow.log)")
        #expect(Date().timeIntervalSince(started) >= 0.15 * Double(requests - 1) * 0.9)
    }

    @Test func crawlDelayFromRobotsIsUsed() async throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("haul-grab-\(UUID().uuidString.prefix(8))")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        try "User-agent: *\nCrawl-delay: 0.5\n".write(to: dir.appendingPathComponent("robots.txt"), atomically: true, encoding: .utf8)
        try "<a href=a.html>a</a><a href=b.html>b</a>".write(to: dir.appendingPathComponent("index.html"), atomically: true, encoding: .utf8)
        try "<a href=x.zip>x</a>".write(to: dir.appendingPathComponent("a.html"), atomically: true, encoding: .utf8)
        try "<a href=y.zip>y</a>".write(to: dir.appendingPathComponent("b.html"), atomically: true, encoding: .utf8)
        let site = FakeSite(root: dir)
        let started = Date()
        let r = try await grab(site, site.url("index.html")) { $0.depth = 1; $0.parallel = 4 }
        #expect(paths(r) == ["/x.zip", "/y.zip"])
        // Once robots.txt is known, a.html and b.html are asked for 0.5 s apart (perHostDelay alone would be 0).
        #expect(Date().timeIntervalSince(started) >= 0.45)
    }

    @Test func resultsBecomeLinkEntriesWithTheirPageAsReferrer() async throws {
        let site = FakeSite()
        let r = try await grab(site, site.url()) { $0.extensions = FileTypes.parseList("zip pdf") }
        let entries = r.files.map(\.linkEntry)
        #expect(entries.map(\.fileName) == ["a.zip", "b.pdf"])
        #expect(entries.allSatisfy { $0.referrer == site.url().absoluteString })
        let list = FakeDownloadList()
        let added = await list.add(entries, to: GrabberAddTarget(start: false))
        #expect(added.count == 2)
    }

    @Test func cookiesOnlyGoToTheStartOrigin() async throws {
        #expect(SiteGrabber.origin(URL(string: "https://x.test/a")!) != SiteGrabber.origin(URL(string: "http://x.test/a")!))
        #expect(SiteGrabber.origin(URL(string: "https://x.test/a")!) != SiteGrabber.origin(URL(string: "https://x.test:8443/a")!))
        #expect(SiteGrabber.origin(URL(string: "https://X.test/a")!) == SiteGrabber.origin(URL(string: "https://x.test:443/b")!))

        let site = FakeSite()
        _ = try await grab(site, site.url()) { $0.depth = 1; $0.externalPagesOneLevel = true; $0.cookies = "sid=1" }
        let log = site.log
        #expect(log.contains { $0.contains("127.0.0.1") && $0.contains("/about.html") && $0.hasSuffix("[cookie]") })
        #expect(log.contains { $0.contains("localhost") && $0.contains("/ext.html") })
        #expect(!log.contains { $0.contains("localhost") && $0.hasSuffix("[cookie]") })
    }

    @Test func rejectsNonWebStartPage() {
        #expect(throws: GrabberError.notWebStartPage) { try SiteGrabber(options: GrabberOptions(startURL: URL(string: "ftp://x.test/")!)) }
    }

    @Test func dispositionNames() {
        #expect(GrabberResponse.dispositionFilename("attachment; filename=my file.zip") == "my file.zip")
        #expect(GrabberResponse.dispositionFilename("attachment; filename=\"quoted name.pdf\"") == "quoted name.pdf")
        #expect(GrabberResponse.dispositionFilename("attachment; filename*=UTF-8''na%C3%AFve.txt; filename=x") == "naïve.txt")
        #expect(GrabberResponse.dispositionFilename("inline") == nil)
    }
}
