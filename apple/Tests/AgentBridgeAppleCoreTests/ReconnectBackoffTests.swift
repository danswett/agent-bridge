@testable import AgentBridgeAppleCore
import Testing

// The wait before an Apple client tries again (#622), the same full-jitter policy as the host,
// Windows app and PWA (#578): a uniform wait up to min(cap, 1 s * 2^n), a restarting relay included.

private func pinned(_ r: Double, cap: Duration = ReconnectBackoff.relayCap) -> ReconnectBackoff {
    ReconnectBackoff(cap: cap) { r }
}

private func schedule(_ backoff: inout ReconnectBackoff, _ count: Int) -> [Duration] {
    (0 ..< count).map { _ in backoff.next() }
}

private func seconds(_ duration: Duration) -> Double {
    Double(duration.components.seconds) + Double(duration.components.attoseconds) / 1e18
}

@Test func theLongestWaitsDoubleFromOneSecondAndStopAtTheCap() {
    var relay = pinned(0.999_999_999)
    let relayWaits = schedule(&relay, 8).map { seconds($0).rounded() }
    #expect(relayWaits == [1, 2, 4, 8, 16, 30, 30, 30])
    var host = pinned(0.999_999_999, cap: ReconnectBackoff.hostCap)
    let hostWaits = schedule(&host, 6).map { seconds($0).rounded() }
    #expect(hostWaits == [1, 2, 4, 8, 15, 15])
}

@Test func aWaitIsDrawnFromZeroUpToItsCeilingNotFixedAtIt() {
    var zero = pinned(0)
    let zeroWaits = schedule(&zero, 8)
    #expect(zeroWaits.allSatisfy { $0 == .zero })
    var half = pinned(0.5)
    let halfWaits = schedule(&half, 6).map(seconds)
    #expect(halfWaits == [0.5, 1, 2, 4, 8, 15])
}

@Test func twoClientsWithTheirOwnRandomDrawsDoNotRetryAtTheSameMarks() {
    var a = ReconnectBackoff()
    var b = ReconnectBackoff()
    let first = schedule(&a, 8)
    let second = schedule(&b, 8)
    #expect(first != second)
}

@Test func aRandomSourceOutsideZeroToOneNeverStretchesOrReversesAWait() {
    for r in [1.5, 1, -1, .nan, .infinity] {
        var backoff = pinned(r)
        let wait = backoff.next()
        #expect(wait == .zero)
    }
}

@Test func onlyASuccessfulConnectionStartsTheScheduleAgain() {
    var backoff = pinned(0.5)
    _ = schedule(&backoff, 4)
    #expect(backoff.attempt == 4)
    backoff.reset()
    #expect(backoff.attempt == 0)
    let wait = backoff.next()
    #expect(wait == .milliseconds(500))
}

@Test func manyAttemptsStayAtTheCapWithoutOverflowing() {
    var backoff = pinned(0.999_999_999)
    _ = schedule(&backoff, 200)
    let wait = backoff.next()
    #expect(wait > .seconds(29) && wait <= ReconnectBackoff.relayCap)
}
