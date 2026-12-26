import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import Testing

private actor ReplyDraftHost {
    enum Delivery { case immediate, held, loseFirst }
    let delivery: Delivery
    let instance: String
    private(set) var launches = 0
    let messages = AsyncThrowingStream<BridgeEnvelope, any Error>.makeStream()
    private(set) var replyRequests: [BridgeRequest] = []
    private var pending: CheckedContinuation<JSONValue, Never>?
    private var sequence = 0

    init(_ delivery: Delivery = .immediate, instance: String = "run-1") {
        self.delivery = delivery
        self.instance = instance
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

    func finish(_ outcome: String = "delivered", reason: String? = nil) {
        var result: [String: JSONValue] = ["outcome": .string(outcome)]
        result["reason"] = reason.map(JSONValue.string)
        pending?.resume(returning: .object(result))
        pending = nil
    }

    func askQuestion() throws {
        try event("session.upsert", data: .object([
            "id": .string("s1"), "agent": .string("codex"), "status": .string("waiting"),
            "question": .object(["id": .string("q1"), "kind": .string("form"), "message": .string("Continue?")]),
        ]))
    }

    private func send(_ request: BridgeRequest) async throws -> BridgeEnvelope {
        let result: JSONValue
        switch request.op {
        case "hello":
            result = .object([
                "protocol": .number(1),
                "capabilities": .array(["sessions.read", "sessions.reply", "sessions.answer", "sessions.stop", "sessions.launch", "sessions.attach"].map(JSONValue.string)),
                "machine": .object(["id": .string("fixture"), "name": .string("Fixture"), "instance": .string(instance)]),
            ])
        case "session.launch":
            launches += 1
            if delivery == .loseFirst, launches == 1 { throw RelayError.timeout }
            result = .object(["outcome": .string("started")])
        case "session.stop" where delivery == .held:
            result = await withCheckedContinuation { pending = $0 }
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

@MainActor private func connectedDraftHost(_ fixture: ReplyDraftHost, marks: UserDefaults? = nil) async throws -> HostStore {
    let host = HostStore(id: "fixture", name: "Fixture", isLocal: false, replyMarks: marks) { await fixture.transport() }
    host.start()
    try await awaitDraftState { host.isLive && host.sessions.count == 1 }
    return host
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

@MainActor private func freshMarks() throws -> UserDefaults {
    try #require(UserDefaults(suiteName: "ReplyDraftTests.\(UUID().uuidString)"))
}

@MainActor private func sendReply(_ text: String, outcome: String, reason: String? = nil, host: HostStore, fixture: ReplyDraftHost) async throws {
    host.replyDrafts["s1"] = text
    let operation = try BridgeSessionOperations.reply(sessionID: "s1", text: text, hasQuestion: false, capabilities: host.capabilities)
    let sending = Task { await host.perform(operation, slot: "session:s1", consumesReplyDraft: true) }
    try await awaitDraftState { await fixture.isPending }
    await fixture.finish(outcome, reason: reason)
    await sending.value
}

@MainActor @Test func refusedReplyKeepsItsDraftAndReasonWithoutATerminalMark() async throws {
    let marks = try freshMarks()
    let fixture = ReplyDraftHost(.held)
    let host = try await connectedDraftHost(fixture, marks: marks)
    defer { host.stop() }
    try await sendReply("Continue", outcome: "refused", reason: "The input box holds a draft.", host: host, fixture: fixture)
    #expect(host.replyDrafts["s1"] == "Continue")
    #expect(host.attempts["session:s1"]?.result?["reason"]?.string == "The input box holds a draft.")
    #expect(host.unconfirmedReplies["s1"] == nil)
    let relaunched = HostStore(id: "fixture", name: "Fixture", isLocal: false, replyMarks: marks) { await fixture.transport() }
    #expect(relaunched.unconfirmedReplies.isEmpty)
}

@MainActor @Test func unconfirmedReplySurvivesRelaunchAsOneTerminalStateAndIsNeverResent() async throws {
    let marks = try freshMarks()
    let first = ReplyDraftHost(.held)
    let host = try await connectedDraftHost(first, marks: marks)
    try await sendReply("Continue", outcome: "unconfirmed", reason: "Enter was not confirmed.", host: host, fixture: first)
    host.stop()

    let second = ReplyDraftHost(instance: "run-2")
    let relaunched = try await connectedDraftHost(second, marks: marks)
    defer { relaunched.stop() }
    let mark = try #require(relaunched.unconfirmedReplies["s1"])
    #expect(mark.reason == "Enter was not confirmed.")
    #expect(relaunched.attempts.isEmpty)
    #expect(relaunched.repeatsUnconfirmedReply("Continue", sessionID: "s1"))
    #expect(!relaunched.repeatsUnconfirmedReply("Different", sessionID: "s1"))
    let encoded = try JSONEncoder().encode(mark)
    #expect(String(decoding: encoded, as: UTF8.self).contains("Continue") == false)
    try await Task.sleep(for: .milliseconds(50))
    #expect(await second.replyRequests.isEmpty)
}

@MainActor @Test func newSendAfterARelaunchedUnconfirmedReplySendsTheNewTextOnceAndClearsTheMark() async throws {
    let marks = try freshMarks()
    let first = ReplyDraftHost(.held)
    let host = try await connectedDraftHost(first, marks: marks)
    try await sendReply("Continue", outcome: "unconfirmed", host: host, fixture: first)
    host.stop()

    let second = ReplyDraftHost(instance: "run-2")
    let relaunched = try await connectedDraftHost(second, marks: marks)
    defer { relaunched.stop() }
    let next = try BridgeSessionOperations.reply(sessionID: "s1", text: "Different", hasQuestion: false, capabilities: relaunched.capabilities)
    await relaunched.perform(next, slot: "session:s1", consumesReplyDraft: true)
    let requests = await second.replyRequests
    #expect(requests.count == 1)
    #expect(requests.first?.data["text"]?.string == "Different")
    #expect(requests.first?.data["request"] == next.data["request"])
    #expect(relaunched.unconfirmedReplies["s1"] == nil)
    let again = HostStore(id: "fixture", name: "Fixture", isLocal: false, replyMarks: marks) { await second.transport() }
    #expect(again.unconfirmedReplies.isEmpty)
}

// #8944: a notification reply is not the composer's, so it leaves the draft and attachments alone,
// but its receipt still sets the repeat warning (unconfirmed) and clears it (delivered).
@MainActor @Test func notificationReplyReceiptsUpdateTheUnconfirmedMarkWithoutTouchingTheComposer() async throws {
    let fixture = ReplyDraftHost(.held)
    let host = try await connectedDraftHost(fixture)
    defer { host.stop() }
    let file = UUID()
    host.replyDrafts["s1"] = "Continue and keep typing"
    host.attachmentDrafts["s1"] = [(file, "draft.txt")]
    let notified = try BridgeSessionOperations.reply(sessionID: "s1", text: "Continue", hasQuestion: false,
                                                     capabilities: host.capabilities, requestID: UUID())
    let sending = Task { await host.perform(notified, slot: "session:s1") }
    try await awaitDraftState { await fixture.isPending }
    await fixture.finish("unconfirmed", reason: "Enter was not confirmed.")
    await sending.value
    #expect(host.repeatsUnconfirmedReply("Continue", sessionID: "s1"))
    #expect(host.unconfirmedReplies["s1"]?.reason == "Enter was not confirmed.")
    #expect(host.replyDrafts["s1"] == "Continue and keep typing")
    #expect(host.attachmentDrafts["s1"]?.map(\.0) == [file])

    let delivered = try BridgeSessionOperations.reply(sessionID: "s1", text: "Different", hasQuestion: false,
                                                      capabilities: host.capabilities, requestID: UUID())
    await host.perform(delivered, slot: "session:s1")
    #expect(host.unconfirmedReplies["s1"] == nil)
    #expect(host.replyDrafts["s1"] == "Continue and keep typing")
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
