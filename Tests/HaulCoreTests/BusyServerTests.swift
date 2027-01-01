import Foundation
import Testing
@testable import HaulCore

/// Servers that answer 429 or 503: the prober and the engine wait as long as asked and go on.
@Suite struct BusyServerTests {
    private final class Log: @unchecked Sendable {
        private let lock = NSLock()
        private var times: [Double] = []
        /// Notes a request and returns its number, from 1.
        func add() -> Int {
            lock.lock(); defer { lock.unlock() }
            times.append(Double(DispatchTime.now().uptimeNanoseconds) / 1e9)
            return times.count
        }
        var all: [Double] { lock.lock(); defer { lock.unlock() }; return times }
    }

    @Test func readsRetryAfter() throws {
        let now = Date(timeIntervalSince1970: 1_792_567_680)   // Wed, 21 Oct 2026 07:28:00 GMT
        #expect(RetryAfter.seconds("120") == 120)
        #expect(RetryAfter.seconds(" 0 ") == 0)
        #expect(RetryAfter.seconds("Wed, 21 Oct 2026 07:28:30 GMT", now: now) == 30)
        #expect(RetryAfter.seconds("Wed, 21 Oct 2026 07:00:00 GMT", now: now) == 0)
        for bad in [nil, "", "-5", "soon", "1.5"] { #expect(RetryAfter.seconds(bad) == nil) }
    }

    @Test(arguments: [429, 503]) func probeWaitsAndAsksAgain(status: Int) async throws {
        let log = Log()
        let server = try await TestServer { _ in
            log.add() == 1 ? .busy(status, retryAfter: "1") : .file(Data(count: 1000))
        }
        let info = try await Prober.probe(url: server.base.appendingPathComponent("a.bin"))
        #expect(info.size == 1000)
        #expect(log.all.count == 2)
        #expect(log.all[1] - log.all[0] >= 0.95)
    }

    @Test func probeDoesNotWaitLongerThanItsTimeout() async throws {
        let log = Log()
        let server = try await TestServer { _ in _ = log.add(); return .busy(429, retryAfter: "600") }
        await #expect(throws: HaulError.badStatus(429)) {
            try await Prober.probe(url: server.base.appendingPathComponent("a.bin"), timeout: 10)
        }
        #expect(log.all.count == 1)
    }

    @Test func engineAsksNothingBeforeRetryAfterIsOver() async throws {
        let data = Data((0..<3_000_000).map { UInt8(truncatingIfNeeded: $0 &* 31) })
        let log = Log()
        // 1 = probe, 2 = the first range.
        let server = try await TestServer { _ in
            log.add() == 2 ? .busy(429, retryAfter: "2") : .file(data)
        }
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("haul-busy-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: folder) }
        let engine = SegmentedDownload(url: server.base.appendingPathComponent("a.bin"),
                                       destination: folder.appendingPathComponent("a.bin"))
        let saved = try await engine.run()
        #expect(try Data(contentsOf: saved) == data)
        #expect(log.all[2] - log.all[1] >= 1.95)
    }
}
