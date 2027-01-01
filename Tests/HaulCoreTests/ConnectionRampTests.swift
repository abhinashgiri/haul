import Testing
@testable import HaulCore

/// The adaptive ramp's decisions on a simulated clock: no sockets, no timing noise. Each simulated connection needs
/// `firstByteDelay` seconds before data flows; the server's total speed is a function of how many flow.
/// The engine calls `evaluate` every 0.25 s, like here. Mirrors the Windows engine's NetTestsRamp.
private final class Sim {
    var ramp = ConnectionRamp(maxLevel: 8)
    var time = 0.0
    var bytes: Int64 = 0
    var started: [Double] = []
    var levels: [Int] = []
    let speed: (Int) -> Double            // bytes/s for this many flowing connections
    let firstByteDelay: Double
    var refuses: (Double, Int) -> Bool = { _, _ in false }   // (time, connections open already): refused with 429/503
    var refusals: [Double] = []
    var stalled: (Double) -> Bool = { _ in false }   // no data at all during these times (a busy machine)

    init(firstByteDelay: Double = 0, speed: @escaping (Int) -> Double) {
        self.firstByteDelay = firstByteDelay
        self.speed = speed
    }

    func run(_ seconds: Double, start: Int = 1, until: (() -> Bool)? = nil) {
        setLevel(start)
        let end = time + seconds
        while time < end, until?() != true {
            let tick = 0.25
            let flowing = started.filter { time >= $0 + firstByteDelay }.count
            if !stalled(time) { bytes += Int64(speed(flowing) * tick) }
            time += tick
            let allFlowing = started.allSatisfy { time >= $0 + firstByteDelay }
            if let target = ramp.evaluate(now: time, received: bytes, allFlowing: allFlowing) { setLevel(target) }
        }
    }

    private func setLevel(_ target: Int) {
        let target = min(max(target, 1), ramp.maxLevel)
        while started.count < target { started.append(time) }
        while started.count > target { started.removeLast() }
        ramp.levelSet(now: time, level: target)
        levels.append(target)
        // The newest connections are the refused ones; the engine closes them one by one.
        while started.count > 1, started.last == time, refuses(time, started.count - 1) {
            ramp.serverPushedBack(now: time, workers: started.count)
            refusals.append(time)
            started.removeLast()
        }
    }
}

private let perConnection = 500_000.0

@Suite struct ConnectionRampTests {
    @Test(arguments: [0.0, 0.6, 1.5, 5.0]) // 5 s: slower than the 3 s wait, measured anyway, still finds the gain
    func climbsToTheMaximumWhenEveryConnectionAdds(firstByteDelay: Double) {
        let sim = Sim(firstByteDelay: firstByteDelay) { Double($0) * perConnection }
        sim.run(60)
        #expect(sim.levels == [1, 2, 4, 8])
        #expect(sim.ramp.learned == 8)
    }

    @Test func reachesFourInAboutSevenSecondsWithSlowStartingConnections() {
        // 500 KB/s per connection, 0.6 s to the first byte.
        let sim = Sim(firstByteDelay: 0.6) { Double($0) * perConnection }
        sim.run(30, until: { sim.ramp.learned >= 4 })
        #expect(sim.ramp.learned >= 4, "learned \(sim.ramp.learned)")
        #expect((4...7.5).contains(sim.time), "time \(sim.time)")
        #expect((2_000_000...7_000_000).contains(sim.bytes), "bytes \(sim.bytes)")
    }

    @Test func staysAtOneWhenTheServerGivesNoMore() {
        let sim = Sim(firstByteDelay: 0.3) { _ in 2_000_000 }
        sim.run(60)
        #expect(sim.ramp.learned == 1)
        #expect(sim.levels.last == 1)
        // Tried 2, went back, held 10 s, tried again, held 20 s, …: never more than 2.
        #expect(sim.levels.allSatisfy { (1...2).contains($0) })
        #expect((2...4).contains(sim.levels.filter { $0 == 2 }.count), "levels \(sim.levels)")
    }

    @Test func settlesWhereTheServerStopsGivingMore() {
        // A server that throttles per IP above 2 connections.
        let sim = Sim(firstByteDelay: 0.2) { Double(min($0, 2)) * perConnection }
        sim.run(40)
        #expect(sim.ramp.learned == 2, "levels \(sim.levels)")
        // 1 → 2 → 4 (no gain) → back to 2, hold 10 s → retry 4 → back to 2, hold 20 s …
        #expect(Array(sim.levels.prefix(6)) == [1, 2, 4, 2, 4, 2])
        #expect(!sim.levels.contains(8))
    }

