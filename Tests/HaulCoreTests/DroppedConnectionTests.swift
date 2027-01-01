import Foundation
import Testing
@testable import HaulCore

/// New connections that break off early, against Tests/rangeserver.py (2 MB/s per connection). Same as the Windows
/// EngineTests ANewConnectionThatBreaksOffOnceIsNotALimit and ConnectionsClosedEarlyAgainAndAgainAreALimit.
struct DroppedConnectionTests {
    /// Downloads 30 MB and returns the connection count that worked best.
    private func download(_ serverOptions: String...) async throws -> Int {
        let folder = TemporaryFolder()
        let data = Data((0..<30_000_000).map { UInt8(truncatingIfNeeded: $0 &* 31 ^ $0 >> 9) })
        try data.write(to: folder.url.appendingPathComponent("big.bin"))
        let script = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("rangeserver.py")
        let port = Int.random(in: 20_000...45_000)
        let server = Process()
        server.executableURL = URL(fileURLWithPath: "/usr/bin/python3")
        server.arguments = ["-I", script.path, folder.url.path, "--port", "\(port)", "--per-conn", "2M"] + serverOptions
        let output = Pipe()
        server.standardOutput = output
        try server.run()
        defer { server.terminate() }
        _ = output.fileHandleForReading.availableData   // "serving …": it listens in a moment
        try await Task.sleep(nanoseconds: 300_000_000)

        let engine = SegmentedDownload(url: URL(string: "http://127.0.0.1:\(port)/big.bin")!,
                                       destination: folder.url.appendingPathComponent("out.bin"))
        let saved = try await engine.run()
        #expect(try Data(contentsOf: saved) == data)
        return engine.bestConnections
    }

    @Test func aNewConnectionThatBreaksOffOnceIsNotALimit() async throws {
        // 1 = probe, 2 = the first connection, 3 = the second one.
        #expect(try await download("--cut-request", "3:128K") >= 4)
    }

    @Test func connectionsClosedEarlyAgainAndAgainAreALimit() async throws {
        #expect(try await download("--drop-over", "2:128K") == 2)
    }
}
