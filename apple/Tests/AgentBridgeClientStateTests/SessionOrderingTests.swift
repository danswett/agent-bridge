import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import Testing

@MainActor private func orderingEntry(_ id: String, updatedAt: String? = nil) throws -> SessionEntry {
    var value: [String: JSONValue] = ["id": .string(id)]
    if let updatedAt {
        value["updatedAt"] = .string(updatedAt)
    }
    return try SessionEntry(session: #require(BridgeSession(json: .object(value))), host: nil)
}

/// Rows a, hidden, b, c, away in Your order: newest first as each is first placed.
@MainActor private func placed(_ store: BridgeStore) throws -> [SessionEntry] {
    let all = try ["a", "hidden", "b", "c", "away"].enumerated().map { try orderingEntry($0.element, updatedAt: "2026-11-0\(5 - $0.offset)") }
    #expect(store.sorted(all).map(\.session.id) == ["a", "hidden", "b", "c", "away"])
    return all
}

@MainActor @Test func oldPinsAndManualOrderMigrateOnceAndStayReadable() throws {
    let defaults = try #require(UserDefaults(suiteName: "order-migration-\(UUID())"))
    let scope = "bridge.local.local"
    defaults.set(["m:b", "local:p:a", "m:c"], forKey: scope + ".order")
    defaults.set(["m:c", "local:p:a"], forKey: scope + ".pins")
    defaults.set("machine", forKey: "bridgeSort")
    SessionOrdering.migrate(defaults, scope: scope)
    let order = SessionOrder(storage: ScopedOrderStorage(defaults: defaults, scope: scope))
    #expect(order.sort == .machine)
    #expect(order.pinnedKeys == [SessionOrder.key(machine: "local:p", session: "a"), SessionOrder.key(machine: "m", session: "c")])
    #expect(defaults.stringArray(forKey: scope + ".pins") == ["m:c", "local:p:a"])
    defaults.set(["m:b"], forKey: scope + ".pins")
    defaults.removeObject(forKey: scope + "." + SessionOrder.storageKey)
    SessionOrdering.migrate(defaults, scope: scope)
    #expect(defaults.string(forKey: scope + "." + SessionOrder.storageKey) == nil)
}

@MainActor @Test func visibleMovesRejectBadOffsetsAndPinCrossings() {
    #expect(SessionOrdering.moving(IndexSet(integer: 0), to: 2, visible: ["a", "b", "c"], pinned: []) == ["b", "a", "c"])
    #expect(SessionOrdering.moving(IndexSet(integer: 2), to: 0, visible: ["a", "b", "c"], pinned: []) == ["c", "a", "b"])
    #expect(SessionOrdering.moving(IndexSet(integer: 3), to: 0, visible: ["a", "b", "c"], pinned: []) == nil)
    #expect(SessionOrdering.moving(IndexSet(integer: 0), to: 4, visible: ["a", "b", "c"], pinned: []) == nil)
    #expect(SessionOrdering.moving(IndexSet(integer: 0), to: 1, visible: ["a", "b", "c"], pinned: []) == nil)
    #expect(SessionOrdering.moving(IndexSet(integer: 1), to: 0, visible: ["a", "b", "c"], pinned: ["a"]) == nil)
}

@MainActor @Test func aDragAmongVisibleRowsLeavesHiddenRowsInTheirSlots() throws {
    let store = BridgeStore()
    let all = try placed(store)
    let visible = store.sorted(all.filter { ["a", "b", "c"].contains($0.session.id) })
    #expect(store.move(IndexSet(integer: 0), to: 2, visible: visible))
    #expect(store.sorted(all).map(\.session.id) == ["b", "hidden", "a", "c", "away"])
    // The list moved on since it was drawn: the old rows are stale and move nothing.
    #expect(!store.move(IndexSet(integer: 0), to: 2, visible: visible))
    let now = store.sorted(all.filter { ["a", "b", "c"].contains($0.session.id) })
    #expect(store.move(now[2], by: -1, visible: now))
    #expect(store.sorted(all).map(\.session.id) == ["b", "hidden", "c", "a", "away"])
}

@MainActor @Test func moveUpAndDownStayWithinThePinGroup() throws {
    let store = BridgeStore()
    let all = try placed(store)
    store.togglePin(all[2])
    let visible = store.sorted(all)
    #expect(visible.map(\.session.id) == ["b", "a", "hidden", "c", "away"])
    #expect(!store.move(visible[1], by: -1, visible: visible))
    #expect(!store.move(visible[0], by: 1, visible: visible))
    #expect(store.move(visible[1], by: 1, visible: visible))
    #expect(store.sorted(all).map(\.session.id) == ["b", "hidden", "a", "c", "away"])
}

@MainActor @Test func roleHoldersReachTheSessionOrder() {
    let store = BridgeStore()
    store.setRoleHolders(["s1": "builder"])
    #expect(store.roleHolders == ["s1": "builder"])
    #expect(!store.order.setHolders(["s1": "builder"]))
    store.setRoleHolders([:])
    #expect(!store.order.setHolders([:]))
}

/// A Mac reaches itself both locally and through the relay. The relay's snapshot can lag, and only the
/// preferred connection's list may forget rows, or a late one erases live pins and places.
@MainActor @Test func aSecondConnectionToTheSameMachineForgetsNothing() throws {
    let store = BridgeStore()
    let local = HostStore(id: "local:p", name: "This Mac", isLocal: true) { throw CancellationError() }
    let relay = HostStore(id: "mac", name: "Mac", isLocal: false) { throw CancellationError() }
    let peers = [local, relay]
    let key = SessionOrder.key(machine: "mac", session: "a")
    let a = try #require(BridgeSession(json: .object(["id": .string("a")])))
    store.registerSessions([a], host: local, among: peers, machineOf: { _ in "mac" })
    store.order.setPinned(key, true)
    store.registerSessions([], host: relay, among: peers, machineOf: { _ in "mac" })
    #expect(store.order.isPinned(key))
    store.registerSessions([], host: local, among: peers, machineOf: { _ in "mac" })
    #expect(!store.order.isPinned(key))
}
