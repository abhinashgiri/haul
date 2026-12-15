import Foundation
import Testing
@testable import HaulCore

/// Which waiting downloads start: shared "files at a time", queues with their own limit, the per-server cap.
struct QueueSlotsTests {
    private func c(_ q: String = "main", _ host: String? = nil) -> QueueSlots.Candidate {
        QueueSlots.Candidate(id: UUID(), queueID: q, host: host)
    }

    @Test func sharedLimitInOrder() {
        let list = [c(), c("night"), c(), c()]
        let picked = QueueSlots.pick(candidates: list, running: [], globalLimit: 3, queueLimit: { _ in 0 })
        #expect(picked == list.prefix(3).map(\.id))
    }

    @Test func runningDownloadsUseSharedSlots() {
        let list = [c(), c()]
        let running = [QueueSlots.Running(queueID: "main", host: nil), QueueSlots.Running(queueID: "x", host: nil)]
        let picked = QueueSlots.pick(candidates: list, running: running, globalLimit: 3, queueLimit: { _ in 0 })
        #expect(picked == [list[0].id])
    }

    @Test func queueWithOwnLimitHasOwnSlots() {
        // Global 1 is used up by main, but "night" has 2 of its own.
        let list = [c(), c("night"), c("night"), c("night")]
        let running = [QueueSlots.Running(queueID: "main", host: nil)]
        let picked = QueueSlots.pick(candidates: list, running: running, globalLimit: 1,
                                     queueLimit: { $0 == "night" ? 2 : 0 })
        #expect(picked == [list[1].id, list[2].id])
    }

    @Test func ownLimitCountsItsRunningDownloads() {
        let list = [c("night"), c("night")]
        let running = [QueueSlots.Running(queueID: "night", host: nil)]
        let picked = QueueSlots.pick(candidates: list, running: running, globalLimit: 5,
                                     queueLimit: { $0 == "night" ? 2 : 0 })
        #expect(picked == [list[0].id])
    }

    @Test func fullServerIsSkippedNotBlocking() {
        let list = [c("main", "a.example"), c("main", "a.example"), c("main", "b.example")]
        let picked = QueueSlots.pick(candidates: list, running: [], globalLimit: 3, queueLimit: { _ in 0 },
                                     perServerCap: 1)
        #expect(picked == [list[0].id, list[2].id])
    }

    @Test func serverCapUsesConnectionsInUse() {
        let list = [c("main", "a.example"), c("main", nil)]
        let picked = QueueSlots.pick(candidates: list, running: [], globalLimit: 3, queueLimit: { _ in 0 },
                                     perServerCap: 4, connectionsInUse: { $0 == "a.example" ? 4 : 0 })
        #expect(picked == [list[1].id])
    }

    @Test func globalLimitBelowOneStillAllowsOne() {
        let list = [c(), c()]
        let picked = QueueSlots.pick(candidates: list, running: [], globalLimit: 0, queueLimit: { _ in 0 })
        #expect(picked.count == 1)
    }
}
