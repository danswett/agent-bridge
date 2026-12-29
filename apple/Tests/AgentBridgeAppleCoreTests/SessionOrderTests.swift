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

private struct Blocked: Error {}

/// Storage in memory, as the PWA's tests fake localStorage; it can be made to fail either way.
private final class MemoryStore: SessionOrderStorage {
    var values: [String: String] = [:]
    var readFails = false
    var writeFails = false

    var kept: String? {
        values[SessionOrder.storageKey]
    }

    func load(_ key: String) throws -> String? {
        if readFails { throw Blocked() }
        return values[key]
    }

    func save(_ value: String, forKey key: String) throws {
        if writeFails { throw Blocked() }
        values[key] = value
    }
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
    let store = MemoryStore()
    let order = SessionOrder(storage: store)
    let list = [entry("a", 3), entry("b", 2), entry("c", 1)]
    _ = order.arrange(list)
    order.setPinned(key("c"), true)
    order.setPinned(key("b"), true)
    var shown = order.arrange(list)
    #expect(ids(shown.pinned) == ["c", "b"])
    #expect(ids(shown.sessions) == ["a"])
    #expect(order.isPinned(key("c")))
    // A pin survives a restart.
    #expect(ids(SessionOrder(storage: store).arrange(list).pinned) == ["c", "b"])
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

@Test func movesPinsAndTheSortSurviveARestartOfTheApp() {
    let store = MemoryStore()
    let list = [entry("a", 3), entry("b", 2), entry("c", 1)]
    let order = SessionOrder(storage: store)
    _ = order.arrange(list)
    #expect(order.move(key("a"), by: 1))
    #expect(order.place(key("c"), near: key("b")))
    order.setPinned(key("b"), true)
    order.sort = .machine
    let again = SessionOrder(storage: store)
    #expect(again.sort == .machine)
    again.sort = .yours
    let shown = again.arrange(list)
    #expect(ids(shown.pinned) == ["b"])
    #expect(ids(shown.sessions) == ["c", "a"])
}

@Test func movesPersistAcrossAReload() {
    let store = MemoryStore()
    let list = [entry("a", 3), entry("b", 2), entry("c", 1)]
    let order = SessionOrder(storage: store)
    _ = order.arrange(list)
    #expect(order.move(key("a"), by: 1))
    #expect(order.place(key("c"), near: key("b")))
    #expect(ids(order.arrange(list).sessions) == ["c", "b", "a"])
    #expect(ids(SessionOrder(storage: store).arrange(list).sessions) == ["c", "b", "a"])
}

@Test func storageThatCannotBeReadListsSessionsMostRecentFirst() {
    let store = MemoryStore()
    store.readFails = true
    store.writeFails = true
    let order = SessionOrder(storage: store)
    #expect(!order.usable)
    #expect(order.failure == .loadFailed)
    #expect(order.sort == .recent)
    #expect(ids(order.arrange([entry("a", 1), entry("b", 2)]).sessions) == ["b", "a"])
    let working = entry("a", 5, "local", ["status": .string("working")])
    #expect(ids(order.arrange([working, entry("b", 2)]).sessions) == ["a", "b"])
}

@Test func anOrderThatCannotBeSavedListsSessionsMostRecentFirst() {
    // Readable, but full: the first write fails, and the list stops pretending.
    let store = MemoryStore()
    store.writeFails = true
    let order = SessionOrder(storage: store)
    #expect(order.sort == .yours)
    #expect(ids(order.arrange([entry("a", 1), entry("b", 2)]).sessions) == ["b", "a"])
    #expect(!order.usable)
    #expect(order.failure == .saveFailed)
    #expect(order.sort == .recent)
    let working = entry("a", 5, "local", ["status": .string("working")])
    #expect(ids(order.arrange([working, entry("b", 2)]).sessions) == ["a", "b"])
}

@Test func aSaveThatWorksAgainKeepsTheOrderWithoutChoosingYourOrder() {
    let store = MemoryStore()
    store.writeFails = true
    let order = SessionOrder(storage: store)
    _ = order.arrange([entry("a", 1), entry("b", 2)])
    #expect(order.failure == .saveFailed)
    store.writeFails = false
    order.setPinned(key("a"), true)
    #expect(order.usable)
    #expect(order.sort == .recent)
    let again = SessionOrder(storage: store)
    #expect(again.isPinned(key("a")))
    #expect(again.sort == .recent)
}

/// Windows' third case, a flush of seen marks, waits for unread marks; a sort change stands in.
@Test(arguments: ["discover", "pin", "sort"])
func aFailedLoadNeverOverwritesTheSavedOrderOnceStorageRecovers(change: String) {
    let store = MemoryStore()
    let saved = SessionOrder(storage: store)
    _ = saved.arrange([entry("a", 2), entry("b", 1)])
    saved.setPinned(key("b"), true)
    saved.sort = .machine
    let original = store.kept
    store.readFails = true
    let order = SessionOrder(storage: store)
    #expect(!order.usable)
    _ = order.arrange([entry("a", 2)])
    store.readFails = false
    switch change {
    case "discover": _ = order.arrange([entry("a", 2), entry("new", 3)])
    case "pin": order.setPinned(key("new"), true)
    default: order.sort = .yours
    }
    #expect(store.kept == original)
    #expect(order.failure == .loadFailed)
    #expect(order.sort == .recent)
    let again = SessionOrder(storage: store)
    #expect(again.usable)
    #expect(again.isPinned(key("b")))
    #expect(again.sort == .machine)
}

@Test func aStoredRecordIsSanitisedAsItLoads() {
    let store = MemoryStore()
    store.values[SessionOrder.storageKey] = #"""
    {"sort":"sideways","pinned":["local\nb","local\nb",3,null],
     "order":["local\nb","local\nc",{"y":1},"local\nc","local\na"],"extra":true}
    """#
    let order = SessionOrder(storage: store)
    #expect(order.usable)
    #expect(order.sort == .yours)
    let shown = order.arrange([entry("a", 1), entry("b", 2), entry("c", 3)])
    #expect(ids(shown.pinned) == ["b"])
    #expect(ids(shown.sessions) == ["c", "a"])
    for broken in ["{not json", "[]", "null"] {
        store.values[SessionOrder.storageKey] = broken
        let fresh = SessionOrder(storage: store)
        #expect(fresh.usable)
        #expect(fresh.sort == .yours)
        #expect(ids(fresh.arrange([entry("a", 1), entry("b", 2)]).sessions) == ["b", "a"])
    }
}

// #10192: a roamed adoption whose time Int64 cannot hold must not trap at startup.
// NaN cannot be stored as JSON; the isFinite guard covers it alongside these.
@Test func aRoamedAdoptionWithAnUnusableTimeLoadsWithoutCrashing() {
    let store = MemoryStore()
    store.values[SessionOrder.storageKey] = #"""
    {"order":["local\na","local\nb","local\nc"],
     "adopted":{"local\na":{"role":"r","at":1e100},"local\nb":{"role":"r","at":-1e300},
                "local\nc":{"role":"r","at":5}}}
    """#
    let order = SessionOrder(storage: store)
    #expect(order.usable)
    #expect(ids(order.arrange([entry("a", 1), entry("b", 2), entry("c", 3)]).sessions) == ["a", "b", "c"])
}

@Test func aRecordWithFieldsItDoesNotKnowKeepsItsPinsAndOrderOnReload() {
    let store = MemoryStore()
    store.values[SessionOrder.storageKey] =
        #"{"pinned":["local\nb"],"order":["local\na"],"seen":{"local\na":"2026-11-01T12:01:00.000Z"}}"#
    let list = [entry("a", 2), entry("b", 1)]
    #expect(ids(SessionOrder(storage: store).arrange(list).pinned) == ["b"])
    #expect(ids(SessionOrder(storage: store).arrange(list).sessions) == ["a"])
}

@Test func aMachinesCompleteListForgetsEndedRowsInWhatIsKept() {
    let store = MemoryStore()
    let order = SessionOrder(storage: store)
    _ = order.arrange([entry("a", 3), entry("b", 2), entry("x", 1, "m2")])
    order.synced(machine: "local", liveIDs: ["b"])
    let kept = try? JSONSerialization.jsonObject(with: Data((store.kept ?? "").utf8)) as? [String: Any]
    #expect(kept?["order"] as? [String] == [key("b"), key("x", "m2")])
}

@Test func aShownRowKnowsItsPlaceAndNeighboursInItsGroup() throws {
    let order = SessionOrder()
    let list = [entry("a", 3), entry("b", 2), entry("c", 1)]
    _ = order.arrange(list)
    order.setPinned(key("c"), true)
    _ = order.arrange(list)
    #expect(order.position(key("b")) == SessionOrderPosition(group: .sessions, at: 2, of: 2))
    #expect(order.position(key("c")) == SessionOrderPosition(group: .pinned, at: 1, of: 1))
    #expect(order.position(key("gone")) == nil)
    let around = try #require(order.neighbours(key("a")))
    #expect(around.previous == nil)
    #expect(around.next == key("b"))
    let goneShown = order.neighbours(key("gone")) != nil
    #expect(!goneShown)
}

@Test func permuteReordersOnlyTheShownRowsAndKeepsHiddenSlots() {
    let order = SessionOrder()
    let all = [entry("a", 5), entry("b", 4), entry("c", 3), entry("d", 2)]
    _ = order.arrange(all)
    _ = order.arrange([all[0], all[2]])
    #expect(!order.permute([key("a"), key("b")], to: [key("b"), key("a")]))
    #expect(order.permute([key("a"), key("c")], to: [key("c"), key("a")]))
    #expect(ids(order.arrange(all).sessions) == ["c", "b", "a", "d"])
    order.sort = .recent
    #expect(!order.permute([key("a"), key("b")], to: [key("b"), key("a")]))
}
