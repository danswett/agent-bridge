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

private struct FourTurnReplay {
    static let ids = ["owner", "schedule", "notice", "followup"]
    static let kinds = ["user", "scheduled", "notification", "user"]
    static let senders: [String?] = [nil, "schedule", "notification", nil]
    static let seconds = ["00", "05", "10", "12"]
    let prompts: [String]
    let texts: [String]

    init(answer: String, repeatedPrompts: Bool) {
        prompts = repeatedPrompts
            ? ["Owner question", "Owner question", "Command finished", "Owner question"]
            : ["Owner question", "Scheduled check", "Command finished", "Next question"]
        texts = [answer, "Scheduled reply", "Notification reply", "Fourth reply"]
    }

    func raw(_ index: Int, answered: Bool = true) -> JSONValue {
        var prompt = ["text": JSONValue.string(prompts[index])]
        prompt["from"] = Self.senders[index].map { .string($0) }
        let parts = answered ? [reply("\(Self.ids[index]):reply", texts[index])] : []
        return .object([
            "id": .string(Self.ids[index]), "kind": .string(Self.kinds[index]),
            "at": .string("2026-12-05T20:00:\(Self.seconds[index])Z"), "prompt": .object(prompt), "parts": .array(parts),
        ])
    }

    /// What the detail view shows: earlier turns, then the live reply when it belongs to the current turn.
    func shown(_ history: ConversationHistory, turn: Int, responseTurn: Int, text: String? = nil) throws -> [String] {
        var activity: [String: JSONValue] = [
            "turn": .string(Self.ids[turn]), "userMessage": .string(prompts[turn]),
            "responseTurn": .string(Self.ids[responseTurn]), "responseId": .string("\(Self.ids[responseTurn]):reply"),
            "response": .string(text ?? texts[responseTurn]),
        ]
        activity["userMessageFrom"] = Self.senders[turn].map { .string($0) }
        let session = try #require(BridgeSession(json: .object(["id": .string("replay"), "activity": .object(activity)])))
        var replies = history.earlierTurns(for: session).flatMap(\.parts).compactMap { part -> String? in
            guard case let .response(text) = part.content else { return nil }
            return text
        }
        if turn == responseTurn, let response = session.response {
            replies.append(response)
        }
        return replies
    }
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

    /// #2144's pattern: a long answer, a scheduled-prompt turn, a notification turn and a
    /// follow-up, each starting before the host's history page records the previous reply.
    @Test(arguments: [false, true])
    func theFourTurnReplayKeepsEveryAssistantTextInOrderAndNeverReplacesOne(repeatedPrompts: Bool) throws {
        let answer = String(repeating: "a", count: 800)
        let replay = FourTurnReplay(answer: answer, repeatedPrompts: repeatedPrompts)
        var history = ConversationHistory()

        try history.merge(page([replay.raw(0, answered: false)]), older: false)
        try #expect(replay.shown(history, turn: 0, responseTurn: 0, text: String(answer.prefix(400))) == [String(answer.prefix(400))])
        try #expect(replay.shown(history, turn: 0, responseTurn: 0) == [answer])

        try #expect(replay.shown(history, turn: 1, responseTurn: 0) == [answer])
        try history.merge(page([replay.raw(0), replay.raw(1, answered: false)]), older: false)
        try #expect(replay.shown(history, turn: 1, responseTurn: 0) == [answer])
        try #expect(replay.shown(history, turn: 1, responseTurn: 1) == Array(replay.texts[..<2]))

        try #expect(replay.shown(history, turn: 2, responseTurn: 1) == Array(replay.texts[..<2]))
        try history.merge(page([replay.raw(0), replay.raw(1), replay.raw(2, answered: false)]), older: false)
        try #expect(replay.shown(history, turn: 2, responseTurn: 1) == Array(replay.texts[..<2]))
        try #expect(replay.shown(history, turn: 2, responseTurn: 2) == Array(replay.texts[..<3]))

        try #expect(replay.shown(history, turn: 3, responseTurn: 2) == Array(replay.texts[..<3]))
        try history.merge(page([replay.raw(0), replay.raw(1), replay.raw(2), replay.raw(3, answered: false)]), older: false)
        try #expect(replay.shown(history, turn: 3, responseTurn: 2) == Array(replay.texts[..<3]))
        try #expect(replay.shown(history, turn: 3, responseTurn: 3, text: "Fourth") == Array(replay.texts[..<3]) + ["Fourth"])
        try #expect(replay.shown(history, turn: 3, responseTurn: 3) == replay.texts)

        try history.merge(page((0 ..< 4).map { replay.raw($0) }), older: false, restarted: true)
        try #expect(replay.shown(history, turn: 3, responseTurn: 3) == replay.texts)
        #expect(history.turns.map(\.id) == FourTurnReplay.ids)
        #expect(history.turns.compactMap(\.prompt) == replay.prompts)
        #expect(history.turns.map(\.sender) == [nil, "Scheduled prompt", "Notification", nil])
        #expect(history.turns.flatMap(\.parts).map(\.id) == FourTurnReplay.ids.map { "\($0):reply" })
        #expect(history.turns.flatMap(\.parts).map(\.content) == replay.texts.map { .response($0) })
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
