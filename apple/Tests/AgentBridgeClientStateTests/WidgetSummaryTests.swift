@testable import AgentBridgeClientState
import Foundation
import Testing

@Test func widgetDestinationsOpenOnlyTheCorrespondingList() throws {
    let now = Date.now
    let snapshot = BridgeSnapshot(total: 5, waiting: 2, working: 3, updatedAt: now)
    #expect(try SessionDestination(url: #require(BridgeSnapshot.allSessionsURL)) == .all)
    #expect(try SessionDestination(url: #require(snapshot.waitingURL(at: now))) == .waiting)
    #expect(snapshot.waitingURL(at: snapshot.staleDate) == nil)
    #expect(snapshot.waitingURL(at: now.addingTimeInterval(-1)) == nil)
    #expect(BridgeSnapshot(total: 1, waiting: 0, working: 1, updatedAt: now).waitingURL(at: now) == nil)
}

@Test func widgetRejectsInconsistentCountsBeforeRenderingLinksOrTotals() {
    for (total, waiting, working) in [(2, 3, 0), (1, -1, 0), (0, 0, -1), (Int.max, 2, Int.max), (-1, 0, 1)] {
        let snapshot = BridgeSnapshot(total: total, waiting: waiting, working: working, updatedAt: .now)
        #expect(snapshot.current(at: .now) == nil)
        #expect(snapshot.waitingURL(at: .now) == nil)
    }
}

@Test func activitySummaryPrioritizesQuestionsThenWorkingSessionsBeforeIdleTotals() {
    let now = Date.now
    func reading(_ waiting: Int, _ working: Int) -> BridgeSnapshot.ActivitySummary? {
        BridgeSnapshot(total: 8, waiting: waiting, working: working, updatedAt: now).activitySummary(at: now)
    }
    #expect(reading(1, 2)?.label == "1 waiting")
    #expect(reading(0, 2)?.compact == "2")
    #expect(reading(0, 2)?.label == "2 working")
    #expect(reading(0, 0)?.label == "8 idle sessions")
}

@Test func activitySummaryKeepsFullAccessibleCountsAndDropsExpiredReadings() {
    let value = BridgeSnapshot(total: 130, waiting: 110, working: 1, updatedAt: .now)
    #expect(value.activitySummary(at: value.updatedAt)?.compact == "99+")
    #expect(value.activitySummary(at: value.updatedAt)?.label == "110 waiting")
    #expect(value.activitySummary(at: value.staleDate) == nil)
}
