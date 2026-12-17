@testable import AgentBridgeAppleCore
import Foundation
import Testing

// Case for case with tests/AgentBridge.App.Tests/GroupEdgeMoveTests.cs, GroupTests.cs (retention),
// GroupHeaderTests.cs and GroupFilterTests.cs (sections), as far as the A2b core goes.

/// Rows newest first, so a new order lists them as given. asks: the ids with a question.
private func list(_ ids: [String], asks: Set<String> = [], machine: String = "local") -> [SessionOrderEntry] {
    ids.enumerated().map { index, id in
        var fields: [String: JSONValue] = [
            "id": .string(id), "updatedAt": .string(String(format: "2026-11-01T12:%02d:00.000Z", 50 - index % 50)),
        ]
        if asks.contains(id) {
            fields["question"] = .object(["prompt": .string("Go?")])
        }
        return SessionOrderEntry(machine: machine, session: BridgeSession(json: .object(fields))!)
    }
}

private func key(_ id: String) -> String {
    SessionOrder.key(machine: "local", session: id)
}

private final class EdgeStore: SessionOrderStorage {
    var values: [String: String] = [:]
    var kept: String? { values[SessionOrder.storageKey] }
    func load(_ key: String) throws -> String? { values[key] }
    func save(_ value: String, forKey key: String) throws { values[key] = value }
}

/// Whole milliseconds, the grain of the listing stamps; Windows' one tick past is one millisecond.
private final class TestClock {
    var ms: Int64 = 1_794_000_000_000
    func advance(hours: Int64 = 0, days: Int64 = 0, ms more: Int64 = 0) {
        ms += (days * 24 + hours) * 3_600_000 + more
    }

    func make(_ store: EdgeStore) -> SessionOrder {
        SessionOrder(storage: store) { Date(timeIntervalSince1970: Double(self.ms) / 1000) }
    }
}

// MARK: - Alt+Up/Down across group edges

private let edgeRows = list(["a", "b", "c", "d", "e"])

/// A = {a, b}, B = {c, d}, Sessions = {e}, in that order on screen.
private func seed(_ store: EdgeStore? = nil) throws -> (order: SessionOrder, a: String, b: String) {
    let order = SessionOrder(storage: store)
    _ = order.arrange(edgeRows)
    let (a, b) = try (order.createGroup("A"), order.createGroup("B"))
    for id in ["e", "d", "c", "b", "a"] {
        try order.setGroup(key(id), "ab".contains(id) ? a : "cd".contains(id) ? b : nil)
    }
    return (order, a, b)
}

private func screen(_ order: SessionOrder) -> String {
    let rows = order.arrange(edgeRows).sessions
    let sections: [String?] = order.groups.map(\.id) + [nil]
    return sections.map { id in rows.filter { order.groupOf($0.key) == id }.map(\.session.id).joined() }
        .joined(separator: " | ")
}

@Test func downFromTheLastRowOfAGroupEntersTheNextGroupAtItsTop() throws {
    let (order, _, b) = try seed()
    #expect(screen(order) == "ab | cd | e")
    #expect(order.move(key("b"), by: 1))
    #expect(screen(order) == "a | bcd | e")
    #expect(order.groupOf(key("b")) == b)
}

@Test func upFromTheFirstRowOfAGroupEntersThePreviousGroupAtItsFoot() throws {
    let (order, a, _) = try seed()
    #expect(order.move(key("c"), by: -1))
    #expect(screen(order) == "abc | d | e")
    #expect(order.groupOf(key("c")) == a)
}

@Test func downFromTheLastGroupLeavesItForSessionsAndUpFromSessionsEntersTheLastGroup() throws {
    let (order, _, b) = try seed()
    #expect(order.move(key("d"), by: 1))
    #expect(order.groupOf(key("d")) == nil)
    #expect(screen(order) == "ab | c | de")
    #expect(order.move(key("d"), by: -1))
    #expect(screen(order) == "ab | cd | e")
    #expect(order.groupOf(key("d")) == b)
    #expect(order.move(key("e"), by: -1))
    #expect(screen(order) == "ab | cde | ")
}

