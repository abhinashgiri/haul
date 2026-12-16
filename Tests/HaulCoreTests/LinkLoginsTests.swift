import Foundation
import Testing
@testable import HaulCore

/// Passwords from links are kept out of the stored link and found again through `NetworkConfig.addingLinkLogins`.
struct LinkLoginsTests {
    private func url(_ s: String) -> URL { URL(string: s)! }

    @Test func strippedLinkFindsItsPasswordAgain() {
        let (stored, credential) = LinkCredentials.strip(url("ftp://bob:s3cret@Files.example.com:2121/pub/a%20b.zip"))
        #expect(credential == Credential(user: "bob", password: "s3cret"))
        #expect(!stored.absoluteString.contains("s3cret"))
        #expect(LinkLogins.site(for: stored) == "Files.example.com:2121/pub/a b.zip")

        var base = NetworkConfig()
        base.secrets = MemorySecrets([LinkLogins.account(for: stored): "s3cret"])
        let config = base.addingLinkLogins([stored])
        #expect(config.credential(for: stored, link: stored) == Credential(user: "bob", password: "s3cret"))
        // Only that file: another file on the same server gets nothing.
        #expect(config.credential(for: url("ftp://files.example.com:2121/pub/other.zip")) == nil)
        // The saved config is unchanged (no extra logins to persist).
        #expect(base.logins.isEmpty)
    }

    @Test func plainHttpLinkAndDefaultPort() {
        let (stored, _) = LinkCredentials.strip(url("http://ann:pw@intranet.local/files/report.pdf"))
        #expect(LinkLogins.site(for: stored) == "intranet.local:80/files/report.pdf")
        var base = NetworkConfig()
        base.secrets = MemorySecrets([LinkLogins.account(for: stored): "pw"])
        let config = base.addingLinkLogins([stored])
        #expect(config.credential(for: url("http://intranet.local/files/report.pdf")) == Credential(user: "ann", password: "pw"))
        #expect(config.credential(for: url("https://intranet.local/files/report.pdf")) == nil)   // other port
    }

    @Test func savedLoginsStillWorkAndLinkWinsForItsFile() {
        var base = NetworkConfig()
        base.logins = [SiteLogin(site: "example.com", username: "saved")]
        let (stored, _) = LinkCredentials.strip(url("https://joe:linkpw@example.com/private/file.bin"))
        base.secrets = MemorySecrets(["example.com": "savedpw", LinkLogins.account(for: stored): "linkpw"])
        let config = base.addingLinkLogins([stored])
        #expect(config.credential(for: url("https://example.com/other")) == Credential(user: "saved", password: "savedpw"))
        #expect(config.credential(for: stored, link: stored) == Credential(user: "joe", password: "linkpw"))
    }

    @Test func linksWithoutUserNameAreIgnored() {
        let base = NetworkConfig()
        let config = base.addingLinkLogins([url("https://example.com/f"), url("ftp://host/x")])
        #expect(config.logins.isEmpty)
        #expect(LinkLogins.login(for: url("https://example.com/f")) == nil)
    }

    @Test func ipv6Host() {
        let stored = url("ftp://bob@[::1]:2121/f.txt")
        #expect(LinkLogins.site(for: stored) == "[::1]:2121/f.txt")
        var base = NetworkConfig()
        base.secrets = MemorySecrets([LinkLogins.account(for: stored): "pw"])
        #expect(base.addingLinkLogins([stored]).credential(for: stored, link: stored) == Credential(user: "bob", password: "pw"))
    }
}
