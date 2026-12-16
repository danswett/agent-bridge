import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import Testing

private actor ReplyDraftHost {
    enum Delivery { case immediate, held, loseFirst }
    let delivery: Delivery
    let capabilities: [String]
    let readOnly: Bool
    let instance: String
    private(set) var launches = 0
    let messages = AsyncThrowingStream<BridgeEnvelope, any Error>.makeStream()
    private(set) var replyRequests: [BridgeRequest] = []
    private(set) var queueReads: [BridgeRequest] = []
    private var pending: CheckedContinuation<JSONValue, Never>?
    private var sequence = 0

    init(_ delivery: Delivery = .immediate, instance: String = "run-1", capabilities: [String] = ["sessions.read", "sessions.reply", "sessions.answer", "sessions.attach", "sessions.launch", "sessions.stop"],
         readOnly: Bool = false)
    {
        self.instance = instance
        self.delivery = delivery
        self.capabilities = capabilities
        self.readOnly = readOnly
    }

    func transport() -> HostTransport {
        HostTransport(messages: messages.stream, send: { request, _ in try await self.send(request) }, close: { await self.close() }, peerKey: nil)
    }

    func close() {
        messages.continuation.finish()
    }

    var isPending: Bool {
        pending != nil
    }

    func finish(_ outcome: String = "delivered") {
        pending?.resume(returning: .object(["outcome": .string(outcome)]))
        pending = nil
    }

    func acceptInInbox() {
        pending?.resume(returning: .object(["outcome": .string("queued"), "reason": .string("inbox:accepted")]))
        pending = nil
    }

    func publishPrompt(_ text: String, sender: String) throws {
        try event("session.upsert", data: .object([
            "id": .string("s1"), "agent": .string("codex"), "status": .string("working"),
            "activity": .object(["userMessageFrom": .string(sender), "userMessage": .string(text)]),
        ]))
    }

    func endSessions(_ range: ClosedRange<Int>) throws {
        for number in range {
            let row = JSONValue.object(["id": .string("s\(number)"), "agent": .string("codex"), "status": .string("idle")])
            if number != 1 { try event("session.upsert", data: row) }
            try event("session.remove", data: row)
        }
    }

    func askQuestion() throws {
        try event("session.upsert", data: .object([
            "id": .string("s1"), "agent": .string("codex"), "status": .string("waiting"),
            "question": .object(["id": .string("q1"), "kind": .string("form"), "message": .string("Continue?")]),
        ]))
    }

    func markEnding() throws {
        try event("session.upsert", data: .object([
            "id": .string("s1"), "agent": .string("codex"), "status": .string("ending"),
        ]))
    }

    private func send(_ request: BridgeRequest) async throws -> BridgeEnvelope {
        let result: JSONValue
        switch request.op {
        case "hello":
            var machine: [String: JSONValue] = ["id": .string("fixture"), "name": .string("Fixture"), "instance": .string(instance)]
            if readOnly { machine["readOnly"] = .string("Read only") }
            result = .object([
                "protocol": .number(1),
                "capabilities": .array(capabilities.map(JSONValue.string)),
                "machine": .object(machine),
            ])
        case "session.launch":
            launches += 1
            if delivery == .loseFirst, launches == 1 { throw RelayError.timeout }
            result = .object(["outcome": .string("started")])
        case "session.stop" where delivery == .held:
            result = await withCheckedContinuation { pending = $0 }
        case "session.get" where request.data["include"]?.string == "queue":
            queueReads.append(request)
            let rows: [JSONValue] = replyRequests.prefix(1).map { reply in
                .object(["request": reply.data["request"] ?? .null, "preview": .string("Status?"),
                         "queuedAt": .string("2026-12-15T15:10:29.4511242-08:00")])
            }
            result = .object(["id": .string("s1"), "queue": .object([
                "available": .bool(true), "durable": .bool(true), "truncated": .bool(false),
                "count": .number(Double(rows.count)), "messages": .array(rows),
            ])])
        case "session.reply":
            replyRequests.append(request)
            if delivery == .loseFirst, replyRequests.count == 1 {
                throw RelayError.timeout
            }
            if delivery == .held, replyRequests.count == 1 {
                result = await withCheckedContinuation { pending = $0 }
            } else {
                result = .object(["outcome": .string("delivered")])
            }
        case "session.answer": result = .object(["outcome": .string("delivered")])
        default: result = .object([:])
        }
        let response = try envelope(["re": .number(Double(request.id)), "ok": .bool(true), "result": result])
        messages.continuation.yield(response)
        if request.op == "sessions.subscribe" {
            try event("session.upsert", data: .object(["id": .string("s1"), "agent": .string("codex"), "status": .string("idle")]))
            try event("sessions.synced", data: .object([:]))
        }
        return response
    }

    private func event(_ name: String, data: JSONValue) throws {
        sequence += 1
        try messages.continuation.yield(envelope(["ev": .string(name), "seq": .number(Double(sequence)), "data": data]))
    }

    private func envelope(_ fields: [String: JSONValue]) throws -> BridgeEnvelope {
        try JSONDecoder().decode(BridgeEnvelope.self, from: JSONEncoder().encode(JSONValue.object(fields)))
    }
}

