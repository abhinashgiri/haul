import Foundation
import Testing
@testable import HaulCore

/// Ports of the Windows AppCoreTests (links, haul://, ftp links), UnitTests (file names) and AppCoreTestsIdm
/// (page links), plus checks that links are normalised like .NET's `Uri.AbsoluteUri`.
struct LinkDetectionTests {
    @Test(arguments: [
        ("https://example.com/file.zip", true),
        ("  https://example.com/a/b/Setup.EXE \n", true),
        ("http://example.com/movie.mkv?sig=abc", true),
        ("https://www.youtube.com/watch?v=aqz-KE-bpKQ", true),
        ("https://youtu.be/aqz-KE-bpKQ", true),
        ("https://m.vimeo.com/123", true),
        ("https://example.com/page.html", false),
        ("https://example.com/", false),
        ("https://notyoutube.com/watch?v=x", false),
        ("ftp://example.com/file.zip", true),
        ("gopher://example.com/file.zip", false),
        ("file.zip", false),
        ("see https://example.com/file.zip", false),
        ("", false),
    ])
    func clipboardDetection(text: String, offered: Bool) {
        #expect((LinkDetection.downloadableLink(text) != nil) == offered)
    }

    @Test func nilIsNotALink() {
        #expect(LinkDetection.downloadableLink(nil) == nil)
    }

    @Test(arguments: [
        ("ftp://ftp.example.com/pub/file.iso", true),
        ("  ftps://files.example.com/a/b/data.bin ", true),
        ("ftp://user:secret@ftp.example.com/x.zip", true),
        ("FTP://FTP.EXAMPLE.COM/X.ZIP", true),
        ("file:///C:/x.zip", false),
        ("gopher://example.com/x", false),
        ("mailto:a@example.com", false),
        ("ftp:///nohost.zip", false),
    ])
    func ftpLinksAreDownloadableLinks(text: String, ok: Bool) {
        #expect((LinkDetection.asWebLink(text) != nil) == ok)
    }

    @Test func clipboardOffersFtpFilesButNotFolders() {
        #expect(LinkDetection.downloadableLink("ftp://ftp.example.com/pub/README") != nil)
        #expect(LinkDetection.downloadableLink("ftps://ftp.example.com/pub/data.iso") != nil)
        #expect(LinkDetection.downloadableLink("ftp://ftp.example.com/pub/") == nil)
        #expect(LinkDetection.downloadableLink("ftp://ftp.example.com/pub/a.iso", skip: SkipRules(siteExceptions: ["example.com"])) == nil)
    }

    @Test func ftpLinksAreNeverVideoPages() {
        #expect(!LinkDetection.isVideoPage(URL(string: "ftp://www.youtube.com/watch?v=x")!))
        #expect(!LinkDetection.isPlaylist(URL(string: "ftp://youtube.com/playlist?list=1")!))
        #expect(LinkDetection.isVideoPage(URL(string: "https://www.youtube.com/watch?v=x")!))
        #expect(LinkDetection.isPlaylist(URL(string: "https://www.youtube.com/playlist?list=1")!))
        #expect(LinkDetection.isPlaylist(URL(string: "https://www.youtube.com/@channel")!))
        #expect(!LinkDetection.isPlaylist(URL(string: "https://www.youtube.com/watch?v=1&list=2")!))
    }

    @Test func skipRulesAndMinimumSize() {
        let skip = SkipRules(minSizeKB: 10, extensions: [".JPG", " gif"], siteExceptions: ["*.skip.test"])
        #expect(LinkDetection.isSkipped(URL(string: "https://cdn.skip.test/a.zip")!, skip: skip))
        #expect(LinkDetection.isSkipped(URL(string: "https://x.test/a.jpg")!, skip: skip))
        #expect(LinkDetection.isSkipped(URL(string: "https://x.test/a")!, skip: skip, fileName: "pic.GIF"))
        #expect(!LinkDetection.isSkipped(URL(string: "https://x.test/a.zip")!, skip: skip))
        #expect(LinkDetection.isTooSmall(9_999, skip: skip))
        #expect(!LinkDetection.isTooSmall(10_000, skip: skip))
        #expect(!LinkDetection.isTooSmall(nil, skip: skip))
    }

    @Test(arguments: [
        ("haul://add?url=https%3A%2F%2Fexample.com%2Fa%20b.zip", "https://example.com/a%20b.zip"),
        ("haul://add/?url=http://example.com/x.iso&filename=My%20File.iso", "http://example.com/x.iso"),
        ("HAUL:add?url=https%3A%2F%2Fyoutu.be%2Fabc", "https://youtu.be/abc"),
        ("haul://add?url=ftp%3A%2F%2Fexample.com%2Fa.zip", "ftp://example.com/a.zip"),
        ("haul://add?url=gopher%3A%2F%2Fexample.com%2Fa.zip", nil),
        ("haul://remove?url=https%3A%2F%2Fexample.com%2Fa.zip", nil),
        ("haul://add", nil),
        ("https://example.com/a.zip", nil),
    ] as [(String, String?)])
    func haulURLParsing(text: String, expected: String?) {
        #expect(HaulURL.parse(text)?.url == expected)
    }

