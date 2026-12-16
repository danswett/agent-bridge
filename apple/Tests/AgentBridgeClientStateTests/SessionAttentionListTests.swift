import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Testing

@MainActor private func attentionEntry(_ id: String, host: HostStore? = nil, question: String? = "q",
                                       ending: Bool = false, signIn: Bool = false, askedAt: String? = nil) throws -> SessionEntry
{
    var fields: [String: JSONValue] = ["id": .string(id), "status": .string(ending ? "ending" : "idle")]
    fields["question"] = question.map { .object(["id": .string($0), "kind": .string("form"), "message": .string("Ready?"),
                                                 "askedAt": askedAt.map(JSONValue.string) ?? .null]) }
    if signIn { fields["attention"] = .object(["kind": .string("signInNeeded")]) }
    return try SessionEntry(session: #require(BridgeSession(json: .object(fields))), host: host)
}

@MainActor @Test func attentionCountsOnlyConnectedQuestionsButShowsTheChosenMachine() throws {
    let first = HostStore(id: "first", name: "First", isLocal: false) { throw RelayError.disconnected }
    let second = HostStore(id: "second", name: "Second", isLocal: false) { throw RelayError.disconnected }
    let a = try attentionEntry("row", host: first)
    let b = try attentionEntry("row", host: second)
    let rows = try [attentionEntry("pinned", host: first, question: nil), b, a,
                    attentionEntry("invalid", host: second, question: ""), attentionEntry("ending", host: first, ending: true),
                    attentionEntry("signIn", host: second, signIn: true)]
    let offline = SessionAttentionList(rows)
    #expect(offline.waiting.isEmpty)
    let chosen = SessionAttentionList(rows, isLive: { _ in true }, includes: { $0.host === first })
    #expect(chosen.waiting.count == 2)
    #expect(chosen.elsewhere == 1)
    #expect(chosen.retainedIDs(visible: [a], previous: [b.id]) == [a.id, b.id])
    #expect(offline.retainedIDs(visible: [], previous: [a.id, b.id]).isEmpty)
    #expect(chosen.rows(in: rows, retaining: []).map(\.id) == [a.id])
    let all = SessionAttentionList(rows, isLive: { _ in true })
    #expect(all.rows(in: rows, retaining: []).map(\.id) == [b.id, a.id])
}

@MainActor @Test func answeredRowsKeepTheirPlaceUntilTheFilterCloses() throws {
    let a = try attentionEntry("a", question: nil)
    let b = try attentionEntry("b")
    let rows = [b, a]
    let list = SessionAttentionList(rows, samples: true)
    let previous = [a.id, b.id]
    #expect(list.waiting.count == 1)
    #expect(list.rows(in: rows, retaining: previous).map(\.id) == previous)
    #expect(list.rows(in: rows, retaining: []).map(\.id) == [b.id])
    let resolved = try [a, attentionEntry("b", question: nil)]
    let clear = SessionAttentionList(resolved, samples: true)
    #expect(clear.waiting.isEmpty)
    #expect(clear.rows(in: resolved, retaining: previous).map(\.id) == previous)
    #expect(SessionAttentionList(resolved).rows(in: resolved, retaining: previous).isEmpty)
}

@MainActor @Test func menuShowsTheOldestEightAcrossMachinesAndKeepsTheFullCount() throws {
    let first = HostStore(id: "a", name: "First", isLocal: false) { throw RelayError.disconnected }
    let second = HostStore(id: "b", name: "Second", isLocal: false) { throw RelayError.disconnected }
    let rows = try [
        attentionEntry("missing", host: first),
        attentionEntry("invalid", host: second, askedAt: "invalid"),
        attentionEntry("same", host: second, askedAt: "2026-12-01T01:00:00Z"),
        attentionEntry("same", host: first, askedAt: "2026-12-01T01:00:00.000Z"),
        attentionEntry("oldest", host: first, askedAt: "2026-12-01T02:00:00+02:00"),
    ]
    let list = SessionAttentionList(rows, isLive: { _ in true })
    #expect(list.menuEntries.map(\.id) == ["a:oldest", "a:same", "b:same", "a:missing", "b:invalid"])
    let extra = try (0 ..< 6).map { try attentionEntry(String($0), host: second, askedAt: "2026-12-02T12:00:00Z") }
    let many = SessionAttentionList(extra + rows, isLive: { _ in true })
    #expect(many.waiting.count == 11)
    #expect(many.menuEntries.map(\.id) == ["a:oldest", "a:same", "b:same", "b:0", "b:1", "b:2", "b:3", "b:4"])
    #expect(SessionAttentionList(rows).menuEntries.isEmpty)
}

@MainActor @Test func waitingSessionNavigationReachesTheNinthQuestionAndWraps() throws {
    let entries = try (1 ... 9).reversed().map { try attentionEntry("row\($0)", askedAt: "2026-12-01T00:00:0\($0)Z") }
    let list = SessionAttentionList(entries, samples: true)
    #expect(list.menuEntries.count == 8)
    #expect(list.nextWaitingID(after: nil) == entries.last?.id)
    #expect(list.nextWaitingID(after: list.menuEntries.last?.id) == entries.first?.id)
    #expect(list.nextWaitingID(after: entries.first?.id) == entries.last?.id)
    #expect(list.nextWaitingID(after: "gone") == entries.last?.id)
}

@MainActor @Test func waitingSessionNavigationRespectsMachinesAndOmitsUnavailableQuestions() throws {
    let a = HostStore(id: "a", name: "A", isLocal: false) { throw RelayError.disconnected }
    let b = HostStore(id: "b", name: "B", isLocal: false) { throw RelayError.disconnected }
    let rows = try [attentionEntry("same", host: b), attentionEntry("same", host: a),
                    attentionEntry("ended", host: b, ending: true), attentionEntry("sign-in", host: b, signIn: true)]
    let both = SessionAttentionList(rows, isLive: { _ in true })
    #expect(both.nextWaitingID(after: rows[1].id) == rows[0].id)
    let second = SessionAttentionList(rows, isLive: { _ in true }, includes: { $0.host === b })
    #expect(second.nextWaitingID(after: nil) == rows[0].id)
    #expect(second.nextWaitingID(after: rows[0].id) == rows[0].id)
    #expect(SessionAttentionList(rows).nextWaitingID(after: nil) == nil)
}
