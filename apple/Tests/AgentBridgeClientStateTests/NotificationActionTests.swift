import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import Testing
import UserNotifications

private let actionCaps: Set<String> = ["sessions.read", "sessions.answer", "sessions.approve", "sessions.reply"]
private func actionSession(questionID: String? = "q", message: String = "Continue?", version: String = "v1", response: String = "Finished", kind: String = "question", allowOther: Bool = false, extraField: Bool = false) -> JSONValue {
    var data: [String: JSONValue] = ["id": .string("s"), "title": .string("Private session"), "agent": .string("copilot"),
                                     "status": .string(questionID == nil ? "idle" : "waiting"), "updatedAt": .string(version), "activity": .object(["response": .string(response)])]
    if let questionID {
        var fields: [JSONValue] = [.object(["name": .string("decision"), "type": .string("choice"), "allowOther": .bool(allowOther),
                                            "options": .array([.object(["value": .string("approve"), "label": .string("Approve")]), .object(["value": .string("deny"), "label": .string("Deny")])])])]
        if extraField {
            fields.append(.object(["name": .string("details"), "type": .string("text")]))
        }
        data["question"] = .object(["id": .string(questionID), "message": .string(message), "kind": .string(kind), "fields": .array(fields)])
    }
    return .object(data)
}