    @Test func haulURLCarriesTheFileNameAndRoundTrips() throws {
        let link = try #require(HaulURL.parse("haul://add/?url=http://example.com/x.iso&filename=My%20File.iso&referrer=https%3A%2F%2Fp.test%2F"))
        #expect(link.filename == "My File.iso")
        #expect(link.referrer == "https://p.test/")
        #expect(HaulURL.parse(HaulURL.build("https://e.test/a?b=1&c=2"))?.url == "https://e.test/a?b=1&c=2")
    }

    @Test func pageLinksGetOnlyTheirOwnSitesCookies() {
        let links: [(url: String?, text: String?)] = [
            ("https://site.test/a.zip", " A "), ("https://cdn.other.test/b.zip", nil), ("http://site.test/c.zip", nil),
            ("https://site.test/a.zip#x", "again"), ("mailto:x@y.test", nil), ("https://SITE.test/d.zip", nil),
        ]
        let cookiesFor = PageLinks.sameOriginCookies(page: "https://site.test/page", cookies: "sid=1")
        let r = PageLinks.entries(links, referrer: "https://site.test/page", cookiesFor: cookiesFor, userAgent: "UA/1")
        #expect(r.entries.map(\.url) == ["https://site.test/a.zip", "https://cdn.other.test/b.zip", "http://site.test/c.zip", "https://site.test/d.zip"])
        #expect(r.skipped == 1)
        #expect(r.entries[0].cookies == "sid=1")
        #expect(r.entries[1].cookies == nil)
        #expect(r.entries[2].cookies == nil)
        #expect(r.entries[3].cookies == "sid=1")
        #expect(r.entries.allSatisfy { $0.userAgent == "UA/1" && $0.referrer == "https://site.test/page" })
        #expect(r.texts["https://site.test/a.zip"] == "A")
        #expect(PageLinks.entries([("https://site.test/a.zip", nil)], referrer: "https://site.test/").entries.allSatisfy { $0.cookies == nil })
    }

    @Test(arguments: [
        ("HTTP://X.Test", "http://x.test/"),
        ("https://x.test:443/a/./b/../c", "https://x.test/a/c"),
        ("http://x.test:8080/a b.zip", "http://x.test:8080/a%20b.zip"),
        ("https://x.test/Vidéo.mp4", "https://x.test/Vid%C3%A9o.mp4"),
        ("https://x.test/100%/a%20b", "https://x.test/100%25/a%20b"),
        ("http://[::1]:8080/f1.bin", "http://[::1]:8080/f1.bin"),
        ("https://x.test/a?q=1#frag", "https://x.test/a?q=1#frag"),
    ])
    func linksAreNormalisedLikeDotNet(text: String, expected: String) {
        #expect(LinkDetection.asWebLink(text, allowSpaces: true)?.absoluteString == expected)
    }

    @Test func withoutUserInfoAndFragment() {
        #expect(WebLink.withoutUserInfo("ftp://me:pa55@x.test/b.iso") == "ftp://x.test/b.iso")
        #expect(WebLink.withoutUserInfo("not a link") == "not a link")
        #expect(WebLink.withoutFragment(URL(string: "https://x.test/a?b#c")!).absoluteString == "https://x.test/a?b")
    }
}

struct FileNameTests {
    @Test(arguments: [
        ("a<b>c:d\"e/f\\g|h?i*j.txt", "a_b_c_d_e_f_g_h_i_j.txt"),
        ("CON", "_CON"),
        ("con.txt", "_con.txt"),
        ("Lpt1.log", "_Lpt1.log"),
        ("console.txt", "console.txt"),
        ("...hidden", "hidden"),
        ("  name.  ", "name"),
        ("", "download"),
        ("tab\there", "tab_here"),
        ("Vidéo 日本語.mp4", "Vidéo 日本語.mp4"),
    ])
    func sanitize(input: String, expected: String) {
        #expect(FileNames.sanitize(input) == expected)
    }

    @Test func longNamesKeepTheirExtension() {
        let name = FileNames.sanitize(String(repeating: "x", count: 400) + ".mp4")
        #expect(name.count == 240)
        #expect(name.hasSuffix(".mp4"))
        let wide = FileNames.sanitize(String(repeating: "日", count: 400) + ".mp4")
        #expect(wide.utf8.count <= 250)
        #expect(wide.hasSuffix(".mp4"))
    }

    @Test func uniqueAddsNumbers() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("haul-names-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        let path = dir.appendingPathComponent("file.zip").path
        #expect(FileNames.unique(path) == path)
        FileManager.default.createFile(atPath: path, contents: Data())
        #expect(FileNames.unique(path) == dir.appendingPathComponent("file (1).zip").path)
        FileManager.default.createFile(atPath: dir.appendingPathComponent("file (1).zip").path, contents: Data())
        #expect(FileNames.unique(path) == dir.appendingPathComponent("file (2).zip").path)
        #expect(FileNames.pathExtension(".hidden") == ".hidden")
        #expect(FileNames.pathExtension("a.") == "")
    }
}
