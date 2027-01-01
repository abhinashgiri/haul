import Foundation
import Testing
@testable import HaulCore

/// Looking for a newer Haul for Mac, with made-up release lists from a local server.
struct UpdateCheckerTests {
    static func release(_ tag: String, page: String? = nil, draft: Bool = false, pre: Bool = false) -> [String: Any] {
        ["tag_name": tag, "html_url": page ?? "https://github.com/abhinashgiri/haul/releases/tag/\(tag)", "draft": draft, "prerelease": pre]
    }

    func check(_ releases: [[String: Any]], current: String = "0.2.1") async throws -> UpdateChecker.Outcome {
        let data = try JSONSerialization.data(withJSONObject: releases)
        return try await check(answer: .file(data), current: current)
    }

    func check(answer: TestServer.Answer, current: String = "0.2.1") async throws -> UpdateChecker.Outcome {
        let server = try await TestServer { _ in answer }
        var network = NetworkConfig()
        network.proxyMode = .none
        return await UpdateChecker(list: server.base.appendingPathComponent("releases"), network: network).check(current: current)
    }

    func isFailure(_ o: UpdateChecker.Outcome) -> Bool { if case .failed = o { return true } else { return false } }

    @Test func findsTheHighestMacRelease() async throws {
        let found = try await check([Self.release("windows-v9.0.0"), Self.release("mac-v0.2.2"), Self.release("mac-v0.10.0"),
                                     Self.release("mac-v0.9.9"), Self.release("v5.0.0")])
        #expect(found == .available(HaulUpdate(version: AppVersion("0.10.0")!,
                                               page: URL(string: "https://github.com/abhinashgiri/haul/releases/tag/mac-v0.10.0")!)))
    }

    @Test func otherReleasesDontCount() async throws {
        #expect(try await check([Self.release("windows-v9.0.0"), Self.release("v9.0.0"), Self.release("mac-v0.2.1"), Self.release("mac-v0.2.0"),
                                 Self.release("mac-v9.0.0", draft: true), Self.release("mac-v9.0.0", pre: true),
                                 Self.release("mac-v9.0.0-beta"), Self.release("mac-vnext")]) == .upToDate)
        #expect(try await check([]) == .upToDate)
    }

    @Test func troubleIsNotUpToDate() async throws {
        #expect(isFailure(try await check(answer: .status(403))))
        #expect(isFailure(try await check(answer: .status(404))))
        #expect(isFailure(try await check(answer: .hangUp)))
        #expect(isFailure(try await check(answer: .file(Data("<html>".utf8)))))
        #expect(isFailure(try await check(answer: .file(Data("{\"message\":\"no\"}".utf8)))))
        #expect(isFailure(try await check([], current: "dev")))
    }

    @Test func opensOnlyHaulsOwnPages() async throws {
        for bad in ["https://example.com/abhinashgiri/haul/releases/tag/x", "http://github.com/abhinashgiri/haul/releases/tag/x",
                    "https://github.com/someone/else/releases/tag/x", "https://github.com:8443/abhinashgiri/haul/releases/tag/x",
                    "https://me@github.com/abhinashgiri/haul/releases/tag/x", "https://github.com/abhinashgiri/haul/releases/../../../x/y",
                    "https://github.com/abhinashgiri/haul/releases/%2e%2e/x", "https://github.com/abhinashgiri/haul/releasesx", "file:///etc/passwd"] {
            #expect(!UpdateChecker.isReleasePage(URL(string: bad)!), "\(bad)")
            #expect(try await check([Self.release("mac-v1.0.0", page: bad)])
                    == .available(HaulUpdate(version: AppVersion("1.0.0")!, page: UpdateChecker.releasesPage)))
        }
    }

    @Test func versions() {
        #expect(AppVersion("1.2") == AppVersion("1.2.0"))
        #expect(AppVersion("0.10.0")! > AppVersion("0.9.9")!)
        #expect(AppVersion("1.0")!.description == "1.0.0")
        for bad in ["", "1.", "1.2.3.4", "1.-2", "+1.2", "1.2b", "٣.1", "99999999999999999999"] { #expect(AppVersion(bad) == nil, "\(bad)") }
    }

    @Test func weekly() {
        let now = Date(), day = 86400.0
        #expect(UpdateChecker.isDue(last: nil, now: now))
        #expect(!UpdateChecker.isDue(last: now - 6 * day, now: now))
        #expect(UpdateChecker.isDue(last: now - 7 * day, now: now))
        #expect(UpdateChecker.isDue(last: now + day, now: now))
    }
}
