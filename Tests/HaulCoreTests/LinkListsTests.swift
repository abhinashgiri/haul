import Foundation
import Testing
@testable import HaulCore

/// Port of the Windows BatchTestsLinkLists. The store parts (AddToStore) test `LinkLists.plan` instead.
struct LinkListsTests {
    @Test func textListSkipsCommentsBlanksAndDuplicates() {
        let r = LinkLists.parseText("""
            # my links
            https://x.test/a.zip

               https://x.test/b.zip
            https://x.test/a.zip
            see https://x.test/c.zip, and (https://x.test/d_(1).zip).
            just words
            """)
        #expect(r.links.map(\.url) == ["https://x.test/a.zip", "https://x.test/b.zip", "https://x.test/c.zip", "https://x.test/d_(1).zip"])
        #expect(r.warnings.count == 1)
        #expect(r.warnings.first?.contains("just words") == true)
    }

    @Test func textWithDetailsRoundTrips() {
        let links = [LinkEntry(url: "https://x.test/a.zip", fileName: "My A.zip", folder: "/Users/me/Stuff"), LinkEntry(url: "https://x.test/b.zip")]
        let text = LinkLists.toText(links, withDetails: true)
        #expect(text == "https://x.test/a.zip\tMy A.zip\t/Users/me/Stuff\r\nhttps://x.test/b.zip\r\n")
        #expect(LinkLists.parseText(text).links == links)
        #expect(LinkLists.toText(links) == "https://x.test/a.zip\r\nhttps://x.test/b.zip\r\n")
        // A Windows list reads too.
        #expect(LinkLists.parseText("https://x.test/a.zip\tA.zip\tD:\\Stuff\r\n").links.first?.folder == "D:\\Stuff")
    }

    @Test func linksFromPastedHtml() {
        let html = """
            <p>Files: <a href="https://x.test/a.zip">A</a> <a href='/rel/b.pdf'>B</a>
            <img src="https://cdn.x.test/p.jpg" srcset="https://cdn.x.test/p2.jpg 2x">
            <a href="mailto:x@y.z">mail</a> <a href="https://x.test/a.zip#again">dup</a>
            plain https://other.test/c.7z here &amp; there</p>
            """
        #expect(LinkLists.extractLinks(html) == ["https://x.test/a.zip", "https://cdn.x.test/p.jpg", "https://cdn.x.test/p2.jpg", "https://other.test/c.7z"])
        #expect(LinkLists.extractLinks(html, baseURL: URL(string: "https://x.test/page.html")!).contains("https://x.test/rel/b.pdf"))
        #expect(LinkLists.extractLinks("get ftp://x.test/a.iso, or <a href=\"ftps://y.test/b.zip\">this</a>") == ["ftps://y.test/b.zip", "ftp://x.test/a.iso"])
        #expect(LinkLists.parseText(html).links.count == 4)
    }

    @Test func jsonRoundTripKeepsDetailsButNeverCookies() throws {
        let links = [
            LinkEntry(url: "https://x.test/a.zip", fileName: "a.zip", folder: "/Users/me/Downloads/Stuff", queue: "Night", category: "Compressed",
                      referrer: "https://x.test/", cookies: "secret=1", size: 123),
            LinkEntry(url: "https://www.youtube.com/watch?v=abc", kind: "video", quality: "1080", title: "A video"),
        ]
        let json = LinkLists.toJSON(links, exported: Date(timeIntervalSince1970: 1_796_083_200))
        #expect(!json.contains("secret"))
        #expect(json.contains("\"format\": \"haul-links\""))
        let back = LinkLists.parseJSON(json)
        #expect(back.warnings.isEmpty)
        var first = links[0]
        first.cookies = nil
        #expect(back.links == [first, links[1]])
        #expect(LinkLists.detect(json) == .json)
    }

