@testable import AgentBridgeAppleCore
import Foundation
import Testing

// Role continuity (#4977 R9, role-ids.md): a successor holding its predecessor's role takes its place, pin and group.
// Case for case with pwa/test/unit/role-order.test.mjs (R9b, #8188) and tests/AgentBridge.App.Tests/RoleOrderTests.cs
// (R9c, #8190). The PWA's pin listener has no counterpart here; an ended row is one no longer listed.

private let role = "0f1e2d3c-4b5a-4978-8a1b-2c3d4e5f6071"
private let pred = "11111111-1111-4111-8111-111111111111"
private let succ = "22222222-2222-4222-8222-222222222222"

private func row(_ id: String, _ second: Int, _ machine: String = "h1") -> SessionOrderEntry {
    let at = String(format: "2026-12-16T12:00:%02d.000Z", second)
    let fields: [String: JSONValue] = ["id": .string(id), "title": .string(id), "updatedAt": .string(at)]
    return SessionOrderEntry(machine: machine, session: BridgeSession(json: .object(fields))!)
}

private func ids(_ list: [SessionOrderEntry]) -> [String] {
    list.map(\.session.id)
}

private func key(_ id: String, _ machine: String = "h1") -> String {
    SessionOrder.key(machine: machine, session: id)
}

private func seat(_ holder: String, _ roleID: String = role) -> JSONValue {
    let binding: JSONValue = .object([
        "state": .string("active"), "holderSessionId": .string(holder), "activationId": .string("x"),
        "expiresAt": .string("2026-12-16T12:00:59.000Z"),
    ])
    return .object([
        "roleId": .string(roleID), "roleClass": .string("builder"), "state": .string("open"),
        "holderEpoch": .number(1), "binding": binding,
    ])
}

private func holding(_ holder: String) -> [String: String] {
    RoleSeats.holders(seats: .array([seat(holder)]))
}

private final class RoleStore: SessionOrderStorage {
    var values: [String: String] = [:]

    func load(_ key: String) -> String? {
        values[key]
    }

    func save(_ value: String, forKey key: String) {
        values[key] = value
    }
}

@Test func holdersKeepOnlyActiveWellFormedSeatsAndNoneForASessionSaidToHoldTwoRoles() {
    let held = RoleSeats.holders(seats: .array([
        seat(pred.uppercased()),
        .object(["roleId": .string("33333333-3333-4333-8333-333333333333"),
                 "binding": .object(["state": .string("noHolder")])]),
        .object(["roleId": .string("not-a-uuid"),
                 "binding": .object(["state": .string("active"), "holderSessionId": .string(succ)])]),
        seat(succ, "44444444-4444-4444-8444-444444444444"),
        seat(succ, "55555555-5555-4555-8555-555555555555"),
        .null,
    ]))
    #expect(held == [pred: role])
    #expect(RoleSeats.holders(seats: nil).isEmpty)
}

@Test func theSeatReadIsAskedOnlyOfARelayOfferingItAndARefusalChangesNothing() {
    #expect(RoleSeats.offered(ready: .object(["capabilities": .array([.string("roleSeatsV1")])])))
    #expect(!RoleSeats.offered(ready: .object(["capabilities": .array([.string("roleSendV1")])])))
    #expect(RoleSeats.readMessage(id: 7) == .object(["t": .string("seat-read"), "id": .number(7)]))
    let reply: JSONValue = .object(["t": .string("seat-result"), "id": .number(7), "error": .null,
                                    "seats": .array([seat(pred)])])
    #expect(RoleSeats.holders(result: reply) == [pred: role])
    #expect(RoleSeats.holders(result: .object(["t": .string("seat-result"), "error": .string("busy")])) == nil)
    #expect(RoleSeats.holders(result: .object(["t": .string("seat-result"), "error": .null])) == [:])
}