@MainActor private func awaitDraftState(_ condition: @MainActor () async -> Bool) async throws {
    for _ in 0 ..< 400 {
        if await condition() {
            return
        }
        try await Task.sleep(for: .milliseconds(5))
    }
    throw RelayError.timeout
}

@MainActor private func connectedDraftHost(_ fixture: ReplyDraftHost) async throws -> HostStore {
    let host = HostStore(id: "fixture", name: "Fixture", isLocal: false) { await fixture.transport() }
    host.start()
    try await awaitDraftState { host.isLive && host.sessions.count == 1 }
    return host
}

@MainActor @Test(arguments: ["delivered", "queued", "unconfirmed", "busy", "refused", "stale", "future-outcome"])
func sendingReservesTheSlotImmediatelyAndCleansOnlyConsumedDraftContent(outcome: String) async throws {
    let fixture = ReplyDraftHost(.held)
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    let sent = UUID(), later = UUID()
    host.replyDrafts["s1"] = "Continue"
    host.attachmentDrafts["s1"] = [(sent, "first.txt")]
    try host.sendDraft(sessionID: "s1", connection: host.connectionID)
    #expect(host.attempts["session:s1"]?.isSending == true)
    #expect(throws: BridgeOperationError.self) { try host.sendDraft(sessionID: "s1", connection: host.connectionID) }
    try await awaitDraftState { await fixture.isPending }
    host.replyDrafts["s1", default: ""] += " with tests"
    host.attachmentDrafts["s1", default: []].append((later, "second.txt"))
    await fixture.finish(outcome)
    try await awaitDraftState { host.attempts["session:s1"]?.isSending == false }
    #expect(await fixture.replyRequests.count == 1)
    let accepted = outcome == "delivered" || outcome == "queued"
    #expect(host.replyDrafts["s1"] == (accepted ? "with tests" : "Continue with tests"))
    let consumed = accepted || outcome == "unconfirmed"
    #expect(host.attachmentDrafts["s1"]?.map(\.0) == (consumed ? [later] : [sent, later]))
    if outcome == "unconfirmed" {
        #expect(host.attempts["session:s1"]?.canRetry == false)
        #expect(throws: BridgeOperationError.self) { try host.sendDraft(sessionID: "s1", connection: host.connectionID) }
    }
}