    @Test func jsonFromWindowsReads() {
        let json = """
            {
              "format": "haul-links", "version": 1, "exported": "2026-12-01T00:00:00+00:00",
              // a comment
              "links": [ { "url": "https://x.test/a b.zip", "Name": "a.zip", "userAgent": "UA", "size": 5, "extra": true, }, ]
            }
            """
        let r = LinkLists.parseJSON(json)
        #expect(r.warnings.isEmpty)
        #expect(r.links == [LinkEntry(url: "https://x.test/a%20b.zip", fileName: "a.zip", userAgent: "UA", size: 5)])
        #expect(LinkLists.parseJSON(#"{"format":"other","version":2,"links":[]}"#).warnings.count == 2)
    }

    @Test func jsonAcceptsABareArrayAndReportsBadEntries() {
        let r = LinkLists.parseJSON(#"[{"url":"https://x.test/a"}, {"url":"javascript:alert(1)"}, {"name":"x"}, null]"#)
        #expect(r.links.count == 1)
        #expect(r.warnings.first?.contains("3 entries") == true)
        #expect(!LinkLists.parseJSON("{ not json").warnings.isEmpty)
        #expect(LinkLists.parseJSON("{ not json").links.isEmpty)
    }

    static let ef2Sample =
        "<\r\nhttps://x.test/files/a.zip\r\nreferer: https://x.test/page.html\r\ncookie: sid=42; theme=dark\r\nUser-Agent: Mozilla/5.0 (Windows NT 10.0)\r\nfilename: Report 2026.zip\r\n>\r\n" +
        "<\r\nhttp://x.test/b.iso\r\n>\r\n" +
        "<\r\nhttps://x.test/form\r\npostdata: a=1&b=2\r\n>\r\n" +
        "<\r\nhttps://x.test/members/c.pdf\r\nusername: me\r\npassword: hunter2\r\n>\r\n" +
        "<\r\nftp://x.test/d.zip\r\n>\r\n" +
        "<\r\nhttps://x.test/no-end.zip\r\n" +
        "<\r\nhttps://x.test/last.zip\r\n>\r\n"

    @Test func readsIdmEf2() {
        #expect(LinkLists.detect(Self.ef2Sample) == .ef2)
        let r = LinkLists.parseEF2(Self.ef2Sample)
        #expect(r.links.map(\.url) == ["https://x.test/files/a.zip", "http://x.test/b.iso", "https://x.test/members/c.pdf", "ftp://x.test/d.zip",
                                      "https://x.test/no-end.zip", "https://x.test/last.zip"])
        let a = r.links[0]
        #expect(a.referrer == "https://x.test/page.html")
        #expect(a.cookies == "sid=42; theme=dark")
        #expect(a.userAgent == "Mozilla/5.0 (Windows NT 10.0)")
        #expect(a.fileName == "Report 2026.zip")
        #expect(r.warnings.count == 2)   // POST left out, password not imported (ftp links are imported)
        #expect(!r.warnings.contains { $0.contains("hunter2") })
    }

    @Test func writesEf2ThatReadsBack() {
        let link = LinkEntry(url: "https://x.test/a.zip", fileName: "a.zip", referrer: "https://x.test/", userAgent: "UA", cookies: "c=1")
        let ef2 = LinkLists.toEF2([link])
        #expect(!ef2.contains("c=1"))
        #expect(ef2.hasPrefix("<\r\nhttps://x.test/a.zip\r\n"))
        var expected = link
        expected.cookies = nil
        #expect(LinkLists.parseEF2(ef2).links == [expected])
    }

    @Test func readFileChoosesTheFormat() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("haul-lists-\(UUID().uuidString.prefix(8))")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        func write(_ name: String, _ text: String) throws { try Data(text.utf8).write(to: dir.appendingPathComponent(name)) }
        try write("list.ef2", Self.ef2Sample)
        try write("list.txt", "\u{FEFF}https://x.test/1\nhttps://x.test/2\n")
        try write("list.json", LinkLists.toJSON([LinkEntry(url: "https://x.test/j")]))
        try write("noext", LinkLists.toJSON([LinkEntry(url: "https://x.test/k")]))
        var utf16 = Data([0xFF, 0xFE])
        utf16.append("https://x.test/u16\r\n".data(using: .utf16LittleEndian)!)
        try utf16.write(to: dir.appendingPathComponent("wide.txt"))
        #expect(try LinkLists.readFile(dir.appendingPathComponent("list.ef2").path).links.count == 6)
        #expect(try LinkLists.readFile(dir.appendingPathComponent("list.txt").path).links.count == 2)
        #expect(try LinkLists.readFile(dir.appendingPathComponent("list.json").path).links.map(\.url) == ["https://x.test/j"])
        #expect(try LinkLists.readFile(dir.appendingPathComponent("noext").path).links.map(\.url) == ["https://x.test/k"])
        #expect(try LinkLists.readFile(dir.appendingPathComponent("wide.txt").path).links.map(\.url) == ["https://x.test/u16"])
    }

    // MARK: Adding (plan)

    static func context(_ downloads: String, queues: [LinkListContext.Queue] = [], existing: Set<String> = []) -> LinkListContext {
        LinkListContext(existingURLs: existing, queues: [LinkListContext.Queue(id: "main", name: "Main queue")] + queues,
                        categories: [LinkListContext.Category(name: "Compressed"), LinkListContext.Category(name: "Video", folder: "/Volumes/Media/Video")],
                        downloadFolder: downloads, defaultQuality: "1080")
    }

    @Test func plansAddsWithQueuesFoldersAndSkipsDuplicates() {
        let downloads = "/Users/me/Downloads"
        let ctx = Self.context(downloads, queues: [.init(id: "q-night", name: "Night")], existing: ["https://x.test/already.zip"])
        let saved = downloads + "/Saved"
        let links = [
            LinkEntry(url: "https://x.test/already.zip"),
            LinkEntry(url: "https://x.test/a.zip", fileName: "Renamed.zip", folder: saved, queue: "night", referrer: "https://x.test/p", cookies: "k=v"),
            LinkEntry(url: "https://x.test/b.zip", folder: "relative\\folder", queue: "Unknown queue", category: "Nope"),
            LinkEntry(url: "https://x.test/c.zip", queue: "Weekend"),
            LinkEntry(url: "not a link"),
            LinkEntry(url: "https://x.test/a.zip"),
        ]
        let plan = LinkLists.plan(links, options: LinkAddOptions(queueID: "main", useSavedFolders: true, start: false), context: ctx)
        #expect(plan.adds.count == 3)
        #expect(plan.skippedExisting == 2)
        #expect(plan.invalid == 1)
        #expect(plan.queuesToCreate.isEmpty)

        let a = plan.adds[0]
        #expect(a.fileName == "Renamed.zip")
        #expect(a.folder == saved)
        #expect(a.queueID == "q-night")
        #expect(!a.start)
        #expect(a.referrer == "https://x.test/p")
        #expect(a.cookies == "k=v")

        let b = plan.adds[1]
        #expect(b.folder == nil)          // a relative folder from another PC isn't used
        #expect(b.queueID == "main")
        #expect(b.category == nil)        // unknown category: by file type

        let r2 = LinkLists.plan([LinkEntry(url: "https://x.test/d.zip", queue: "Weekend")], options: LinkAddOptions(createMissingQueues: true), context: ctx)
        #expect(r2.queuesToCreate == ["Weekend"])
        #expect(r2.adds.first?.newQueueName == "Weekend")
        #expect(r2.adds.first?.queueID == nil)
    }

    @Test func savedFoldersFromAListAreCheckedWithoutTouchingTheNetwork() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("haul-folders-\(UUID().uuidString.prefix(8))").path
        let downloads = root + "/Downloads"
        let outside = root + "/Elsewhere"
        try FileManager.default.createDirectory(atPath: outside, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(atPath: root) }
        let inside = downloads + "/Sub"
        let ctx = Self.context(downloads)
        let refused = [
            "\\\\attacker\\share\\x", "//attacker/share", "\\\\?\\C:\\x", "\\\\.\\pipe\\x", "relative\\x", "Downloads",
            downloads + "/../../x", "/Users/me/AppData/Roaming/Microsoft/Windows/Start Menu/Programs/Startup",
            "C:\\Users\\me\\AppData\\Roaming\\Microsoft\\Windows\\Start Menu\\Programs\\Startup",
            "/Users/me/Library/LaunchAgents", "/Library/LaunchDaemons/x",
        ]
        for bad in refused { #expect(LinkLists.savedFolder(bad, context: ctx, confirmed: [bad]) == nil, "\(bad)") }
        #expect(LinkLists.savedFolder(inside, context: ctx, confirmed: []) == inside)
        #expect(LinkLists.savedFolder("/Volumes/Media/Video/Clips", context: ctx, confirmed: []) == "/Volumes/Media/Video/Clips")   // category folder
        #expect(LinkLists.savedFolder(outside, context: ctx, confirmed: []) == nil)
        #expect(LinkLists.savedFolder(outside, context: ctx, confirmed: [outside]) == outside)

        let links = [
            LinkEntry(url: "https://x.test/1", folder: outside),
            LinkEntry(url: "https://x.test/2", folder: inside),
            LinkEntry(url: "https://x.test/3", folder: "\\\\attacker\\share"),
            LinkEntry(url: "https://x.test/4", folder: root + "/does-not-exist"),
        ]
        #expect(LinkLists.foldersNeedingConfirmation(links, context: ctx) == [outside])

        // Off by default: a shared list doesn't choose folders unless asked to.
        #expect(LinkLists.plan(links, options: LinkAddOptions(), context: ctx).adds.allSatisfy { $0.folder == nil })
        let other = Self.context("/Users/other/Downloads")
        #expect(LinkLists.plan(links, options: LinkAddOptions(useSavedFolders: true), context: other).adds.allSatisfy { $0.folder == nil })
        let confirmed = LinkLists.plan(links, options: LinkAddOptions(useSavedFolders: true, confirmedFolders: [outside]), context: ctx)
        #expect(confirmed.adds.map(\.folder) == [outside, inside, nil, nil])
    }

    @Test func exportsNeverContainPasswords() {
        let entries = LinkLists.fromItems([LinkListItem(url: "https://user:s3cret@x.test/a.zip")])
        #expect(entries[0].url == "https://x.test/a.zip")
        let raw = [LinkEntry(url: "ftp://me:pa55@x.test/b.iso", referrer: "https://u:pw2@x.test/page")]
        for text in [LinkLists.toJSON(raw), LinkLists.toText(raw, withDetails: true), LinkLists.toEF2(raw)] {
            #expect(!text.contains("pa55"))
            #expect(!text.contains("pw2"))
            #expect(text.contains("ftp://x.test/b.iso"))
        }
    }

    @Test func exportFromItemsUsesQueueNames() {
        let entries = LinkLists.fromItems([
            LinkListItem(url: "https://x.test/a.zip", fileName: "a.zip", queueName: "Night"),
            LinkListItem(url: "https://www.youtube.com/watch?v=abc", isVideo: true, fileName: "ignored", qualityID: "720",
                         title: "see https://u:pw@x.test/"),
        ])
        #expect(entries[0].queue == "Night")
        #expect(entries[0].fileName == "a.zip")
        #expect(entries[1].kind == "video")
        #expect(entries[1].quality == "720")
        #expect(entries[1].fileName == nil)
        #expect(entries[1].title == "see https://u:***@x.test/")

        // Moving the list to another Mac: same items, in a queue of the same name.
        let other = Self.context("/Users/other/Downloads", queues: [.init(id: "q-other-id", name: "night")])
        let back = LinkLists.parseJSON(LinkLists.toJSON(entries))
        let plan = LinkLists.plan(back.links, options: LinkAddOptions(), context: other)
        #expect(plan.adds.count == 2)
        #expect(plan.adds[0].queueID == "q-other-id")
        #expect(plan.adds[1].isVideo)
        #expect(plan.adds[1].qualityID == "720")
    }
}
