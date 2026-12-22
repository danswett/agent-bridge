import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Testing

private func turn(_ id: String, from: JSONValue? = nil, parts: [JSONValue] = []) -> JSONValue {
    var prompt = ["text": JSONValue.string(id)]
    prompt["from"] = from
    return .object(["id": .string(id), "at": .string("2026-12-01T10:00:00Z"), "prompt": .object(prompt), "parts": .array(parts)])
}

private func page(_ turns: [JSONValue], cursor: String? = nil) -> JSONValue {
    var result = ["turns": JSONValue.array(turns)]
    if let cursor { result["before"] = .string(cursor) } else { result["start"] = .object(["limited": .bool(true)]) }
    return .object(result)
}

private func reply(_ id: String, _ text: String) -> JSONValue {
    .object(["kind": .string("response"), "id": .string(id), "text": .string(text)])
}

struct ConversationHistoryTests {
    @Test func refreshedHistoryReplacesOverlappingTurnsInPlaceAndKeepsTheOldestCursor() throws {
        var history = ConversationHistory()
        try history.merge(page([turn("b"), turn("c")], cursor: "token"), older: false)
        try history.merge(page([turn("a"), turn("b")], cursor: "older"), older: true)
        try history.merge(page([turn("c", parts: [reply("1", "Complete")]), turn("d")], cursor: "new"), older: false)
        #expect(history.turns.map(\.id) == ["a", "b", "c", "d"])
        #expect(history.turns[2].parts.first?.content == .response("Complete"))
        #expect(history.boundary == .earlier("older"))
        try history.merge(page([turn("c"), turn("d")], cursor: "fresh"), older: false, restarted: true)
        #expect(history.boundary == .earlier("fresh"))
        #expect(history.turns.map(\.id) == ["a", "b", "c", "d"])
    }

    @Test func aPreviousLiveResponseAppearsOnceAndNeverUnderTheCurrentPrompt() throws {
        let session = try #require(BridgeSession(json: .object([
            "id": .string("fixture"), "activity": .object([
                "turn": .string("new"), "responseTurn": .string("old"), "responseId": .string("2"), "response": .string("Revised"),
            ]),
        ])))
        var history = ConversationHistory()
        #expect(history.earlierTurns(for: session).first?.parts.first?.content == .response("Revised"))
        let previous = turn("old", parts: [reply("1", "Same"), reply("1", "Same"), reply("2", "Same")])
        try history.merge(page([previous, turn("new")]), older: false)
        let shown = history.earlierTurns(for: session)
        #expect(shown.map(\.id) == ["old"])
        #expect(shown.first?.parts.map(\.content) == [.response("Same"), .response("Revised")])
    }

    @Test func historyRefusesMalformedSendersAndKeepsUnknownOutcomesReadOnly() throws {
        let decision: JSONValue = .object([
            "kind": .string("question"), "id": .string("q"), "outcome": .string("maybe"), "answer": .string("untrusted"),
            "question": .object(["kind": .string("approval"), "id": .string("q"), "message": .string("Proceed?")]),
        ])
        var history = ConversationHistory()
        try history.merge(page([
            turn("bad", from: .null), turn("agent", from: .string("agent")), turn("unknown", from: .string("future")),
            turn("mine", parts: [decision]),
        ]), older: false)
        #expect(history.turns.map(\.id) == ["agent", "unknown", "mine"])
        #expect(history.turns.map(\.sender) == ["Sent by an agent", "Other sender", nil])
        #expect(history.turns.last?.parts.first?.content == .decision(outcome: "Outcome unknown", question: "Proceed?", answer: nil))
    }

    @Test func livePromptsOnlyUseThePersonalBubbleForKnownPersonalSenders() {
        #expect(ConversationHistory.sender(from: nil) == nil)
        #expect(ConversationHistory.sender(from: .string("person")) == nil)
        #expect(ConversationHistory.sender(from: .string("schedule")) == "Scheduled prompt")
        #expect(ConversationHistory.sender(from: .string("notification")) == "Notification")
        #expect(ConversationHistory.sender(from: .string("new")) == "Other sender")
        #expect(ConversationHistory.sender(from: .null) == "Other sender")
    }

    @Test func historyIsBoundedAndInvalidPagesLeaveTheVisibleConversationIntact() throws {
        var history = ConversationHistory()
        for start in stride(from: 0, through: 500, by: 20) {
            try history.merge(page((start ..< start + 20).map { turn(String($0)) }), older: false)
        }
        #expect(throws: ConversationHistory.Failure.invalid) {
            try history.merge(page([turn("bad")], cursor: String(repeating: "x", count: 257)), older: true)
        }
        #expect(history.turns.count == 500)
        #expect(history.turns.first?.id == "20")
        #expect(history.turns.last?.id == "519")
    }

    #if DEBUG
        @MainActor @Test func aHistoryCursorCannotFollowAReconnectEvenForTheSameSessionAndInstance() async throws {
            let first = PreviewHost()
            let host = HostStore(id: "preview", name: "Fixture", isLocal: false) { await first.connect() }
            defer { host.stop() }
            host.start()
            for _ in 0 ..< 200 where !host.isLive { try await Task.sleep(for: .milliseconds(5)) }
            let source = ConversationHistory.Source(host: host, sessionID: "preview-build")
            let result = try await source.fetch(from: host, before: nil)
            #expect(result["turns"]?.array?.isEmpty == false)
            let next = PreviewHost()
            host.reconnect { await next.connect() }
            for _ in 0 ..< 200 where !host.isLive { try await Task.sleep(for: .milliseconds(5)) }
            #expect(host.isLive)
            #expect(!source.matches(host))
            #expect(ConversationHistory.Source(host: host, sessionID: "preview-build").matches(host))
        }
    #endif
}