@MainActor @Test func retryReusesTheAttachmentOnlyRequestAndCleansUpWithoutAComposer() async throws {
    let fixture = ReplyDraftHost(.loseFirst)
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    let sent = UUID(), later = UUID()
    host.attachmentDrafts["s1"] = [(sent, "first.txt")]
    try host.sendDraft(sessionID: "s1", connection: host.connectionID)
    try await awaitDraftState { host.attempts["session:s1"]?.canRetry == true }
    #expect(host.attachmentDrafts["s1"]?.map(\.0) == [sent])
    #expect(throws: BridgeOperationError.self) { try host.sendDraft(sessionID: "s1", connection: host.connectionID) }
    host.attachmentDrafts["s1", default: []].append((later, "second.txt"))
    host.replyDrafts["s1"] = "New message"
    await host.retry("session:s1")
    let requests = await fixture.replyRequests
    try #require(requests.count == 2)
    #expect(requests[0].data == requests[1].data)
    #expect(requests[0].data["request"]?.string.flatMap(UUID.init(uuidString:)) != nil)
    #expect(requests[0].data["attachments"] == .array([.object(["id": .string(sent.uuidString.lowercased())])]))
    #expect(host.attachmentDrafts["s1"]?.map(\.0) == [later])
    #expect(host.replyDrafts["s1"] == "New message")
}

@MainActor @Test func invalidOrStaleDraftsNeverReserveTheSession() async throws {
    let fixture = ReplyDraftHost()
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    let connection = host.connectionID
    #expect(throws: BridgeOperationError.self) { try host.sendDraft(sessionID: "s1", connection: connection) }
    host.replyDrafts["s1"] = "Continue"
    #expect(throws: BridgeOperationError.self) { try host.sendDraft(sessionID: "s1", connection: UUID()) }
    let file = (UUID(), "file.txt")
    host.attachmentDrafts["s1"] = [file, file]
    #expect(throws: BridgeOperationError.self) { try host.sendDraft(sessionID: "s1", connection: connection) }
    host.attachmentDrafts["s1"] = [file]
    try await fixture.askQuestion()
    try await awaitDraftState { host.sessions.first?.question != nil }
    #expect(throws: BridgeOperationError.self) { try host.sendDraft(sessionID: "s1", connection: connection) }
    try await fixture.markEnding()
    try await awaitDraftState { host.sessions.first?.status == "ending" }
    #expect(throws: BridgeOperationError.self) { try host.sendDraft(sessionID: "s1", connection: connection) }
    host.replyDrafts["missing"] = "Continue"
    #expect(throws: BridgeOperationError.self) { try host.sendDraft(sessionID: "missing", connection: connection) }
    #expect(host.replyDrafts["s1"] == "Continue")
    #expect(host.attachmentDrafts["s1"]?.map(\.0) == [file.0])
    #expect(host.attempts.isEmpty)
    #expect(await fixture.replyRequests.isEmpty)
}

@MainActor @Test func unavailableActionsLeaveDraftsUnsent() async throws {
    for fixture in [ReplyDraftHost(readOnly: true), ReplyDraftHost(capabilities: ["sessions.read"]),
                    ReplyDraftHost(capabilities: ["sessions.read", "sessions.reply"])]
    {
        let host = try await connectedDraftHost(fixture)
        defer { host.stop() }
        host.replyDrafts["s1"] = "Continue"
        if host.can("sessions.reply") {
            host.attachmentDrafts["s1"] = [(UUID(), "file.txt")]
        }
        #expect(throws: BridgeOperationError.self) { try host.sendDraft(sessionID: "s1", connection: host.connectionID) }
        #expect(host.attempts.isEmpty)
        #expect(host.replyDrafts["s1"] == "Continue")
        #expect(await fixture.replyRequests.isEmpty)
    }
}