    @Test func justUnderFifteenPercentIsNotWorthIt() {
        let sim = Sim { $0 == 1 ? 1_000_000 : 1_140_000 }
        sim.run(30)
        #expect(sim.ramp.learned == 1)
        let more = Sim { $0 == 1 ? 1_000_000 : 1_160_000 }
        more.run(30)
        #expect(more.ramp.learned == 2)
    }

    @Test func oneStalledSecondDoesNotPinTheDownloadLow() {
        // The machine stalls for a moment right while 4 connections are measured. Without a second look, the ramp
        // went back to 2 and held there for 10 s.
        let sim = Sim(firstByteDelay: 0.6) { Double($0) * perConnection }
        var stalledOnce = false
        var stallFrom: Double?
        sim.stalled = { [unowned sim] t in
            if !stalledOnce, sim.started.count == 4, sim.started.allSatisfy({ t >= $0 + 0.6 }) {
                if stallFrom == nil { stallFrom = t }
                if t < stallFrom! + 0.75 { return true }
                stalledOnce = true
            }
            return false
        }
        sim.run(15)
        #expect(stallFrom != nil, "the stall never happened")
        #expect(sim.levels == [1, 2, 4, 8])
    }

    @Test func speedLimitStopsTheRamp() {
        var ramp = ConnectionRamp(maxLevel: 8)
        var bytes: Int64 = 0
        ramp.levelSet(now: 0, level: 1)
        for i in 1...80 {
            ramp.limitedBySpeedLimit()
            bytes += 125_000
            #expect(ramp.evaluate(now: Double(i) * 0.25, received: bytes, allFlowing: true) == nil)
        }
        #expect(ramp.learned == 1)
    }

    @Test func aBadMomentDoesNotPinTheDownloadLow() {
        // The server refuses everything new for the first 5 s. Without another try, it stayed at 1 for good.
        let sim = Sim { Double($0) * perConnection }
        sim.refuses = { time, _ in time < 5 }
        sim.run(40)
        #expect(sim.refusals.count == 1)
        #expect(sim.ramp.learned == 8, "levels \(sim.levels)")
        #expect(sim.levels.contains(8))
    }

    @Test func aRealLimitIsTriedTwiceMoreAndThenLeftAlone() {
        let sim = Sim { Double($0) * perConnection }
        sim.refuses = { _, open in open >= 4 }
        sim.run(1200)
        // 4 → 8: four refused; then two tries with a single connection, 10 and 20 s later.
        #expect(sim.refusals.count == 6, "refused at \(sim.refusals)")
        #expect(sim.refusals.last! < 60)
        #expect(sim.ramp.maxLevel == 4)
        #expect(sim.ramp.learned == 4)
    }

    @Test func refusalsThatComeBackDoNotGoOnForever() {
        // One more is always taken, more than that never: each try works, the next step is refused.
        let sim = Sim { Double($0) * perConnection }
        sim.refuses = { [unowned sim] _, open in open >= 2 && !(sim.refusals.count > 0 && open == 2 && sim.started.count == 3) }
        sim.run(1200)
        #expect(sim.refusals.count <= 12, "refused at \(sim.refusals)")
        #expect(sim.refusals.last! < 200)
    }

    @Test func aBadMomentFollowedByARealLimitSettlesAtTheLimit() {
        let sim = Sim { Double($0) * perConnection }
        sim.refuses = { time, open in time < 5 || open >= 6 }
        sim.run(300)
        #expect(sim.ramp.learned == 6, "levels \(sim.levels)")
        // 1, then 8 → 6 (soon after a try that worked, so it counts as one), then one try.
        #expect(sim.refusals.count == 4, "refused at \(sim.refusals)")
    }

    @Test func retryAfterLengthensTheHold() {
        var ramp = ConnectionRamp(maxLevel: 8)
        ramp.levelSet(now: 0, level: 2)
        ramp.serverPushedBack(now: 0, workers: 2, retryAfter: 60)
        var t = 0.25
        while t < 60 {
            #expect(ramp.evaluate(now: t, received: Int64(t * 1_000_000), allFlowing: true) == nil)
            t += 0.25
        }
        while t < 62, ramp.maxLevel == 1 {
            _ = ramp.evaluate(now: t, received: Int64(t * 1_000_000), allFlowing: true)
            t += 0.25
        }
        #expect(ramp.maxLevel == 2)
    }

    @Test func serverPushBackLowersTheCeiling() {
        var ramp = ConnectionRamp(maxLevel: 8)
        ramp.levelSet(now: 0, level: 4)
        ramp.serverPushedBack(now: 0, workers: 4)
        #expect(ramp.maxLevel == 3)
        #expect(ramp.level == 3)
        #expect(ramp.learned == 1)
        // Held for 10 s: no decisions.
        var t = 0.25
        while t < 10 {
            #expect(ramp.evaluate(now: t, received: Int64(t * 1_000_000), allFlowing: true) == nil)
            t += 0.25
        }
    }
}
