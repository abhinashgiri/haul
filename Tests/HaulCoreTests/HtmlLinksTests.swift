import Foundation
import Testing
@testable import HaulCore

/// Port of the HTML parsing part of the Windows GrabberTests.
struct HtmlLinksTests {
    @Test func parsesTolerantHtml() {
        let html = """
            <html><head><base href="https://cdn.test/base/"><title><a href="t.html"></title>
            <script>document.write('<a href="s.html">')</script><style>a{background:url(x.png)}</style>
            <link rel="stylesheet" href="site.css"><link rel="shortcut icon" href="fav.ico"><link rel="next" href="page2.html">
            </head><body>
            <!-- <a href="c.html"> -->
            <A HREF=unquoted.html>One</A>
            <a href = 'single.html' class=x>Two <b>bold</b></a>
            <a href="amp.php?a=1&amp;b=2&#38;c=3">Amp</a>
            <a name="noref">no href</a>
            <img src="i.jpg" alt="Pic" srcset="i-1x.jpg 1x, i,2x.jpg 2x , i-3.jpg">
            <img data-src="lazy.jpg">
            <picture><source srcset="p.webp 1x, p2.webp 2x" type="image/webp"></picture>
            <video src="v.mp4" poster="v.jpg"><track src="v.vtt"></video><audio src="a.mp3"></audio>
            <iframe src="frame.html"></iframe><embed src="e.swf"><object data="o.pdf"></object>
            <input type="image" src="btn.png"><input type="text" src="no.png">
            <meta http-equiv="Refresh" content="5; URL='later.html'">
            <area href="map.html" alt="Map">
            <a href="broken.html" <a href="after-broken.html">x</a>
            </body></html>
            """
        let page = HtmlLinks.parse(html)
        #expect(page.baseHref == "https://cdn.test/base/")
        #expect(page.links.map(\.url) == [
            "site.css", "fav.ico", "page2.html", "unquoted.html", "single.html", "amp.php?a=1&b=2&c=3",
            "i.jpg", "i-1x.jpg", "i,2x.jpg", "i-3.jpg", "lazy.jpg", "p.webp", "p2.webp", "v.mp4", "v.jpg", "v.vtt", "a.mp3",
            "frame.html", "e.swf", "o.pdf", "btn.png", "later.html", "map.html", "broken.html", "after-broken.html",
        ])
        #expect(page.links[0].source == .stylesheet)
        #expect(page.links[1].source == .embedded)
        #expect(page.links[2].source == .anchor)
        #expect(page.links.first { $0.url == "single.html" }?.text == "Two bold")
        #expect(page.links.first { $0.url == "i.jpg" }?.text == "Pic")
        #expect(page.links.first { $0.url == "later.html" }?.source == .frame)
        #expect(page.links.first { $0.url == "frame.html" }?.source == .frame)
    }

    @Test func srcSetWithCommasInsideUrls() {
        #expect(HtmlLinks.srcSet("a.jpg 1x,b.jpg 2x") == ["a.jpg", "b.jpg"])
        #expect(HtmlLinks.srcSet("img,v=1.jpg 640w, c.jpg 1280w") == ["img,v=1.jpg", "c.jpg"])
        #expect(HtmlLinks.srcSet("x.jpg, y.jpg") == ["x.jpg", "y.jpg"])
        #expect(HtmlLinks.srcSet("  , ").isEmpty)
    }

    @Test func resolvesAndSkipsLinks() {
        let page = URL(string: "https://site.test/dir/page.html?q=1")!
        func r(_ base: String?, _ raw: String) -> String? { HtmlLinks.resolve(page: page, baseHref: base, raw)?.absoluteString }
        #expect(r(nil, "a.zip") == "https://site.test/dir/a.zip")
        #expect(r(nil, "../a.zip#part") == "https://site.test/a.zip")
        #expect(r("https://cdn.test/x/", "a.zip") == "https://cdn.test/x/a.zip")
        #expect(r("/base/", "a.zip") == "https://site.test/base/a.zip")
        #expect(r(nil, "//other.test/b") == "https://other.test/b")
        #expect(r(nil, " a b.zip\n") == "https://site.test/dir/a%20b.zip")
        for skip in ["mailto:a@b.c", "javascript:void(0)", "JavaScript:x()", "data:image/png;base64,xx", "tel:123", "#top", "", "file:///c:/x", "about:blank"] {
            #expect(r(nil, skip) == nil, "\(skip)")
        }
        #expect(r(nil, "ftp://x.test/f.zip") == "ftp://x.test/f.zip")
        #expect(r(nil, "./a:b.html") == "https://site.test/dir/a:b.html")
        #expect(r(nil, "?page=2") == "https://site.test/dir/page.html?page=2")
    }

    @Test func entities() {
        #expect(HTMLEntities.decode("a &amp; b &lt;&#x41;&#66;&eacute; &bogus; &amp") == "a & b <ABé &bogus; &amp")
    }
}
