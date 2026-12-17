@testable import AgentBridgeAppleCore
import Foundation
import Testing

// Case for case with tests/AgentBridge.App.Tests/OrderTests.cs and pwa/test/unit/session-order.test.mjs.

private func entry(_ id: String, _ minute: Int, _ machine: String = "local", _ extra: [String: JSONValue] = [:]) -> SessionOrderEntry {
    let fields: [String: JSONValue] = ["id": .string(id), "updatedAt": .string(String(format: "2026-11-01T12:%02d:00.000Z", minute))]
    return SessionOrderEntry(machine: machine, session: BridgeSession(json: .object(fields.merging(extra) { $1 }))!)
}

private func ids(_ list: [SessionOrderEntry]) -> [String] {
    list.map(\.session.id)
}

private func key(_ id: String, _ machine: String = "local") -> String {
    SessionOrder.key(machine: machine, session: id)
}

@Test func upsertsNeverReorderRowsInYourOrderAsThreeSessionsUpdateInTurn() {
    let order = SessionOrder()
    var list = [entry("a", 3), entry("b", 2), entry("c", 1)]
    #expect(ids(order.arrange(list).sessions) == ["a", "b", "c"])
    for (id, minute) in [("c", 10), ("b", 11), ("a", 12), ("c", 13)] {
        list = list.map { $0.session.id == id ? entry(id, minute) : $0 }
        #expect(ids(order.arrange(list).sessions) == ["a", "b", "c"])
    }
}

@Test func aNewSessionLandsAtTheTopOnceAndThenStaysWhereItIsPut() {
    let order = SessionOrder()
    var list = [entry("a", 3), entry("b", 2)]
    _ = order.arrange(list)
    list.append(entry("new", 1))
    #expect(ids(order.arrange(list).sessions) == ["new", "a", "b"])
    list[1] = entry("b", 20)
    #expect(ids(order.arrange(list).sessions) == ["new", "a", "b"])
    #expect(order.move(key("new"), by: 1))
    list[2] = entry("new", 30)
    #expect(ids(order.arrange(list).sessions) == ["a", "new", "b"])
}

@Test func sessionsArrivingTogetherForTheFirstTimeArePlacedNewestFirst() {
    let order = SessionOrder()
    #expect(ids(order.arrange([entry("old", 1), entry("newest", 9), entry("mid", 5)]).sessions) == ["newest", "mid", "old"])
}

@Test func aMachinesListDrawnAsItArrivesIsPlacedNewestFirstOnceTheMachineHasSentItAll() {
    let order = SessionOrder()
    var settled = false
    var list: [SessionOrderEntry] = []
    for next in [entry("old", 1), entry("mid", 5), entry("newest", 9)] {
        list.append(next)
        #expect(ids(order.arrange(list, settled: { _ in settled }).sessions) == ids(list.reversed()))
    }
    settled = true
    #expect(ids(order.arrange(list, settled: { _ in settled }).sessions) == ["newest", "mid", "old"])
    list[0] = entry("old", 20)
    #expect(ids(order.arrange(list, settled: { _ in settled }).sessions) == ["newest", "mid", "old"])
}

@Test func aRowItsMachineHasNotFinishedSendingCanNeitherMoveNorBePassedUntilItHasAPlace() {
    let order = SessionOrder()
    _ = order.arrange([entry("saved", 1)])
    var settled = false
    let list = [entry("a", 9, "m2"), entry("b", 8, "m2"), entry("saved", 1)]
    #expect(ids(order.arrange(list, settled: { $0 != "m2" || settled }).sessions) == ["a", "b", "saved"])
    #expect(!order.canMove(key("a", "m2"), by: 1))
    #expect(!order.move(key("b", "m2"), by: -1))
    #expect(!order.canMove(key("saved"), by: -1))
    #expect(!order.place(key("saved"), near: key("a", "m2")))
    settled = true
    _ = order.arrange(list, settled: { $0 != "m2" || settled })
    #expect(order.move(key("b", "m2"), by: -1))
    #expect(ids(order.arrange(list, settled: { $0 != "m2" || settled }).sessions) == ["b", "a", "saved"])
}

@Test func aRowCannotMovePastTheEndOfItsGroupAndMovesOnlyAmongRowsOnScreen() {
    let order = SessionOrder()
    _ = order.arrange([entry("a", 3), entry("b", 2, "m2"), entry("c", 1)])
    #expect(!order.canMove(key("a"), by: -1))
    #expect(!order.move(key("a"), by: -1))
    // m2 goes from view: c moves past a in one step, and b keeps its place among them.
    _ = order.arrange([entry("a", 3), entry("c", 1)])
    #expect(order.move(key("c"), by: -1))
    #expect(ids(order.arrange([entry("a", 3), entry("b", 2, "m2"), entry("c", 1)]).sessions) == ["c", "a", "b"])
}