@Test func aSuccessorHoldingTheSameRoleTakesItsPredecessorsPlacePinAndGroup() throws {
    let order = SessionOrder(storage: RoleStore())
    let (a, b) = (row("a", 3), row("b", 2))
    _ = order.arrange([a, row(pred, 1), b])
    #expect(ids(order.arrange([a, row(pred, 1), b]).sessions) == ["a", "b", pred])
    order.place(key(pred), near: key("b"))
    let group = try order.createGroup("Builders")
    try order.setGroup(key(pred), group)
    order.setPinned(key(pred), true)
    order.setHolders(holding(pred))
    #expect(ids(order.arrange([a, row(pred, 1), b]).pinned) == [pred])

    // The predecessor ends; its successor, on another machine, holds the role now.
    order.setHolders(holding(succ))
    #expect(ids(order.arrange([a, row(succ, 9, "h2"), b]).pinned) == [succ])
    #expect(order.isPinned(key(succ, "h2")))
    #expect(order.groupOf(key(succ, "h2")) == group)
    #expect(order.pinnedKeys == [key(succ, "h2")])
}

@Test func aRolesPinIsToldToNoMachineWhileNobodyHoldingItIsShown() {
    let order = SessionOrder(storage: RoleStore())
    order.setHolders(holding(pred))
    _ = order.arrange([row(pred, 1)])
    order.setPinned(key(pred), true)
    #expect(order.pinnedKeys == [key(pred)])
    _ = order.arrange([])
    #expect(order.pinnedKeys == [])
}

/// Not in the PWA's file: pwa/js/session-order.js #rememberGroups forgets a role's membership by age alone.
@Test func aRolesGroupLapsesAfterThirtyDaysUnlistedThoughNoMachineHasSentItsWholeList() throws {
    final class Clock { var date = Date(timeIntervalSince1970: 1_797_000_000) }
    let clock = Clock()
    let order = SessionOrder(storage: RoleStore(), now: { clock.date })
    _ = order.arrange([row(pred, 1), row("b", 2, "h2")])
    let group = try order.createGroup("Builders")
    try order.setGroup(key(pred), group)
    try order.setGroup(key("b", "h2"), group)
    order.setHolders(holding(pred))
    _ = order.arrange([row(pred, 1), row("b", 2, "h2")])
    #expect(order.groupOf(RoleSeats.roleKey(role)) == group)
    clock.date += 31 * 86400
    _ = order.arrange([row("a", 3)], settled: { (_: String) -> Bool in false })
    #expect(order.groupOf(RoleSeats.roleKey(role)) == nil)
    #expect(order.groupOf(key("b", "h2")) == group)
}

@Test func thePlaceARoleKeepsIsTheOneMovedToWhileItWasHeld() {
    let order = SessionOrder(storage: RoleStore())
    order.setHolders(holding(pred))
    let list = [row("a", 3), row(pred, 2), row("b", 1)]
    _ = order.arrange(list)
    order.move(key(pred), by: 1)
    #expect(ids(order.arrange(list).sessions) == ["a", "b", pred])
    order.setHolders(holding(succ))
    #expect(ids(order.arrange([row("a", 3), row("b", 1), row(succ, 9)]).sessions) == ["a", "b", succ])
}

@Test func aRoleThatAlreadyHasARowKeepsItAndTheHoldersOwnRowAndGroupGo() throws {
    let store = RoleStore()
    let order = SessionOrder(storage: store)
    order.setHolders(holding(pred))
    _ = order.arrange([row("a", 3), row(pred, 1)])
    order.setHolders([:])
    let list = [row("a", 3), row(succ, 9)]
    #expect(ids(order.arrange(list).sessions) == [succ, "a"])
    try order.setGroup(key(succ), order.createGroup("Elsewhere"))
    order.setHolders(holding(succ))
    #expect(ids(order.arrange(list).sessions) == ["a", succ])
    #expect(order.groupOf(key(succ)) == nil)
    let kept = try JSONDecoder().decode(JSONValue.self, from: Data((store.values[SessionOrder.storageKey] ?? "").utf8))
    #expect(kept["order"] == .array([.string(key("a")), .string(RoleSeats.roleKey(role))]))
}

// tests/AgentBridge.App.Tests/RoleOrderTests.cs (#8190), on one machine.

private let (sa, sb, sc, sd) = ("a", "b", "c", "d")

private func line(_ order: SessionOrder, _ list: [String]) {
    _ = order.arrange(list.enumerated().map { row($1, 50 - $0) })
    for index in 1 ..< list.count {
        #expect(order.place(key(list[index]), near: key(list[index - 1]), after: true))
    }
    #expect(ids(order.arrange(list.enumerated().map { row($1, 50 - $0) }).sessions) == list)
}

