import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import Testing

@MainActor private func orderingEntry(_ id: String, updatedAt: String? = nil, host: HostStore? = nil) throws -> SessionEntry {
    var value: [String: JSONValue] = ["id": .string(id)]
    if let updatedAt {
        value["updatedAt"] = .string(updatedAt)
    }
    return try SessionEntry(session: #require(BridgeSession(json: .object(value))), host: host)
}

@MainActor @Test func manualSessionOrderKeepsPinsFirstAndUsesTheFirstSavedOccurrence() throws {
    let entries = try ["a", "b", "c", "d", "e"].map { try orderingEntry($0) }
    let order = ["sample:b", "sample:a", "sample:b"]
    let sorted = SessionOrdering.sorted(entries.reversed(), pinned: ["sample:c"], manualOrder: order, sortOrder: "manual")
    #expect(sorted.map(\.session.id) == ["c", "b", "a", "d", "e"])
    #expect(SessionOrdering.sorted([], pinned: [], manualOrder: order, sortOrder: "manual").isEmpty)
}

@MainActor @Test func recentSessionOrderRetainsPinnedPriorityAndManualTies() throws {
    let entries = try [orderingEntry("a", updatedAt: "2026-11-01"), orderingEntry("b", updatedAt: "2026-11-02"),
                       orderingEntry("c", updatedAt: "2026-11-02"), orderingEntry("d")]
    let sorted = SessionOrdering.sorted(entries, pinned: ["sample:d"], manualOrder: ["sample:c", "sample:b", "sample:a"], sortOrder: "recent")
    #expect(sorted.map(\.session.id) == ["d", "c", "b", "a"])
}

@MainActor @Test func machineSessionOrderKeepsNaturalMachineNamesAndManualTies() throws {
    let first = HostStore(id: "first", name: "Build 2", isLocal: false) { throw RelayError.disconnected }
    let second = HostStore(id: "second", name: "Build 10", isLocal: false) { throw RelayError.disconnected }
    let entries = try [orderingEntry("a", host: second), orderingEntry("a", host: first), orderingEntry("b", host: first)]
    let sorted = SessionOrdering.sorted(entries, pinned: [], manualOrder: ["second:a", "first:b", "first:a"], sortOrder: "machine")
    #expect(sorted.map(\.id) == ["first:b", "first:a", "second:a"])
}

@MainActor @Test func pinningARepeatedSessionIDChangesOnlyTheChosenMachineAndRespectsPreviewMode() throws {
    let suite = "PinOrdering.\(UUID().uuidString)"
    let defaults = try #require(UserDefaults(suiteName: suite))
    defer { defaults.removePersistentDomain(forName: suite) }
    let store = BridgeStore(listDefaults: defaults)
    let first = HostStore(id: "first", name: "A", isLocal: false) { throw RelayError.disconnected }
    let second = HostStore(id: "second", name: "B", isLocal: false) { throw RelayError.disconnected }
    let a = try orderingEntry("same", host: first)
    let b = try orderingEntry("same", host: second)
    store.setListMode(.live)
    store.togglePin(b.id)
    #expect(store.pinned == ["second:same"])
    #expect(store.sorted([a, b]).map(\.id) == [b.id, a.id])
    store.setListMode(.samples)
    store.togglePin(a.id)
    #expect(store.pinned == ["first:same"])
    store.togglePin(a.id)
    #expect(store.pinned.isEmpty)
    store.setListMode(.live)
    #expect(store.pinned == [b.id])
    store.togglePin(b.id)
    #expect(store.sorted([a, b]).map(\.id) == [a.id, b.id])
    #expect(defaults.stringArray(forKey: "bridge.local.local.pins") == [])
}