@MainActor @Test func aQueuedReplyUnlocksTheComposerWithoutResendingTheAcceptedMessage() async throws {
    let fixture = ReplyDraftHost(.held)
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    let slot = "session:s1"
    host.replyDrafts["s1"] = "Status?"
    try host.sendDraft(sessionID: "s1", connection: host.connectionID)
    try await awaitDraftState { await fixture.isPending }
    await fixture.finish("queued")
    try await awaitDraftState { host.attempts[slot]?.isSending == false }
    let receipt = try #require(host.attempts[slot])
    #expect(!receipt.uncertain)
    #expect(!receipt.canRetry)
    #expect(host.replyDrafts["s1"] == "")
    await host.retry(slot)
    #expect(await fixture.replyRequests.count == 1)
    host.replyDrafts["s1"] = "Next question"
    try host.sendDraft(sessionID: "s1", connection: host.connectionID)
    try await awaitDraftState { host.attempts[slot]?.isSending == false }
    #expect(await fixture.replyRequests.map { $0.data["text"]?.string } == ["Status?", "Next question"])
    #expect(host.attempts[slot]?.operation.requestID != receipt.operation.requestID)
    #expect(host.replyQueues["s1"]?.messages.map(\.text) == ["Status?"])
    await host.refreshQueue(session: "s1")
    await host.refreshQueue(session: "other")
    #expect(await fixture.queueReads.map(\.data) == [["id": .string("s1"), "include": .string("queue")]])
    #expect(host.replyQueues["s1"]?.count == 1)
    let acceptedID = try #require(receipt.operation.requestID)
    #expect(host.replyQueues["s1"]?.messages.map(\.id) == [acceptedID])
    #expect(host.replyQueues["s1"]?.messages.first?.preview == false)
    #expect(host.replyQueues["other"] == nil)
    #expect(await fixture.replyRequests.count == 2)
}

@MainActor @Test func anOffscreenQueueCopyClearsOnlyWhenItsOwnerPromptArrives() async throws {
    let fixture = ReplyDraftHost(.held)
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    host.replyDrafts["s1"] = "Status?"
    try host.sendDraft(sessionID: "s1", connection: host.connectionID)
    try await awaitDraftState { await fixture.isPending }
    await fixture.acceptInInbox()
    try await awaitDraftState { host.attempts["session:s1"]?.isSending == false }
    let id = try #require(host.replyQueues["s1"]?.messages.first?.id)
    let prompt = "[ab:from=owner:test|id=\(id.uuidString)|seq=u1|at=2026-12-15T16:01:00-08:00|pri=normal|n=7] Status?"
    try await fixture.publishPrompt(prompt, sender: "agent")
    try await awaitDraftState { host.sessions.first?.activity?["userMessageFrom"]?.string == "agent" }
    #expect(host.replyQueues["s1"]?.messages.count == 1)
    try await fixture.publishPrompt(prompt, sender: "person")
    try await awaitDraftState { host.sessions.first?.activity?["userMessageFrom"]?.string == "person" }
    #expect(host.replyQueues["s1"]?.messages.isEmpty == true)
    #expect(await fixture.queueReads.isEmpty)
    #expect(await fixture.replyRequests.count == 1)
}