private func roles(_ holder: String) -> [String: String] {
    [holder: role]
}

@Test func aSuccessorTakesItsPredecessorsPlaceAndGroupAndTheRolesRowIsWhatIsKept() throws {
    let store = RoleStore()
    let order = SessionOrder(storage: store)
    order.setHolders(roles(sa))
    line(order, [sa, sb, sc])
    #expect(order.move(key(sa), by: 1))
    let id = try order.createGroup("Work")
    try order.setGroup(key(sa), id)
    #expect(ids(order.arrange([row(sa, 3), row(sb, 2), row(sc, 1)]).sessions) == [sa, sb, sc])

    #expect(order.setHolders(roles(sd)))
    #expect(!order.setHolders(roles(sd)))
    #expect(ids(order.arrange([row(sb, 2), row(sc, 1), row(sd, 9)]).sessions) == [sd, sb, sc])
    #expect(order.groupOf(key(sd)) == id)

    let again = SessionOrder(storage: store)
    again.setHolders(roles(sd))
    #expect(ids(again.arrange([row(sb, 2), row(sc, 1), row(sd, 9)]).sessions) == [sd, sb, sc])
    #expect(again.groupOf(key(sd)) == id)
}

@Test func aSuccessorKeepsItsPredecessorsPinAndMovesAsTheRole() {
    let order = SessionOrder()
    order.setHolders(roles(sa))
    let all = [row(sa, 3), row(sb, 2), row(sc, 1)]
    _ = order.arrange(all)
    order.setPinned(key(sa), true)
    order.setPinned(key(sb), true)
    _ = order.arrange(all)
    order.setHolders(roles(sd))
    let after = [row(sb, 2), row(sc, 1), row(sd, 9)]
    #expect(ids(order.arrange(after).pinned) == [sd, sb])
    #expect(order.isPinned(key(sd)))
    #expect(order.move(key(sd), by: 1))
    #expect(ids(order.arrange(after).pinned) == [sb, sd])
    order.setPinned(key(sd), false)
    #expect(ids(order.arrange(after).sessions) == [sd, sc])
}

@Test func aFirstHolderKeepsItsOwnRowAndALaterOneGivesItsOwnUp() throws {
    let order = SessionOrder()
    line(order, [sa, sb, sc])
    #expect(order.move(key(sa), by: 2))

    // First seen holding the role: its own row becomes the role's, where it was.
    order.setHolders(roles(sa))
    #expect(ids(order.arrange([row(sa, 3), row(sb, 2), row(sc, 1)]).sessions) == [sb, sc, sa])
    let id = try order.createGroup("Work")
    try order.setGroup(key(sa), id)

    // D, listed on its own first and moved last, takes the seat: the role's place (its group) wins, D's own row goes.
    let after = [row(sb, 2), row(sc, 1), row(sd, 9)]
    _ = order.arrange(after)
    #expect(order.move(key(sd), by: 2))
    #expect(ids(order.arrange(after).sessions) == [sb, sc, sd])
    order.setHolders(roles(sd))
    #expect(ids(order.arrange(after).sessions) == [sd, sb, sc])
    #expect(order.groupOf(key(sd)) == id)
}

@Test func aFirstHoldersPinRoamsAsTheRolesRowRegister() throws {
    let order = SessionOrder()
    let all = [row(sa, 3), row(sb, 2), row(sc, 1)]
    _ = order.arrange(all)
    order.setPinned(key(sa), true)
    order.setHolders(roles(sa))
    _ = order.arrange(all)
    let text = try order.orderRecordText()
    let rows = try OrderRecord.parse(text).rows
    #expect(rows[RoleSeats.roleKey(role)]?.pinned == true)
    #expect(rows[key(sa)] == nil)

    let other = SessionOrder()
    other.setHolders(roles(sd))
    let after = [row(sb, 2), row(sc, 1), row(sd, 9)]
    _ = other.arrange(after)
    try other.applyOrderRecord(text)
    #expect(ids(other.arrange(after).pinned) == [sd])
}
