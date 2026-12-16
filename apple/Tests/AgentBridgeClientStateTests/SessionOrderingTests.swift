import AgentBridgeAppleCore
@testable import AgentBridgeClientState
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

@MainActor @Test func needsYouKeepsAnsweredRowsInOrderUntilTheFilterIsCleared() throws {
    let waiting = try #require(SampleSessions.sessions.first { $0.question != nil })
    let entry = SessionEntry(session: waiting, host: nil)
    let answered = try orderingEntry(waiting.id)
    let others = try [orderingEntry("a"), orderingEntry("b")]
    var filter = NeedsYouFilter()
    let rows = [others[0], entry, others[1]]
    #expect(rows.filter { filter.includes($0) }.map(\.id) == rows.map(\.id))
    filter.set(true, waiting: [others[0].id])
    #expect(rows.filter { filter.includes($0) }.map(\.id) == [others[0].id, entry.id])
    filter.remember([entry.id])
    #expect(filter.includes(answered))
    filter.set(false, waiting: [])
    #expect(filter.includes(others[1]))
    filter.set(true, waiting: [])
    #expect(!filter.includes(answered))
}

@MainActor @Test func needsYouExcludesOfflineAndEndedSessionsEvenWithRetainedQuestions() throws {
    let waiting = try #require(SampleSessions.sessions.first { $0.question != nil })
    let host = HostStore(id: "offline", name: "Offline", isLocal: false) { throw RelayError.disconnected }
    let offline = SessionEntry(session: waiting, host: host)
    let ended = SessionEntry(session: waiting, host: nil, ended: true)
    var filter = NeedsYouFilter()
    filter.set(true, waiting: [offline.id, ended.id])
    #expect(!offline.needsYou && !ended.needsYou)
    #expect(!filter.includes(offline) && !filter.includes(ended))
}
