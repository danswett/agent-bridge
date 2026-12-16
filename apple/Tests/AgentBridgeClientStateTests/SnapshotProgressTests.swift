@testable import AgentBridgeClientState
import Foundation
import Testing

@Test func snapshotProgressExtendsTheWaitOnlyForNewSessions() {
    let start = ContinuousClock.now
    var progress = SnapshotProgress(start: start, expected: 10)
    #expect(progress.deadline == start + .seconds(15))
    progress.received(1, at: start + .seconds(14))
    #expect(progress.deadline == start + .seconds(29))
    #expect(progress.status == "Loading sessions · 1 of 10")
    progress.received(1, at: start + .seconds(27))
    #expect(progress.deadline == start + .seconds(29))
    for count in 2 ... 6 {
        progress.received(count, at: start + .seconds(count * 14))
    }
    #expect(progress.deadline == start + .seconds(99))
}

@Test func snapshotProgressOmitsInvalidOrOutdatedTotals() {
    for expected: Int? in [nil, -1, 0, 1] {
        var progress = SnapshotProgress(start: .now, expected: expected)
        progress.received(2, at: .now)
        #expect(progress.status == "Loading sessions…")
    }
}
