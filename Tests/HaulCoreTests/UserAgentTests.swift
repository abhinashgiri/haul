import Foundation
import Testing
@testable import HaulCore

/// What Haul calls itself, and servers that hang up on browsers.
@Suite struct UserAgentTests {
    private let data = Data((0..<1_500_000).map { UInt8(truncatingIfNeeded: $0 &* 31) })
    private let browser = ["User-Agent": "Mozilla/5.0 (Macintosh) Safari/605.1.15"]

    private func download(_ url: URL, headers: [String: String] = [:], network: NetworkConfig = NetworkConfig()) async throws -> Data {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("haul-ua-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: folder) }
        var o = SegmentedDownload.Options()
        o.connections = 2; o.adaptive = false; o.headers = headers; o.network = network; o.maxRetries = 1
        return try Data(contentsOf: try await SegmentedDownload(url: url, destination: folder.appendingPathComponent("f.bin"), options: o).run())
    }

    @Test func ownNameEverywhereAlsoAfterARedirect() async throws {
        let data = data
        let server = try await TestServer { $0.path == "/jump" ? .redirect("/f.bin") : .file(data) }
        #expect(try await download(server.base.appendingPathComponent("jump")) == data)
        #expect(server.requests.count >= 4)
        #expect(server.requests.allSatisfy { $0.headers["user-agent"] == NetworkConfig.defaultUserAgent })
        #expect(NetworkConfig.defaultUserAgent.hasPrefix("Haul/"))
    }

    @Test func customOneWinsAndTheBrowsersOneWinsOverThat() async throws {
        let data = data
        let server = try await TestServer { _ in .file(data) }
        var network = NetworkConfig()
        network.userAgent = "Custom/1"
        _ = try await download(server.base.appendingPathComponent("f.bin"), network: network)
        #expect(server.requests.allSatisfy { $0.headers["user-agent"] == "Custom/1" })
        let before = server.requests.count
        _ = try await download(server.base.appendingPathComponent("f.bin"), headers: browser, network: network)
        #expect(server.requests.dropFirst(before).allSatisfy { $0.headers["user-agent"] == browser["User-Agent"] })
    }

    @Test func asksAgainUnderItsOwnNameWhenTheServerHangsUpOnBrowsers() async throws {
        let data = data
        let server = try await TestServer { $0.headers["user-agent"]?.hasPrefix("Mozilla") == true ? .hangUp : .file(data) }
        let url = server.base.appendingPathComponent("f.bin")
        #expect(try await Prober.probe(url: url, headers: browser, network: NetworkConfig()).userAgent == NetworkConfig.defaultUserAgent)
        #expect(try await download(url, headers: browser) == data)
        // A user agent the user chose is never swapped.
        var network = NetworkConfig()
        network.userAgent = "Mozilla/5.0 chosen"
        let before = server.requests.count
        await #expect(throws: HaulError.self) { try await Prober.probe(url: url, network: network) }
        #expect(server.requests.dropFirst(before).allSatisfy { $0.headers["user-agent"] == "Mozilla/5.0 chosen" })
    }

    @Test func aServerThatHangsUpOnEveryoneStillFails() async throws {
        let server = try await TestServer { _ in .hangUp }
        await #expect(throws: HaulError.self) {
            try await Prober.probe(url: server.base.appendingPathComponent("f.bin"), headers: browser, network: NetworkConfig())
        }
    }
}