@Test func aRowEntersAnEmptyGroupAndLeavesItAgain() throws {
    let (order, _, _) = try seed()
    let empty = try order.createGroup("C")
    #expect(order.move(key("e"), by: -1))
    #expect(order.groupOf(key("e")) == empty)
    #expect(screen(order) == "ab | cd | e | ")
    #expect(order.move(key("e"), by: 1))
    #expect(order.groupOf(key("e")) == nil)
}

@Test(arguments: [false, true])
func aCollapsedGroupIsSkippedInBothDirections(reload: Bool) throws {
    let store = EdgeStore()
    let (seeded, a, b) = try seed(store)
    var order = seeded
    let c = try order.createGroup("C")
    try order.setGroup(key("e"), c)
    try order.setGroupCollapsed(b, true)
    if reload {
        order = SessionOrder(storage: store)
    }
    #expect(screen(order) == "ab | cd | e | ")
    #expect(order.move(key("b"), by: 1))
    #expect(order.groupOf(key("b")) == c)
    #expect(screen(order) == "a | cd | be | ")
    #expect(order.move(key("b"), by: -1))
    #expect(order.groupOf(key("b")) == a)
}

@Test func collapsedGroupsBeyondTheLastOpenOneArePassedToSessions() throws {
    let (order, _, b) = try seed()
    try order.setGroupCollapsed(b, true)
    #expect(order.move(key("b"), by: 1))
    #expect(order.groupOf(key("b")) == nil)
}

@Test func pinnedIsAWallBothWays() throws {
    let (order, a, _) = try seed()
    order.setPinned(key("a"), true)
    _ = order.arrange(edgeRows)
    #expect(!order.canMove(key("a"), by: 1) && !order.move(key("a"), by: 1))
    #expect(order.isPinned(key("a")))
    #expect(!order.canMove(key("b"), by: -1) && !order.move(key("b"), by: -1))
    #expect(order.groupOf(key("b")) == a && !order.isPinned(key("b")))
}

@Test func pinnedIsAWallWithNoGroupsAtAll() {
    let order = SessionOrder()
    _ = order.arrange(edgeRows)
    order.setPinned(key("a"), true)
    _ = order.arrange(edgeRows)
    #expect(!order.move(key("a"), by: 1) && !order.move(key("b"), by: -1))
    #expect(order.isPinned(key("a")))
}

@Test func theVeryFirstAndLastRowsCannotMoveFurther() throws {
    let (order, _, _) = try seed()
    #expect(!order.canMove(key("a"), by: -1) && !order.canMove(key("e"), by: 1))
    #expect(!order.move(key("a"), by: -1) && !order.move(key("e"), by: 1))
    #expect(order.canMove(key("b"), by: 1) && order.canMove(key("e"), by: -1))
    #expect(screen(order) == "ab | cd | e")
}

@Test func aMoveAcrossAnEdgeSurvivesARestart() throws {
    let store = EdgeStore()
    let (order, _, b) = try seed(store)
    #expect(order.move(key("b"), by: 1))
    let again = SessionOrder(storage: store)
    #expect(again.groupOf(key("b")) == b)
    #expect(screen(again) == "a | bcd | e")
}

// MARK: - A drag joins the target's group (PWA #8268, pwa/test/unit/session-groups.test.mjs)

private let dragRows = list(["a", "b", "c", "d", "e", "f"])

/// The PWA's edgeFixture: First = {a, b} with d pinned in it, Second = {c}, Sessions = {e, f}.
private func dragSeed(_ store: EdgeStore) throws -> (order: SessionOrder, first: String, second: String) {
    let order = SessionOrder(storage: store)
    _ = order.arrange(dragRows)
    let (first, second) = try (order.createGroup("First"), order.createGroup("Second"))
    for (id, group) in [("b", first), ("a", first), ("c", second), ("d", first)] {
        try order.setGroup(key(id), group)
    }
    order.setPinned(key("d"), true)
    _ = order.arrange(dragRows)
    return (order, first, second)
}

private func dragView(_ order: SessionOrder) -> (pinned: [String], groups: [[String]], sessions: [String]) {
    let arranged = order.arrange(dragRows)
    let ids = { (rows: [SessionOrderEntry], id: String?) -> [String] in
        rows.filter { order.groupOf($0.key) == id }.map(\.session.id)
    }
    return (arranged.pinned.map(\.session.id), order.groups.map { ids(arranged.sessions, $0.id) }, ids(arranged.sessions, nil))
}