private func actionNotice(_ raw: JSONValue = actionSession(), previews: Bool = true, capabilities: Set<String> = actionCaps) throws -> BridgeSessionNotice {
    let session = try #require(BridgeSession(json: raw))
    let before = try session.question == nil ? [#require(BridgeSession(json: .object(["id": .string("s"), "agent": .string("copilot"), "status": .string("working")])))] : []
    return try #require(BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: before, after: [session], showPreviews: previews, capabilities: capabilities).notices.first)
}

private func actionRequest(_ notice: BridgeSessionNotice, text: String? = nil) throws -> BridgeNoticeActionRequest {
    try .init(notice: notice, action: #require(notice.actions.first), scope: "account-one", text: text, requestID: UUID())
}

@Test func notificationChoicesRequirePreviewsAndRejectFullFormsOtherAndDisabledApprovals() throws {
    #expect(try actionNotice(previews: false).actions.isEmpty)
    #expect(try actionNotice(capabilities: ["sessions.read", "sessions.approve"]).actions.isEmpty)
    #expect(try actionNotice(actionSession(allowOther: true)).actions.isEmpty)
    #expect(try actionNotice(actionSession(extraField: true)).actions.isEmpty)
    #expect(try actionNotice(actionSession(message: String(repeating: "long ", count: 100))).actions.isEmpty)
    #expect(try actionNotice().actions.map(\.title) == ["Approve", "Deny"])
    #expect(try actionNotice(actionSession(kind: "question")).actions.count == 2)
    #expect(try actionNotice(actionSession(questionID: nil), previews: false).actions.map(\.title) == ["Reply"])
}

@Test func approvalNotificationsOfferNoApproveOrDenyAndOnlyOpenTheCard() throws {
    let notice = try actionNotice(actionSession(kind: "approval"))
    #expect(notice.actions.isEmpty)
    var registry = BridgeNoticeActionRegistry()
    registry.register(notice, scope: "account-one")
    #expect(registry.bindings.isEmpty)
}

@Test func aStaleApproveOrDenyActionFromAnOlderBuildNeverDecidesAnApproval() throws {
    let base = try actionNotice()
    let approval = try #require(BridgeSession(json: actionSession(kind: "approval")))
    let stale = BridgeSessionNotice(id: base.id, machineID: base.machineID, sessionID: base.sessionID, questionID: base.questionID, version: base.version,
                                    kind: base.kind, title: base.title, body: base.body, sessionVersion: base.sessionVersion,
                                    questionSnapshot: approval.question, actions: base.actions)
    for action in stale.actions {
        let request = BridgeNoticeActionRequest(notice: stale, action: action, scope: "account-one", text: nil, requestID: UUID())
        #expect(throws: BridgeOperationError.self) { try BridgeNotificationActions.operation(request, current: approval, scope: "account-one", capabilities: actionCaps, isLive: true) }
    }
}

@Test func notificationOperationBindsTheWholeQuestionAccountSessionVersionAndCapabilities() throws {
    let notice = try actionNotice()
    let request = try actionRequest(notice)
    let current = try #require(BridgeSession(json: actionSession()))
    let operation = try BridgeNotificationActions.operation(request, current: current, scope: "account-one", capabilities: actionCaps, isLive: true)
    #expect(operation.op == "session.answer")
    #expect(operation.requestID == request.requestID)
    #expect(operation.data["question"] == .string("q"))
    for raw in [actionSession(questionID: "replacement"), actionSession(message: "Different permission"), actionSession(version: "v2")] {
        let changed = try #require(BridgeSession(json: raw))
        #expect(throws: BridgeOperationError.self) { try BridgeNotificationActions.operation(request, current: changed, scope: "account-one", capabilities: actionCaps, isLive: true) }
    }
    #expect(throws: BridgeOperationError.self) { try BridgeNotificationActions.operation(request, current: current, scope: "other-account", capabilities: actionCaps, isLive: true) }
    #expect(throws: BridgeOperationError.self) { try BridgeNotificationActions.operation(request, current: current, scope: "account-one", capabilities: actionCaps, isLive: false) }
    #expect(throws: BridgeOperationError.self) { try BridgeNotificationActions.operation(request, current: current, scope: "account-one", capabilities: ["sessions.read", "sessions.approve"], isLive: true) }
}

@Test func notificationRepliesRequireTheSameFinishedTurnAndNonemptyText() throws {
    let notice = try actionNotice(actionSession(questionID: nil))
    let request = try actionRequest(notice, text: "Continue")
    let current = try #require(BridgeSession(json: actionSession(questionID: nil)))
    #expect(try BridgeNotificationActions.operation(request, current: current, scope: "account-one", capabilities: actionCaps, isLive: true).op == "session.reply")
    for raw in [actionSession(), actionSession(questionID: nil, version: "v2"), actionSession(questionID: nil, response: "Next turn")] {
        let changed = try #require(BridgeSession(json: raw))
        #expect(throws: BridgeOperationError.self) { try BridgeNotificationActions.operation(request, current: changed, scope: "account-one", capabilities: actionCaps, isLive: true) }
    }
    let blank = try actionRequest(notice, text: " ")
    #expect(throws: BridgeOperationError.self) { try BridgeNotificationActions.operation(blank, current: current, scope: "account-one", capabilities: actionCaps, isLive: true) }
}

@Test func notificationTokensCannotBeReplayedRecreatedOrCarriedIntoAnotherAccount() throws {
    let notice = try actionNotice()
    var registry = BridgeNoticeActionRegistry()
    registry.register(notice, scope: "account-one")
    let first = try #require(registry.bindings[notice.id])
    #expect(registry.consume(identifier: notice.id, token: UUID().uuidString, machine: "m", session: "s", action: "choice.0", text: nil) == nil)
    #expect(registry.consume(identifier: notice.id, token: first.token.uuidString, machine: "other", session: "s", action: "choice.0", text: nil) == nil)
    let consumed = registry.consume(identifier: notice.id, token: first.token.uuidString, machine: "m", session: "s", action: "choice.0", text: nil)
    let press = try #require(consumed)
    #expect(press.requestID == first.requestID)
    #expect(registry.consume(identifier: notice.id, token: first.token.uuidString, machine: "m", session: "s", action: "choice.0", text: nil) == nil)
    registry.register(notice, scope: "account-two")
    #expect(registry.consume(identifier: notice.id, token: first.token.uuidString, machine: "m", session: "s", action: "choice.0", text: nil) == nil)
    registry.remove(notice.id)
    #expect(registry.bindings.isEmpty)
}

@MainActor @Test func nativeNotificationActionsRequireForegroundAndUnlockAndUseTextInputForReplies() throws {
    let category = try BridgeNotificationManager.category(notice: actionNotice(), token: UUID())
    #expect(category.actions.allSatisfy { $0.options.contains(.foreground) && $0.options.contains(.authenticationRequired) })
    let reply = try BridgeNotificationManager.category(notice: actionNotice(actionSession(questionID: nil)), token: UUID())
    #expect(reply.actions.first is UNTextInputNotificationAction)
}

private actor NoticeHost {
    let stream = AsyncThrowingStream<BridgeEnvelope, any Error>.makeStream()
    var fresh: JSONValue
    let initial: JSONValue
    var holdGet: Bool
    let outcome: String
    private(set) var operations: [BridgeRequest] = []
    private var gate: CheckedContinuation<Void, Never>?
    init(fresh: JSONValue = actionSession(), initial: JSONValue = actionSession(), holdGet: Bool = false, outcome: String = "delivered") {
        self.fresh = fresh; self.initial = initial; self.holdGet = holdGet; self.outcome = outcome
    }

    func connection() -> HostTransport {
        HostTransport(messages: stream.stream, send: { request, _ in try await self.send(request) }, close: { await self.close() }, peerKey: nil)
    }

    func close() {
        stream.continuation.finish(throwing: RelayError.disconnected)
    }

    func release() {
        gate?.resume(); gate = nil
    }

    func send(_ request: BridgeRequest) async throws -> BridgeEnvelope {
        operations.append(request)
        let result: JSONValue
        switch request.op {
        case "hello": result = .object(["protocol": .number(1), "capabilities": .array(actionCaps.map(JSONValue.string)), "machine": .object(["id": .string("m"), "instance": .string("run")])])
        case "session.get":
            if holdGet {
                await withCheckedContinuation { gate = $0 }
            }
            result = fresh
        case "session.answer", "session.reply": result = .object(["outcome": .string(outcome)])
        default: result = .object([:])
        }
        let response = try envelope(["re": .number(Double(request.id)), "ok": .bool(true), "result": result])
        stream.continuation.yield(response)
        if request.op == "sessions.subscribe" {
            try stream.continuation.yield(envelope(["ev": .string("session.upsert"), "seq": .number(1), "data": initial]))
            try stream.continuation.yield(envelope(["ev": .string("sessions.synced"), "seq": .number(2), "data": .object([:])]))
        }
        return response
    }

    private func envelope(_ value: [String: JSONValue]) throws -> BridgeEnvelope {
        try JSONDecoder().decode(BridgeEnvelope.self, from: JSONEncoder().encode(JSONValue.object(value)))
    }
}

@MainActor private func awaitNotice(_ condition: @MainActor () async -> Bool) async throws {
    for _ in 0 ..< 200 {
        if await condition() {
            return
        }; try await Task.sleep(for: .milliseconds(5))
    }
    throw RelayError.timeout
}

@MainActor @Test func notificationDeliveryChecksTheHostThenUsesTheOriginalPressIdentity() async throws {
    let fixture = NoticeHost()
    let host = HostStore(id: "m", name: "Mac", isLocal: false) { await fixture.connection() }
    defer { host.stop() }; host.start()
    try await awaitNotice { host.isLive }
    let request = try actionRequest(actionNotice())
    let result = await BridgeNotificationDelivery.perform(request, host: host, scope: "account-one") { true }
    #expect(result == "Delivered.")
    let operations = await fixture.operations
    #expect(operations.suffix(2).map(\.op) == ["session.get", "session.answer"])
    #expect(operations.last?.data["request"] == .string(request.requestID.uuidString.lowercased()))
}

@MainActor @Test func notificationDeliveryRejectsAChangedFreshQuestionWithoutSending() async throws {
    let fixture = NoticeHost(fresh: actionSession(questionID: "replacement"))
    let host = HostStore(id: "m", name: "Mac", isLocal: false) { await fixture.connection() }
    defer { host.stop() }; host.start()
    try await awaitNotice { host.isLive }
    let result = try await BridgeNotificationDelivery.perform(actionRequest(actionNotice()), host: host, scope: "account-one") { true }
    #expect(result.hasPrefix("Not sent"))
    #expect(await fixture.operations.filter { $0.op == "session.answer" }.isEmpty)
}

@MainActor @Test func notificationDeliveryDoesNotQueueAnActionWhenAccountChangesDuringFreshRead() async throws {
    let fixture = NoticeHost(holdGet: true)
    let host = HostStore(id: "m", name: "Mac", isLocal: false) { await fixture.connection() }
    defer { host.stop() }; host.start()
    try await awaitNotice { host.isLive }
    let request = try actionRequest(actionNotice())
    var current = true
    let sending = Task { await BridgeNotificationDelivery.perform(request, host: host, scope: "account-one") { current } }
    try await awaitNotice { await fixture.operations.contains { $0.op == "session.get" } }
    current = false
    await fixture.release()
    #expect(await sending.value.hasPrefix("Not sent"))
    #expect(await fixture.operations.filter { $0.op == "session.answer" }.isEmpty)
}

@MainActor @Test func notificationDeliveryReportsNotSentWhenAStopIntervenesDuringTheFreshRead() async throws {
    let fixture = NoticeHost(holdGet: true)
    let host = HostStore(id: "m", name: "Mac", isLocal: false) { await fixture.connection() }
    defer { host.stop() }; host.start()
    try await awaitNotice { host.isLive }
    let request = try actionRequest(actionNotice())
    let stop = try BridgeSessionOperations.stop(sessionID: "s", capabilities: ["sessions.stop"])
    let sending = Task { await BridgeNotificationDelivery.perform(request, host: host, scope: "account-one") { true } }
    try await awaitNotice { await fixture.operations.contains { $0.op == "session.get" } }
    // The fixture returns an empty stop result, leaving its outcome unknown.
    await host.perform(stop, slot: "stop:s")
    await fixture.release()
    #expect(await sending.value.hasPrefix("Not sent"))
    #expect(host.attempts["stop:s"]?.uncertain == true)
    #expect(host.attempts["session:s"] == nil)
    #expect(await fixture.operations.allSatisfy { $0.op != "session.answer" })
}

@MainActor @Test func notificationDeliveryNeverOverridesAnUncertainPressOrSendsWhileOffline() async throws {
    let fixture = NoticeHost(outcome: "unconfirmed")
    let host = HostStore(id: "m", name: "Mac", isLocal: false) { await fixture.connection() }
    defer { host.stop() }; host.start()
    try await awaitNotice { host.isLive }
    let request = try actionRequest(actionNotice())
    let operation = try BridgeNotificationActions.operation(request, current: host.sessions[0], scope: "account-one", capabilities: actionCaps, isLive: true)
    await host.perform(operation, slot: "session:s")
    let before = await fixture.operations.count
    #expect(host.attempts["session:s"]?.uncertain == true)
    let blocked = try await BridgeNotificationDelivery.perform(actionRequest(actionNotice()), host: host, scope: "account-one") { true }
    #expect(blocked.hasPrefix("Not sent"))
    #expect(await fixture.operations.count == before)
    host.stop()
    let offline = await BridgeNotificationDelivery.perform(request, host: host, scope: "account-one") { true }
    #expect(offline.hasPrefix("Not sent"))
    #expect(await fixture.operations.count == before)
}

@MainActor @Test func notificationReplyDoesNotConsumeAMatchingSavedComposerDraft() async throws {
    let session = actionSession(questionID: nil)
    let fixture = NoticeHost(fresh: session, initial: session)
    let host = HostStore(id: "m", name: "Mac", isLocal: false) { await fixture.connection() }
    defer { host.stop() }; host.start()
    try await awaitNotice { host.isLive }
    host.replyDrafts["s"] = "Continue with tests"
    let request = try actionRequest(actionNotice(session), text: "Continue")
    let result = await BridgeNotificationDelivery.perform(request, host: host, scope: "account-one") { true }
    #expect(result == "Delivered.")
    #expect(host.replyDrafts["s"] == "Continue with tests")
    #expect(await fixture.operations.last?.data["text"] == .string("Continue"))
}

// #995: an unconfirmed answer or reply from a notification says #967's words, pointing at the
// conversation and never at the machine (#696).
@MainActor @Test func notificationAnswerNotConfirmedSaysCheckTheConversation() async throws {
    let fixture = NoticeHost(outcome: "unconfirmed")
    let host = HostStore(id: "m", name: "Mac", isLocal: false) { await fixture.connection() }
    defer { host.stop() }; host.start()
    try await awaitNotice { host.isLive }
    let result = try await BridgeNotificationDelivery.perform(actionRequest(actionNotice()), host: host, scope: "account-one") { true }
    #expect(result == "Sent, but not confirmed. Check the conversation.")
}

@MainActor @Test func notificationQueuedReplyReportsAcceptanceAndPreservesTheComposer() async throws {
    let session = actionSession(questionID: nil)
    let fixture = NoticeHost(fresh: session, initial: session, outcome: "queued")
    let host = HostStore(id: "m", name: "Mac", isLocal: false) { await fixture.connection() }
    defer { host.stop() }; host.start()
    try await awaitNotice { host.isLive }
    host.replyDrafts["s"] = "Continue"
    let result = try await BridgeNotificationDelivery.perform(actionRequest(actionNotice(session), text: "Continue"), host: host, scope: "account-one") { true }
    #expect(result == "Queued, will type when the session is ready.")
    #expect(host.replyDrafts["s"] == "Continue")
    #expect(host.attempts["session:s"]?.uncertain == false)
}

@MainActor @Test func notificationReplyNotConfirmedSaysCheckTheConversationBeforeSendingItAgain() async throws {
    let session = actionSession(questionID: nil)
    let fixture = NoticeHost(fresh: session, initial: session, outcome: "unconfirmed")
    let host = HostStore(id: "m", name: "Mac", isLocal: false) { await fixture.connection() }
    defer { host.stop() }; host.start()
    try await awaitNotice { host.isLive }
    let result = try await BridgeNotificationDelivery.perform(actionRequest(actionNotice(session), text: "Continue"), host: host, scope: "account-one") { true }
    #expect(result == "Sent, but not confirmed. Check the conversation before sending it again.")
}

@MainActor @Test func notificationTapRejectsMissingSessionsOtherMachinesAndCachedOfflineRows() async throws {
    let fixture = NoticeHost()
    let host = HostStore(id: "m", name: "Mac", isLocal: false) { await fixture.connection() }
    host.start()
    defer { host.stop() }
    try await awaitNotice { host.isLive }
    #expect(BridgeStore.notificationTarget(machineID: "m", sessionID: "s", hosts: [host])?.id == "m:s")
    #expect(BridgeStore.notificationTarget(machineID: "m", sessionID: "gone", hosts: [host]) == nil)
    #expect(BridgeStore.notificationTarget(machineID: "other", sessionID: "s", hosts: [host]) == nil)
    host.stop()
    #expect(!host.sessions.isEmpty)
    #expect(BridgeStore.notificationTarget(machineID: "m", sessionID: "s", hosts: [host]) == nil)
}

@MainActor @Test func notificationDisconnectDuringFreshReadPreservesOnlyTheUnsentInputForReview() async throws {
    let session = actionSession(questionID: nil)
    let fixture = NoticeHost(fresh: session, initial: session, holdGet: true)
    let host = HostStore(id: "m", name: "Mac", isLocal: false) { await fixture.connection() }
    host.start()
    defer { host.stop() }
    try await awaitNotice { host.isLive }
    host.replyDrafts["s"] = "Existing draft"
    let request = try actionRequest(actionNotice(session), text: "My unsent message")
    var feedback = BridgeNoticeFeedback()
    feedback.begin(request)
    let sending = Task {
        await BridgeNotificationDelivery.perform(request, host: host, scope: "account-one", onInterruptedRead: {
            feedback.interrupted(request)
        }) { true }
    }
    try await awaitNotice { await fixture.operations.contains { $0.op == "session.get" } }
    host.stop()
    await fixture.release()
    let result = await sending.value
    feedback.finish(request, result: result)
    #expect(result.hasPrefix("Not sent"))
    #expect(feedback.unsentResponse == "My unsent message")
    #expect(host.replyDrafts["s"] == "Existing draft")
    #expect(host.attempts.isEmpty)
    #expect(await fixture.operations.allSatisfy { $0.op != "session.reply" })
}

@MainActor @Test func notificationDisconnectAfterSendingNeverOffersAnUnsentResponse() async throws {
    let fixture = NoticeHost()
    let host = HostStore(id: "m", name: "Mac", isLocal: false) { await fixture.connection() }
    host.start()
    defer { host.stop() }
    try await awaitNotice { host.isLive }
    var current = true
    host.onMutationResult = { _, _ in current = false }
    let request = try actionRequest(actionNotice())
    let result = await BridgeNotificationDelivery.perform(request, host: host, scope: "account-one", onInterruptedRead: {
        Issue.record("The action already reached the host.")
    }) { current }
    #expect(result.hasPrefix("Delivery was not confirmed"))
    #expect(await fixture.operations.filter { $0.op == "session.answer" }.count == 1)
}

@Test func notificationResetAndNewerPressInvalidateOlderFeedback() throws {
    let first = try actionRequest(actionNotice())
    let second = try actionRequest(actionNotice())
    var feedback = BridgeNoticeFeedback()
    feedback.begin(first)
    feedback.interrupted(first)
    #expect(feedback.unsentResponse == first.action.title)
    feedback.begin(second)
    feedback.interrupted(first)
    feedback.finish(first, result: "Old receipt")
    #expect(feedback.unsentResponse == nil)
    #expect(feedback.status != "Old receipt")
    feedback = BridgeNoticeFeedback()
    feedback.interrupted(second)
    feedback.finish(second, result: "Late receipt")
    #expect(feedback.status == nil)
    #expect(feedback.unsentResponse == nil)
}
