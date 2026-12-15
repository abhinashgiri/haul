import Foundation
import CFNetwork
import Testing
@testable import HaulCore

/// NetworkConfig (proxy dictionary, bypass list, site logins, yt-dlp arguments) and FTP reply parsing.
/// Mirrors the Windows engine's network tests.
struct NetworkConfigTests {
    private func url(_ s: String) -> URL { URL(string: s)! }

    private func manual(_ kind: NetworkConfig.ProxyKind = .http, user: String = "", password: String? = nil) -> NetworkConfig {
        var c = NetworkConfig()
        c.proxyMode = .manual
        c.proxyKind = kind
        c.proxyHost = "proxy.example"
        c.proxyPort = 3128
        c.proxyUsername = user
        c.secrets = MemorySecrets(password.map { [NetworkConfig.proxyAccount: $0] } ?? [:])
        return c
    }

    @Test func systemAndNoneModes() {
        var c = NetworkConfig()
        #expect(c.proxyDictionary(for: url("https://a.com/f")) == nil)
        c.proxyMode = .none
        #expect(c.proxyDictionary(for: url("https://a.com/f"))?.isEmpty == true)
        #expect(c.ytdlpArguments() == ["--proxy", ""])
    }

    @Test func httpProxyDictionary() throws {
        let c = manual()
        let d = try #require(c.proxyDictionary(for: url("https://files.example.com/a.zip")))
        #expect(d[kCFNetworkProxiesHTTPEnable as String] as? Int == 1)
        #expect(d[kCFNetworkProxiesHTTPProxy as String] as? String == "proxy.example")
        #expect(d[kCFNetworkProxiesHTTPPort as String] as? Int == 3128)
        #expect(d[kCFNetworkProxiesHTTPSEnable as String] as? Int == 1)
        #expect(d[kCFNetworkProxiesHTTPSProxy as String] as? String == "proxy.example")
        #expect(d[kCFNetworkProxiesSOCKSEnable as String] == nil)
        // Default bypass "<local>": simple names excluded, localhost in the exceptions.
        #expect(d[kCFNetworkProxiesExcludeSimpleHostnames as String] as? Int == 1)
        #expect((d[kCFNetworkProxiesExceptionsList as String] as? [String])?.contains("localhost") == true)
        #expect(c.ytdlpArguments() == ["--proxy", "http://proxy.example:3128"])
    }