@Test func aDragBesideAnUnpinnedRowJoinsItsGroupAndBesideAPinnedOneKeepsIt() throws {
    let store = EdgeStore()
    let (order, first, second) = try dragSeed(store)
    #expect(dragView(order).groups == [["a", "b"], ["c"]] && dragView(order).sessions == ["e", "f"])
    #expect(order.place(key("e"), near: key("c")))
    #expect(order.groupOf(key("e")) == second)
    #expect(order.place(key("a"), near: key("f"), after: true))
    #expect(order.groupOf(key("a")) == nil)
    let again = dragView(SessionOrder(storage: store))
    #expect(again.pinned == ["d"] && again.groups == [["b"], ["e", "c"]] && again.sessions == ["f", "a"])
    #expect(order.place(key("b"), near: key("c"), after: true, join: false))
    #expect(order.groupOf(key("b")) == first)
    #expect(order.place(key("d"), near: key("c")))
    #expect(order.groupOf(key("d")) == second && !order.isPinned(key("d")))
    #expect(order.place(key("c"), near: key("d")))
    #expect(order.groupOf(key("c")) == second)
}

@Test func aRowDraggedAmongThePinnedOnesIsPinnedAndKeepsItsGroup() throws {
    let (order, first, second) = try dragSeed(EdgeStore())
    #expect(order.place(key("c"), near: key("d")))
    #expect(order.isPinned(key("c")) && order.groupOf(key("c")) == second)
    #expect(order.place(key("a"), near: key("d"), after: true))
    #expect(order.isPinned(key("a")) && order.groupOf(key("a")) == first)
    #expect(dragView(order).pinned == ["c", "d", "a"])
}

// MARK: - 30-day retention

@Test func membershipExpiresOnlyAfter30DaysUnlistedEvenAfterOrderPruning() throws {
    let (store, clock) = (EdgeStore(), TestClock())
    var order = clock.make(store)
    let id = try order.createGroup("Work")
    _ = order.arrange(list(["a"]))
    try order.setGroup(key("a"), id)
    _ = order.arrange(list((0 ... 300).map { "row-\($0)" }))
    clock.advance(days: 30)
    _ = order.arrange([])
    #expect(order.groupOf(key("a")) == id)
    clock.advance(ms: 1)
    order = clock.make(store)
    _ = order.arrange([])
    #expect(clock.make(store).groupOf(key("a")) == nil)
    #expect(order.groups.count == 1)
}

@Test func liveMembersKeepTheirGroupAndRefreshRetentionAfter30Days() throws {
    let (store, clock) = (EdgeStore(), TestClock())
    var order = clock.make(store)
    let id = try order.createGroup("Work")
    try order.setGroup(key("a"), id)
    clock.advance(days: 31)
    _ = order.arrange(list(["a"]))
    #expect(order.groupOf(key("a")) == id)
    clock.advance(days: 29)
    order = clock.make(store)
    _ = order.arrange([])
    #expect(order.groupOf(key("a")) == id)
}

@Test(arguments: [false, true])
func incompleteSnapshotsDoNotExpireMembersThatHaveNotArrivedYet(reload: Bool) throws {
    let (store, clock) = (EdgeStore(), TestClock())
    var order = clock.make(store)
    let id = try order.createGroup("Work")
    let remote = SessionOrder.key(machine: "remote", session: "a")
    try order.setGroup(key("a"), id)
    try order.setGroup(remote, id)
    clock.advance(days: 31)
    if reload {
        order = clock.make(store)
    }
    _ = order.arrange(list(["b"]), settled: { $0 == "remote" })
    #expect(order.groupOf(key("a")) == id)
    #expect(clock.make(store).groupOf(key("a")) == id)
    #expect(order.groupOf(remote) == nil)
    _ = order.arrange(list(["b"]))
    #expect(order.groupOf(key("a")) == nil)
    #expect(clock.make(store).groupOf(key("a")) == nil)
    #expect(order.groups.count == 1)
}