@Test func pinnedRowsSitAboveTheRestAndAnUnpinnedRowGoesBackToTheTopOfTheRest() {
    let order = SessionOrder()
    let list = [entry("a", 3), entry("b", 2), entry("c", 1)]
    _ = order.arrange(list)
    order.setPinned(key("c"), true)
    order.setPinned(key("b"), true)
    var shown = order.arrange(list)
    #expect(ids(shown.pinned) == ["c", "b"])
    #expect(ids(shown.sessions) == ["a"])
    #expect(order.isPinned(key("c")))
    // Moves stay within a group.
    #expect(!order.canMove(key("b"), by: 1))
    #expect(order.move(key("b"), by: -1))
    #expect(ids(order.arrange(list).pinned) == ["b", "c"])
    order.setPinned(key("c"), false)
    shown = order.arrange(list)
    #expect(ids(shown.pinned) == ["b"])
    #expect(ids(shown.sessions) == ["c", "a"])
}

@Test func aRowDraggedAmongThePinnedOnesIsPinnedAndOneDraggedOutIsUnpinned() {
    let order = SessionOrder()
    let list = [entry("a", 3), entry("b", 2), entry("c", 1)]
    _ = order.arrange(list)
    order.setPinned(key("a"), true)
    _ = order.arrange(list)
    #expect(order.place(key("c"), near: key("a"), after: true))
    #expect(ids(order.arrange(list).pinned) == ["a", "c"])
    #expect(order.place(key("a"), near: key("b"), after: true))
    let shown = order.arrange(list)
    #expect(ids(shown.pinned) == ["c"])
    #expect(ids(shown.sessions) == ["b", "a"])
}

@Test func mostRecentAndMachineSortWithinEachGroupAndRowsMoveOnlyInYourOrder() {
    let order = SessionOrder()
    var list = [entry("a", 3, "m2"), entry("b", 2, "m1"), entry("c", 1, "m2")]
    _ = order.arrange(list)
    list[2] = entry("c", 9, "m2", ["status": .string("working")])
    order.sort = .recent
    #expect(ids(order.arrange(list).sessions) == ["c", "a", "b"])
    let names = ["m1": "alpha", "m2": "Beta"]
    order.sort = .machine
    #expect(ids(order.arrange(list, nameOf: { names[$0] }).sessions) == ["b", "a", "c"])
    order.setPinned(key("c", "m2"), true)
    let shown = order.arrange(list, nameOf: { names[$0] })
    #expect(ids(shown.pinned) == ["c"])
    #expect(ids(shown.sessions) == ["b", "a"])
    #expect(!order.canMove(key("a", "m2"), by: -1))
    #expect(!order.move(key("a", "m2"), by: -1))
}

@Test(arguments: [
    ("status", true), ("turn", true), ("finished", true), ("prompt", true), ("asked", true),
    ("output", false), ("title", false), ("model", false),
])
func mostRecentUsesTheSameMeaningfulEventsAsThePWA(change: String, moves: Bool) {
    let order = SessionOrder()
    order.sort = .recent
    let turn: [String: JSONValue] = ["turn": .string("t1"), "turnCount": .number(1)]
    let other = entry("b", 5)
    _ = order.arrange([entry("a", 0, "local", ["status": .string("working"), "activity": .object(turn)]), other])
    let changed: [String: JSONValue] = switch change {
    case "status": ["activity": .object(turn)]
    case "turn": ["status": .string("working"), "activity": .object(turn.merging(["turn": .string("t2")]) { $1 })]
    case "finished": ["status": .string("working"), "activity": .object(turn.merging(["turnCount": .number(2)]) { $1 })]
    case "prompt": ["status": .string("working"), "activity": .object(turn.merging(["userMessage": .string("go")]) { $1 })]
    case "asked": ["status": .string("working"), "activity": .object(turn), "question": .object(["id": .string("q")])]
    case "output": ["status": .string("working"), "activity": .object(turn.merging(["response": .string("tick")]) { $1 })]
    case "title": ["status": .string("working"), "activity": .object(turn), "title": .string("New title")]
    default: ["status": .string("working"), "activity": .object(turn), "model": .string("m2")]
    }
    #expect(ids(order.arrange([entry("a", 10, "local", changed), other]).sessions) == (moves ? ["a", "b"] : ["b", "a"]))
}

@Test func activityInASnapshotIsABaselineNotNews() {
    let order = SessionOrder()
    order.sort = .recent
    var list = [entry("a", 1), entry("b", 2)]
    _ = order.arrange(list)
    list[0] = entry("a", 10, "local", ["status": .string("working")])
    _ = order.arrange(list, settled: { _ in false })
    #expect(ids(order.arrange(list).sessions) == ["b", "a"])
}

@Test func aMachinesCompleteListForgetsRowsOfItsSessionsThatEndedUnseen() {
    let order = SessionOrder()
    _ = order.arrange([entry("a", 1), entry("b", 2), entry("x", 0, "m2")])
    order.synced(machine: "local", liveIDs: ["b"])
    // a was forgotten, so it comes back as new, at the top; the other machine's row is kept.
    #expect(ids(order.arrange([entry("a", 1), entry("b", 2), entry("x", 0, "m2")]).sessions) == ["a", "b", "x"])
}