    @Test func socksProxyDictionaryWithLogin() throws {
        let c = manual(.socks5, user: "bob", password: "p@ss word")
        let d = try #require(c.proxyDictionary(for: url("http://a.com/")))
        #expect(d[kCFNetworkProxiesSOCKSEnable as String] as? Int == 1)
        #expect(d[kCFNetworkProxiesSOCKSProxy as String] as? String == "proxy.example")
        #expect(d[kCFNetworkProxiesSOCKSPort as String] as? Int == 3128)
        #expect(d[kCFStreamPropertySOCKSUser as String] as? String == "bob")
        #expect(d[kCFStreamPropertySOCKSPassword as String] as? String == "p@ss word")
        #expect(d[kCFNetworkProxiesHTTPEnable as String] == nil)
        #expect(c.ytdlpArguments() == ["--proxy", "socks5://bob:p%40ss%20word@proxy.example:3128"])
        #expect(c.ftpRoute(for: url("ftp://a.com/f")) == ProxyRoute(kind: .socks5, host: "proxy.example", port: 3128,
                                                                     username: "bob", password: "p@ss word"))
    }

    @Test func bypassedHostGoesDirect() {
        var c = manual()
        c.bypass = ["<local>", "example.org", "*.corp", "10.*", "build:8080"]
        #expect(c.proxyDictionary(for: url("http://example.org/x"))?.isEmpty == true)
        #expect(c.proxyDictionary(for: url("http://cdn.example.org/x"))?.isEmpty == true)   // subdomain
        #expect(c.proxyDictionary(for: url("http://notexample.org/x"))?.isEmpty == false)
        #expect(c.isBypassed(url("http://intranet.corp/")))
        #expect(c.isBypassed(url("http://10.1.2.3/")))
        #expect(c.isBypassed(url("http://build:8080/")))
        #expect(!c.isBypassed(url("http://build.example:9090/")))
        #expect(c.isBypassed(url("http://localhost:9000/")))
        #expect(c.isBypassed(url("http://127.0.0.1/")))
        #expect(c.isBypassed(url("http://nas/")))           // no dot
        #expect(!c.isBypassed(url("http://a.com/")))
        #expect(c.ftpRoute(for: url("ftp://localhost/f")) == nil)
        let exceptions = BypassList(c.bypass).exceptions
        #expect(exceptions.contains("example.org") && exceptions.contains("*.example.org") && exceptions.contains("*.corp"))
        #expect(!exceptions.contains { $0.hasPrefix("build") })   // port-specific: only per URL
    }

    @Test func prepareAddsUserAgentProxyLoginAndDropsUserInfo() {
        var c = manual(user: "pu", password: "pp")
        c.userAgent = "UA/1"
        c.bypass = ["local.example"]
        var r = URLRequest(url: url("http://bob:pw@a.com/f"))
        c.prepare(&r)
        #expect(r.url?.absoluteString == "http://a.com/f")
        #expect(r.value(forHTTPHeaderField: "User-Agent") == "UA/1")
        #expect(r.value(forHTTPHeaderField: "Proxy-Authorization") == "Basic " + Data("pu:pp".utf8).base64EncodedString())
        var own = URLRequest(url: url("https://a.com/f"))
        own.setValue("Browser/2", forHTTPHeaderField: "User-Agent")
        c.prepare(&own)
        #expect(own.value(forHTTPHeaderField: "User-Agent") == "Browser/2")
        #expect(own.value(forHTTPHeaderField: "Proxy-Authorization") == nil)   // https: CONNECT challenge instead
        // A redirect to a bypassed (direct) host must not carry the proxy login.
        #expect(c.redirected(r.with(url: url("http://local.example/x"))).value(forHTTPHeaderField: "Proxy-Authorization") == nil)
        var socks = manual(.socks5, user: "pu", password: "pp")
        socks.bypass = []
        #expect(socks.proxyAuthorization(for: url("http://a.com/")) == nil)
    }

    @Test func invalidManualFallsBackToSystem() {
        var c = manual()
        c.proxyHost = "http://proxy"
        #expect(c.validateProxy() != nil)
        #expect(c.proxyDictionary(for: url("http://a.com/")) == nil)
        #expect(c.ytdlpArguments().isEmpty)
        c.proxyHost = ""
        #expect(c.validateProxy() != nil)
        c.proxyHost = "p"
        c.proxyPort = 70000
        #expect(c.validateProxy() != nil)
    }

    @Test func userAgent() {
        var c = NetworkConfig()
        #expect(c.effectiveUserAgent == nil)
        c.userAgent = "  Mozilla/5.0 Test  "
        #expect(c.effectiveUserAgent == "Mozilla/5.0 Test")
        #expect(c.ytdlpArguments() == ["--user-agent", "Mozilla/5.0 Test"])
        c.userAgent = "bad\nagent"
        #expect(c.validateUserAgent() != nil)
        #expect(c.effectiveUserAgent == nil)
    }

    @Test func codableKeepsSettingsButNoPasswords() throws {
        var c = manual(user: "bob", password: "secret")
        c.logins = [SiteLogin(site: "example.com/private", username: "alice", allowUnencrypted: true)]
        c.userAgent = "UA"
        let data = try JSONEncoder().encode(c)
        #expect(!String(decoding: data, as: UTF8.self).contains("secret"))
        let back = try JSONDecoder().decode(NetworkConfig.self, from: data)
        #expect(back == c)
        // Old or partial JSON gets defaults.
        let empty = try JSONDecoder().decode(NetworkConfig.self, from: Data("{}".utf8))
        #expect(empty == NetworkConfig())
        #expect(empty.bypass == ["<local>"])
    }
}

struct SiteLoginTests {
    private func url(_ s: String) -> URL { URL(string: s)! }

    @Test func normalize() {
        #expect(SiteLogin.normalize("https://Example.COM/") == "example.com")
        #expect(SiteLogin.normalize(" bob@Files.example.com:8443/Private/ ") == "files.example.com:8443/Private")
        #expect(SiteLogin(site: "HTTPS://Example.com/a/", username: "u").account == "example.com/a")
    }

    @Test func matchingRules() {
        let logins = [
            SiteLogin(site: "example.com", username: "whole"),
            SiteLogin(site: "example.com/private", username: "private"),
            SiteLogin(site: "example.com:8443", username: "port"),
            SiteLogin(site: "*.cdn.net", username: "wild"),
            SiteLogin(site: "a.cdn.net", username: "exact"),
        ]
        func who(_ s: String) -> String? { SiteLogin.find(in: logins, for: url(s))?.username }
        #expect(who("https://example.com/file") == "whole")
        #expect(who("https://EXAMPLE.com/private/file.zip") == "private")
        #expect(who("https://example.com/private") == "private")
        #expect(who("https://example.com/privateer/x") == "whole")        // prefix on path segments only
        #expect(who("https://example.com:8443/file") == "port")
        #expect(who("https://sub.example.com/file") == nil)             // no subdomains without "*."
        #expect(who("https://b.cdn.net/x") == "wild")
        #expect(who("https://cdn.net/x") == "wild")
        #expect(who("https://a.cdn.net/x") == "exact")                  // exact host beats the wildcard
        #expect(who("https://other.com/") == nil)
    }