@MainActor @Test(arguments: [false, true])
func queuedCopiesExpireWithTheLastRetainedSessionEvenWhenAReceiptArrivesLate(late: Bool) async throws {
    let fixture = ReplyDraftHost(.held)
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    host.replyDrafts["s1"] = "Status?"
    try host.sendDraft(sessionID: "s1", connection: host.connectionID)
    try await awaitDraftState { await fixture.isPending }
    if !late {
        await fixture.finish("queued")
        try await awaitDraftState { host.attempts["session:s1"]?.isSending == false }
    }
    try await fixture.endSessions(1 ... 20)
    try await awaitDraftState { host.endedSessions.count == 20 }
    #expect(host.endedSessions.last?.id == "s1")
    if !late { #expect(host.replyQueues["s1"]?.messages.count == 1) }
    try await fixture.endSessions(21 ... 21)
    try await awaitDraftState { host.endedSessions.first?.id == "s21" }
    if late {
        await fixture.finish("queued")
        try await awaitDraftState { host.attempts["session:s1"]?.isSending == false }
    }
    #expect(host.replyQueues["s1"] == nil)
    #expect(host.attempts["session:s1"]?.result?["outcome"]?.string == "queued")
    #expect(await fixture.replyRequests.count == 1)
}

@MainActor @Test func deliveredReplyRemovesOnlyItsPrefixWithoutAnOpenEditor() async throws {
    let fixture = ReplyDraftHost(.held)
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    host.replyDrafts["s1"] = "Thanks.\n"
    let operation = try BridgeSessionOperations.reply(sessionID: "s1", text: "Thanks.\n", hasQuestion: false, capabilities: host.capabilities)
    let sending = Task { await host.perform(operation, slot: "session:s1", consumesReplyDraft: true) }
    try await awaitDraftState { await fixture.isPending }
    host.replyDrafts["s1", default: ""] += "Please stop your delegate witness."
    await fixture.finish()
    await sending.value
    #expect(host.replyDrafts["s1"] == "Please stop your delegate witness.")
    #expect(await fixture.replyRequests.count == 1)
}

@MainActor @Test func repeatedReceiptCannotEraseANewIdenticalDraft() async throws {
    let fixture = ReplyDraftHost()
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    let operation = try BridgeSessionOperations.reply(sessionID: "s1", text: "Continue", hasQuestion: false, capabilities: host.capabilities)
    host.replyDrafts["s1"] = "Continue"
    await host.perform(operation, slot: "session:s1", consumesReplyDraft: true)
    #expect(host.replyDrafts["s1"] == "")
    host.replyDrafts["s1"] = "Continue"
    // A duplicate request gets the same receipt, as a host's request cache does.
    await host.perform(operation, slot: "session:s1", consumesReplyDraft: true)
    #expect(host.replyDrafts["s1"] == "Continue")
    #expect(await fixture.replyRequests.map { $0.data["request"] } == [operation.data["request"], operation.data["request"]])
}

@MainActor @Test func retryCleansTheDeliveredPrefixAndKeepsTheAppendedDraft() async throws {
    let fixture = ReplyDraftHost(.loseFirst)
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    host.replyDrafts["s1"] = "Continue"
    let operation = try BridgeSessionOperations.reply(sessionID: "s1", text: "Continue", hasQuestion: false, capabilities: host.capabilities)
    await host.perform(operation, slot: "session:s1", consumesReplyDraft: true)
    #expect(host.attempts["session:s1"]?.uncertain == true)
    #expect(host.replyDrafts["s1"] == "Continue")
    host.replyDrafts["s1", default: ""] += " Please stop your delegate witness."
    await host.retry("session:s1")
    #expect(host.replyDrafts["s1"] == "Please stop your delegate witness.")
    #expect(await fixture.replyRequests.map { $0.data["request"] } == [operation.data["request"], operation.data["request"]])
}

@MainActor @Test func retryOfANonComposerReplyPreservesTheMatchingSavedDraft() async throws {
    let fixture = ReplyDraftHost(.loseFirst)
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    host.replyDrafts["s1"] = "Continue with tests"
    let operation = try BridgeSessionOperations.reply(sessionID: "s1", text: "Continue", hasQuestion: false, capabilities: host.capabilities)
    await host.perform(operation, slot: "session:s1")
    #expect(host.attempts["session:s1"]?.uncertain == true)
    await host.retry("session:s1")
    #expect(host.attempts["session:s1"]?.result?["outcome"] == .string("delivered"))
    #expect(host.replyDrafts["s1"] == "Continue with tests")
    #expect(await fixture.replyRequests.map { $0.data["request"] } == [operation.data["request"], operation.data["request"]])
}

@MainActor @Test func newQuestionAndItsAnswerDoNotReplaceThePendingReplyDraft() async throws {
    let fixture = ReplyDraftHost(.held)
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    host.replyDrafts["s1"] = "Continue"
    let operation = try BridgeSessionOperations.reply(sessionID: "s1", text: "Continue", hasQuestion: false, capabilities: host.capabilities)
    let sending = Task { await host.perform(operation, slot: "session:s1", consumesReplyDraft: true) }
    try await awaitDraftState { await fixture.isPending }
    try await fixture.askQuestion()
    try await awaitDraftState { host.sessions.first?.question?["id"]?.string == "q1" }
    host.replyDrafts["s1", default: ""] += " Please stop your delegate witness."
    await fixture.finish()
    await sending.value
    #expect(host.replyDrafts["s1"] == "Please stop your delegate witness.")
    let request = UUID()
    let answer = BridgeOperation(op: "session.answer", data: ["id": .string("s1"), "question": .string("q1"),
                                                              "request": .string(request.uuidString.lowercased()), "text": .string("Please stop your delegate witness.")], requestID: request)
    await host.perform(answer, slot: "session:s1")
    #expect(host.replyDrafts["s1"] == "Please stop your delegate witness.")
    #expect(host.sessions.first?.question?["id"]?.string == "q1")
}

@MainActor @Test(arguments: ["refused", "busy", "stale", "unconfirmed", "future-outcome"])
func undeliveredOrUncertainReceiptsKeepTheWholeDraft(outcome: String) async throws {
    let fixture = ReplyDraftHost(.held)
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    host.replyDrafts["s1"] = "Continue and keep this draft."
    let operation = try BridgeSessionOperations.reply(sessionID: "s1", text: "Continue", hasQuestion: false, capabilities: host.capabilities)
    let sending = Task { await host.perform(operation, slot: "session:s1", consumesReplyDraft: true) }
    try await awaitDraftState { await fixture.isPending }
    await fixture.finish(outcome)
    await sending.value
    #expect(host.replyDrafts["s1"] == "Continue and keep this draft.")
}

@MainActor @Test(arguments: ["A replacement draft", "Cafe\u{301}"])
func deliveredReplyLeavesAChangedOrMerelyCanonicallyEquivalentDraft(draft: String) async throws {
    let fixture = ReplyDraftHost()
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    host.replyDrafts["s1"] = draft
    let operation = try BridgeSessionOperations.reply(sessionID: "s1", text: "Café", hasQuestion: false, capabilities: host.capabilities)
    await host.perform(operation, slot: "session:s1", consumesReplyDraft: true)
    #expect(host.replyDrafts["s1"]?.utf8.elementsEqual(draft.utf8) == true)
}

@MainActor @Test(arguments: ["queued", "unconfirmed"])
func replyReceiptsSettleWithoutReplayAndLeaveTheSessionAvailable(outcome: String) async throws {
    let fixture = ReplyDraftHost(.held)
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    let slot = "session:s1"
    let file = UUID(), later = UUID()
    let operation = try BridgeSessionOperations.reply(sessionID: "s1", text: "Continue", attachments: [file], hasQuestion: false, capabilities: host.capabilities)
    host.attachmentDrafts["s1"] = [(file, "sent.txt")]
    host.replyDrafts["s1"] = "Continue"
    let sending = Task { await host.perform(operation, slot: slot, consumesReplyDraft: true) }
    try await awaitDraftState { await fixture.isPending }
    host.replyDrafts["s1", default: ""] += " More"
    host.attachmentDrafts["s1", default: []].append((later, "later.txt"))
    await fixture.finish(outcome)
    await sending.value
    let receipt = try #require(host.attempts[slot])
    #expect(!receipt.uncertain)
    #expect(!receipt.canRetry)
    #expect(host.replyDrafts["s1"] == (outcome == "queued" ? "More" : "Continue More"))
    #expect(host.repeatsUnconfirmedReply("Continue More", sessionID: "s1") == (outcome == "unconfirmed"))
    #expect(!host.repeatsUnconfirmedReply("Different", sessionID: "s1"))
    #expect(host.attachmentDrafts["s1"]?.map(\.0) == [later])
    await host.retry(slot)
    #expect(await fixture.replyRequests.count == 1)
    let answer = BridgeOperation(op: "session.answer", data: ["id": .string("s1"), "question": .string("q1")], requestID: UUID())
    await host.perform(answer, slot: slot)
    #expect(host.attempts[slot]?.operation == answer)
    #expect(host.repeatsUnconfirmedReply("Continue More", sessionID: "s1") == (outcome == "unconfirmed"))
    #expect(!host.repeatsUnconfirmedReply("Continue More", sessionID: "s2"))
    let next = try BridgeSessionOperations.reply(sessionID: "s1", text: "Different", hasQuestion: false, capabilities: host.capabilities)
    await host.perform(next, slot: slot)
    #expect(await fixture.replyRequests.last?.data["request"] == next.data["request"])
}

@MainActor @Test func stopSerializesWithAnActiveReplyButKeepsAnUncertainReceiptIntact() async throws {
    let fixture = ReplyDraftHost(.held)
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    let reply = try BridgeSessionOperations.reply(sessionID: "s1", text: "First", hasQuestion: false, capabilities: host.capabilities)
    let stop = try BridgeSessionOperations.stop(sessionID: "s1", capabilities: host.capabilities)
    let sending = Task { await host.perform(reply, slot: "session:s1") }
    try await awaitDraftState { await fixture.isPending }
    let pending = try #require(host.attempts["session:s1"])
    #expect(!host.clearAttempt("session:s1", matching: pending))
    #expect(host.blockedByOtherAction(stop))
    await fixture.finish("future")
    await sending.value
    let receipt = try #require(host.attempts["session:s1"])
    #expect(receipt.uncertain)
    #expect(!host.blockedByOtherAction(stop))
    let stopping = Task { await host.perform(stop, slot: "stop:s1") }
    try await awaitDraftState { await fixture.isPending }
    #expect(host.blockedByOtherAction(reply))
    let other = try BridgeSessionOperations.reply(sessionID: "s2", text: "Other", hasQuestion: false, capabilities: host.capabilities)
    #expect(!host.blockedByOtherAction(other))
    await fixture.finish("busy")
    await stopping.value
    #expect(host.attempts["stop:s1"]?.operation == stop)
    #expect(host.attempts["session:s1"]?.operation == reply)
    let different = MutationAttempt(operation: reply, hostInstance: host.instance, consumesReplyDraft: false)
    #expect(!host.clearAttempt("session:s1", matching: different))
    #expect(host.clearAttempt("session:s1", matching: receipt))
    #expect(!host.blockedByOtherAction(reply))
    #expect(await fixture.replyRequests.count == 1)
}

@MainActor @Test func aStopCannotUseAnotherSessionsReceiptSlot() async throws {
    let host = try await connectedDraftHost(ReplyDraftHost())
    defer { host.stop() }
    let stop = try BridgeSessionOperations.stop(sessionID: "s1", capabilities: host.capabilities)
    await host.perform(stop, slot: "stop:s2")
    #expect(host.attempts["stop:s2"] == nil)
}

@MainActor @Test func lostLaunchUnlocksOnlyAfterExplicitDismissalWhenRetryIsUnavailable() async throws {
    let first = ReplyDraftHost(.loseFirst)
    let host = try await connectedDraftHost(first)
    defer { host.stop() }
    let launch = BridgeOperation(op: "session.launch", requestID: UUID())
    await host.perform(launch, slot: "launch")
    let receipt = try #require(host.attempts["launch"])
    #expect(receipt.canRetry)
    #expect(!receipt.canDismiss(liveInstance: nil, at: receipt.retryDeadline - .seconds(1)))
    #expect(receipt.canDismiss(liveInstance: host.instance, at: receipt.retryDeadline))
    #expect(!host.clearAttempt("launch", matching: receipt))
    let second = ReplyDraftHost(.loseFirst, instance: "run-2")
    host.reconnect { await second.transport() }
    try await awaitDraftState { host.isLive && host.instance == "run-2" }
    await host.retry("launch", matching: receipt)
    let next = BridgeOperation(op: "session.launch", requestID: UUID())
    await host.perform(next, slot: "launch")
    #expect(host.clearAttempt("launch", matching: receipt))
    #expect(await second.launches == 0)
    await host.perform(next, slot: "launch")
    #expect(!host.clearAttempt("launch", matching: receipt))
    #expect(host.attempts["launch"]?.operation == next)
    #expect(await second.launches == 1)
}

@Test func inboxQueueReceiptsDoNotPromiseTypingAndQueuedStagesAreNotAcceptance() {
    var receipt = MutationAttempt(operation: .init(op: "session.reply"), hostInstance: "fixture", consumesReplyDraft: false)
    receipt.result = .object(["outcome": .string("queued"), "reason": .string("inbox:provider-admitted")])
    #expect(receipt.queuedReplyMessage == "Queued, delivered to its inbox.")
    receipt.result = .object(["outcome": .string("unconfirmed"), "stage": .string("queued")])
    #expect(receipt.queuedReplyMessage == nil)
}