/// Windows also checks a seen turn rides the daily save; Apple has no seen turns yet.
@Test(arguments: [false, true])
func listingStampsThrottleSavesButKeepExactRetentionInMemoryAndAfterFlush(reload: Bool) throws {
    let (store, clock) = (EdgeStore(), TestClock())
    var order = clock.make(store)
    let id = try order.createGroup("Work")
    _ = order.arrange(list(["a"]))
    try order.setGroup(key("a"), id)
    var before = store.kept
    clock.advance(hours: 23)
    _ = order.arrange(list(["a"]))
    #expect(store.kept == before)
    clock.advance(hours: 2)
    _ = order.arrange(list(["a"]))
    #expect(store.kept != before)
    before = store.kept
    clock.advance(hours: 23)
    _ = order.arrange(list(["a"]))
    #expect(store.kept == before)
    if reload {
        order.flush()
        order = clock.make(store)
    }
    clock.advance(hours: 2, days: 29)
    _ = order.arrange([])
    #expect(order.groupOf(key("a")) == id)
    clock.advance(hours: 22, ms: 1)
    _ = order.arrange([])
    #expect(order.groupOf(key("a")) == nil)
}

// MARK: - Sections

private func names(_ sections: SessionSections) -> [String] {
    sections.pinned.map(\.session.id) + sections.groups.flatMap { $0.rows.map(\.session.id) }
        + sections.sessions.map(\.session.id)
}

@Test func aGroupsMembersSitBetweenPinnedAndSessions() throws {
    let order = SessionOrder()
    let rows = list(["a", "b", "c", "d"])
    _ = order.arrange(rows)
    #expect(!order.sections(order.arrange(rows)).headed)
    let work = try order.createGroup("Work")
    try order.setGroup(key("c"), work)
    try order.setGroup(key("b"), work)
    order.setPinned(key("d"), true)
    let sections = order.sections(order.arrange(rows))
    #expect(names(sections) == ["d", "b", "c", "a"] && sections.headed)
    let group = try #require(sections.groups.first)
    #expect((group.group.id, group.group.name, group.count, group.needs, group.expanded) == (work, "Work", 2, 0, true))
}

@Test func collapsingHidesTheMembersButKeepsTheOnesThatNeedYouAndSaysHowMany() throws {
    let order = SessionOrder()
    let rows = list(["a", "b", "c"], asks: ["c"])
    _ = order.arrange(rows)
    let work = try order.createGroup("Work")
    try order.setGroup(key("b"), work)
    try order.setGroup(key("c"), work)
    try order.setGroupCollapsed(work, true)
    var sections = order.sections(order.arrange(rows))
    #expect(names(sections) == ["c", "a"])
    let group = try #require(sections.groups.first)
    #expect((group.expanded, group.count, group.needs) == (false, 2, 1))
    try order.setGroupCollapsed(work, false)
    sections = order.sections(order.arrange(rows))
    #expect(names(sections) == ["c", "b", "a"])
}

@Test func anEmptyGroupReadsNoneAndTheOpenSessionIsNeverFoldedAway() throws {
    let order = SessionOrder()
    let rows = list(["a", "b"])
    _ = order.arrange(rows)
    let work = try order.createGroup("Work")
    try order.createGroup("Empty")
    try order.setGroup(key("b"), work)
    try order.setGroupCollapsed(work, true)
    let arranged = order.arrange(rows)
    let sections = order.sections(arranged)
    #expect(names(sections) == ["a"])
    #expect(sections.groups.map(\.group.name) == ["Work", "Empty"] && sections.groups.map(\.count) == [1, 0])
    #expect(names(order.sections(arranged, open: key("b"))) == ["b", "a"])
    #expect(names(order.sections(arranged, open: key("a"))) == ["a"])
}

@Test func needsYouShowsOnlyGroupsWithAWaitingRowOpenAndLeavesTheirCollapse() throws {
    let order = SessionOrder()
    let rows = list(["a", "b", "c"], asks: ["a"])
    _ = order.arrange(rows)
    let work = try order.createGroup("Work")
    let home = try order.createGroup("Home")
    try order.setGroup(key("a"), work)
    try order.setGroup(key("b"), home)
    try order.setGroupCollapsed(work, true)
    let arranged = order.arrange(rows)
    let filtered = order.sections(arranged) { $0.session.question != nil }
    #expect(names(filtered) == ["a"] && filtered.groups.map(\.group.name) == ["Work"])
    #expect((filtered.groups[0].expanded, filtered.groups[0].count) == (true, 1))
    #expect(order.isGroupCollapsed(work))
    let all = order.sections(arranged)
    #expect(names(all) == ["a", "b", "c"] && all.groups.map(\.expanded) == [false, true])
}