    @Test func credentialsNeedEncryptionUnlessAllowed() {
        var c = NetworkConfig()
        c.logins = [SiteLogin(site: "secure.example", username: "s"),
                    SiteLogin(site: "ftp.example", username: "f", allowUnencrypted: true)]
        c.secrets = MemorySecrets(["secure.example": "pw1", "ftp.example": "pw2"])
        #expect(c.credential(for: URL(string: "https://secure.example/a")!) == Credential(user: "s", password: "pw1"))
        #expect(c.credential(for: URL(string: "http://secure.example/a")!) == nil)
        #expect(c.credential(for: URL(string: "ftp://ftp.example/a")!) == Credential(user: "f", password: "pw2"))
    }

    @Test func linkCredentialsOnItsOriginOnly() {
        var c = NetworkConfig()
        c.logins = [SiteLogin(site: "files.example", username: "bob", allowUnencrypted: true)]
        c.secrets = MemorySecrets(["files.example": "saved"])
        let link = URL(string: "ftp://joe:j%40e@files.example/a.bin")!
        #expect(c.credential(for: link, link: link) == Credential(user: "joe", password: "j@e"))
        // A redirect elsewhere never gets the link's login.
        #expect(c.credential(for: URL(string: "ftp://other.example/a.bin")!, link: link) == nil)
        // "user@" without a password: the saved one, if it is for the same user.
        let userOnly = URL(string: "ftp://bob@files.example/a.bin")!
        #expect(c.credential(for: userOnly, link: userOnly) == Credential(user: "bob", password: "saved"))
    }

    @Test func stripAndRedact() {
        let (clean, cred) = LinkCredentials.strip(URL(string: "ftp://bob:s3cr%3At@host/f.zip")!)
        #expect(clean.absoluteString == "ftp://bob@host/f.zip")
        #expect(cred == Credential(user: "bob", password: "s3cr:t"))
        let back = LinkCredentials.with(cred!, in: clean)
        #expect(back.password(percentEncoded: false) == "s3cr:t")
        #expect(LinkCredentials.strip(URL(string: "https://host/x")!).credential == nil)
        #expect(LinkCredentials.redact("failed: ftp://bob:s3cret@host/f") == "failed: ftp://bob:***@host/f")
        #expect(LinkCredentials.redact("pw is hunter2", password: "hunter2") == "pw is ***")
    }
}

struct FTPParseTests {
    @Test func replies() {
        #expect(FTPParse.reply(["220 Welcome"]) == FTPReply(code: 220, text: "Welcome"))
        #expect(FTPParse.reply(["230-Hello", " more", "230 Done"]) == FTPReply(code: 230, text: "Hello"))
        #expect(FTPParse.reply(["230-Hello", "230-still"]) == nil)       // not finished
        #expect(FTPParse.reply(["nonsense"]) == nil)
        #expect(FTPParse.endsMultiline("211 End", code: 211))
        #expect(!FTPParse.endsMultiline("211-x", code: 211))
    }

    @Test func passive() {
        #expect(FTPParse.epsvPort("Entering Extended Passive Mode (|||6446|)") == 6446)
        #expect(FTPParse.epsvPort("Entering Extended Passive Mode") == nil)
        #expect(FTPParse.epsvPort("(|||0|)") == nil)
        let p = FTPParse.pasv("Entering Passive Mode (192,168,1,2,19,137).")
        #expect(p?.host == "192.168.1.2" && p?.port == 19 * 256 + 137)
        #expect(FTPParse.pasv("Entering Passive Mode 192,168,1,2,19") == nil)
        #expect(FTPParse.pasv("(300,1,1,1,1,1)") == nil)
    }

    @Test func sizeAndModified() {
        #expect(FTPParse.size(FTPReply(code: 213, text: "104857600")) == 104_857_600)
        #expect(FTPParse.size(FTPReply(code: 550, text: "No such file")) == nil)
        #expect(FTPParse.size(FTPReply(code: 213, text: "lots")) == nil)
        #expect(FTPParse.mdtm(FTPReply(code: 213, text: "20261210153005")) == "Thu, 10 Dec 2026 15:30:05 GMT")
        #expect(FTPParse.mdtm(FTPReply(code: 213, text: "20261210153005.123")) == "Thu, 10 Dec 2026 15:30:05 GMT")
        #expect(FTPParse.mdtm(FTPReply(code: 500, text: "unknown")) == nil)
    }

    @Test func paths() throws {
        #expect(try FTPParse.path(of: URL(string: "ftp://h/pub/a%20b.iso")!) == "pub/a b.iso")
        #expect(try FTPParse.path(of: URL(string: "ftp://h/%2Fetc/file;type=i")!) == "/etc/file")
        #expect(throws: (any Error).self) { try FTPParse.path(of: URL(string: "ftp://h/")!) }
        #expect(throws: (any Error).self) { try FTPParse.path(of: URL(string: "ftp://h/a%0D%0ADELE%20x")!) }
    }
}

private extension URLRequest {
    func with(url: URL) -> URLRequest {
        var r = self
        r.url = url
        return r
    }
}
