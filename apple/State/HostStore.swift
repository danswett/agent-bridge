import AgentBridgeAppleCore
import CryptoKit
import Foundation
import Observation

struct HostTransport: Sendable {
    let messages: AsyncThrowingStream<BridgeEnvelope, any Error>
    let send: @Sendable (BridgeRequest, Duration) async throws -> BridgeEnvelope
    let close: @Sendable () async -> Void
    let peerKey: Data?
}

struct MutationAttempt {
    let operation: BridgeOperation
    let hostInstance: String
    // Notification text is a separate draft, even when it matches the saved composer.
    // Retain the origin on the attempt so an explicit retry has the same cleanup intent.
    let consumesReplyDraft: Bool
    let firstSentAt = ContinuousClock.now
    var isSending = true
    var result: JSONValue?
    var error: String?
    var retryDeadline: ContinuousClock.Instant {
        let limit: Duration = operation.op == "launch.trust.answer" ? .seconds(4 * 60) : operation.data["transfer"] == nil ? .seconds(9 * 60) : .seconds(20 * 60)
        return firstSentAt.advanced(by: limit)
    }

    var canRetry: Bool {
        uncertain && result == nil && ContinuousClock.now < retryDeadline
    }

    func canDismiss(liveInstance: String?, at now: ContinuousClock.Instant = .now) -> Bool {
        guard uncertain, ["session.reply", "session.answer", "session.stop", "session.launch"].contains(operation.op) else { return false }
        // An offline machine may still come back with the same request memory.
        return result != nil || now >= retryDeadline || (liveInstance != nil && liveInstance != hostInstance)
    }

    var delivery: BridgeDeliveryResult? {
        guard let result, operation.op == "session.reply" || operation.op == "session.answer" else { return nil }
        return BridgeDeliveryResult(json: result, isReply: operation.op == "session.reply")
    }

    var queuedReplyMessage: String? {
        guard operation.op == "session.reply", result?["outcome"]?.string == "queued" else { return nil }
        return result?["reason"]?.string?.hasPrefix("inbox:") == true
            ? "Queued, delivered to its inbox."
            : "Queued, will type when the session is ready."
    }

    var submittedFiles: Set<UUID> {
        Set(operation.data["attachments"]?.array?.compactMap { $0["id"]?.string.flatMap(UUID.init(uuidString:)) } ?? [])
    }

    var uncertain: Bool {
        guard !isSending else { return false }
        let known: Set<String> = switch operation.op {
        case "session.answer": ["delivered", "stale", "busy", "refused"]
        case "session.reply": ["delivered", "queued", "unconfirmed", "stale", "busy", "refused"]
        case "session.stop": ["ended", "confirm", "stale", "busy", "refused", "failed"]
        case "session.launch": ["started", "failed", "busy", "refused"]
        case "launch.trust.answer": ["started", "declined", "refused"]
        case "update.check", "update.install": ["accepted", "refused"]
        default: []
        }
        return !known.contains(result?["outcome"]?.string ?? "")
    }
}

@MainActor @Observable
final class HostStore: Identifiable {
    let id: String
    let isLocal: Bool
    var name: String
    private(set) var sessions: [BridgeSession] = []
    private(set) var endedSessions: [BridgeSession] = []
    private(set) var hello: JSONValue?
    private(set) var usage: JSONValue? {
        didSet {
            if oldValue != usage {
                onUsageChanged?(usage)
            }
        }
    }

    private(set) var update: JSONValue?
    private(set) var isLive = false
    private(set) var isConnecting = false
    private(set) var status = "Not connected"
    private(set) var discoveryHold: String?
    private(set) var connectionID = UUID() {
        didSet {
            // Automatic retries also replace the channel, even with the editor closed.
            for (key, files) in attachmentDrafts where !key.hasPrefix("launch:") && !files.isEmpty {
                needsReattachment.insert(key)
            }
            attachmentDrafts.removeAll()
        }
    }

    private(set) var needsReattachment = Set<String>()
    private(set) var attempts: [String: MutationAttempt] = [:]
    private(set) var replyQueues: [String: ReplyQueue] = [:]
    @ObservationIgnored private var queueReads: [String: UUID] = [:]
    var replyDrafts: [String: String] = [:]
    var attachmentDrafts: [String: [(UUID, String)]] = [:]
    var onSessionsChanged: (@MainActor ([BridgeSession], [BridgeSession], Bool) -> Void)?
    var onUsageChanged: (@MainActor (JSONValue?) -> Void)?
    var onDisconnected: (@MainActor () -> Void)?
    var onMutationResult: (@MainActor (BridgeOperation, JSONValue) -> Void)?

    @ObservationIgnored private var provider: @Sendable () async throws -> HostTransport
    @ObservationIgnored private var task: Task<Void, Never>?
    @ObservationIgnored private var refreshTask: Task<Void, Never>?
    @ObservationIgnored private var snapshotTimer: Task<Void, Never>?
    @ObservationIgnored private var transport: HostTransport?
    @ObservationIgnored private var generation = UUID()
    @ObservationIgnored private var nextID = 0
    private enum Report { case usage, update }
    /// Responses and subscription events share a wire-ordered stream. Applying a
    /// response from its awaiting task could overwrite a newer event (or vice versa).
    @ObservationIgnored private var reportRequests: [Int: Report] = [:]
    /// One receipt per session, like the retained mutation slot. A view reopening or a
    /// duplicate receipt must not erase a newly composed draft with the same text.
    @ObservationIgnored private var cleanedReplyRequests: [String: UUID] = [:]

    /// Answers and notification presses replace the session receipt. Keep the repeat
    /// warning with the composer without retaining a second copy of its text.
    @ObservationIgnored private var unconfirmedPrefixes: [String: (count: Int, digest: SHA256.Digest)] = [:]

    func repeatsUnconfirmedReply(_ text: String, sessionID: String) -> Bool {
        guard let prefix = unconfirmedPrefixes[sessionID], text.utf8.count >= prefix.count else { return false }
        return SHA256.hash(data: Data(text.utf8.prefix(prefix.count))) == prefix.digest
    }

    init(id: String, name: String, isLocal: Bool, provider: @escaping @Sendable () async throws -> HostTransport) {
        self.id = id
        self.name = name
        self.isLocal = isLocal
        self.provider = provider
    }

    var capabilities: Set<String> {
        Set(hello?["capabilities"]?.array?.compactMap(\.string) ?? [])
    }

    var readOnlyReason: String? {
        hello?["machine"]?["readOnly"]?.string
    }

    var instance: String {
        hello?["machine"]?["instance"]?.string ?? connectionID.uuidString
    }

    var peerKey: Data? {
        transport?.peerKey
    }

    /// A read-only reason wins over stale or contradictory advertised actions.
    /// Session/usage reads and push still work; update is withdrawn even for reads.
    private static let readOnlyBlockedCapabilities: Set<String> = [
        "sessions.answer", "sessions.reply", "sessions.approve", "sessions.stop",
        "sessions.attach", "sessions.attach.blob", "sessions.attach.direct", "sessions.launch",
        "sessions.transfer", "sessions.transfer.serve", "launch.trust", "update",
    ]

    func can(_ capability: String) -> Bool {
        isLive && capabilities.contains(capability)
            && (readOnlyReason == nil || !Self.readOnlyBlockedCapabilities.contains(capability))
    }

    var isRunning: Bool {
        task != nil
    }

    func reconnect(provider: @escaping @Sendable () async throws -> HostTransport) {
        self.provider = provider
        start()
    }

    func replyAttachments(for session: String, on connection: UUID) -> [(UUID, String)] {
        connection == connectionID ? attachmentDrafts[session] ?? [] : []
    }

    func setReplyAttachments(_ files: [(UUID, String)], for session: String, on connection: UUID) {
        guard connection == connectionID else { return }
        attachmentDrafts[session] = files.isEmpty ? nil : files
        if !files.isEmpty {
            needsReattachment.remove(session)
        }
    }

    /// Keep stop receipts separate so ending a session never loses a reply's retry identity.
    /// An in-flight action still serializes both slots, even for a notification or another window.
    func blockedByOtherAction(_ operation: BridgeOperation) -> Bool {
        guard let id = operation.data["id"]?.string else { return false }
        switch operation.op {
        case "session.stop": return attempts["session:\(id)"]?.isSending == true
        case "session.reply", "session.answer":
            let stop = attempts["stop:\(id)"]
            return stop?.isSending == true || stop?.uncertain == true
        default: return false
        }
    }

    func sendDraft(sessionID: String, connection: UUID, allowRepeat: Bool = false) throws {
        guard connection == connectionID, isLive else {
            throw BridgeOperationError("The connection changed. Check the session before sending.")
        }
        guard readOnlyReason == nil else { throw BridgeOperationError("This machine is read-only.") }
        guard let session = sessions.first(where: { $0.id == sessionID }), session.status != "ending" else {
            throw BridgeOperationError("This session is no longer available.")
        }
        let text = replyDrafts[sessionID] ?? ""
        guard allowRepeat || !repeatsUnconfirmedReply(text, sessionID: sessionID) else {
            throw BridgeOperationError("Check the conversation before sending the same text again.")
        }
        let operation = try BridgeSessionOperations.reply(
            sessionID: sessionID, text: text,
            attachments: attachmentDrafts[sessionID]?.map(\.0) ?? [],
            hasQuestion: session.question != nil, capabilities: capabilities
        )
        let slot = "session:\(sessionID)"
        guard reserve(operation, slot: slot, consumesReplyDraft: true) else {
            throw BridgeOperationError("Check the previous action before sending again.")
        }
        // Reserve before a second press can run. Delivery belongs to the host even
        // if the composer disappears or the user switches to another session.
        Task { await self.deliver(slot, onlyOn: connection) }
    }

    private func reserve(_ operation: BridgeOperation, slot: String, consumesReplyDraft: Bool) -> Bool {
        if operation.op == "session.stop" {
            guard let id = operation.data["id"]?.string, slot == "stop:\(id)" else { return false }
        }
        guard isLive, readOnlyReason == nil, attempts[slot]?.isSending != true, attempts[slot]?.uncertain != true,
              !blockedByOtherAction(operation) else { return false }
        attempts[slot] = MutationAttempt(operation: operation, hostInstance: instance, consumesReplyDraft: consumesReplyDraft)
        return true
    }

    func perform(_ operation: BridgeOperation, slot: String, consumesReplyDraft: Bool = false) async {
        guard reserve(operation, slot: slot, consumesReplyDraft: consumesReplyDraft) else { return }
        await deliver(slot)
    }

    func retry(_ slot: String, matching receipt: MutationAttempt? = nil) async {
        guard let attempt = attempts[slot], attempt.canRetry, !attempt.isSending,
              receipt == nil || receipt?.firstSentAt == attempt.firstSentAt, !blockedByOtherAction(attempt.operation),
              attempt.hostInstance == instance, isLive, readOnlyReason == nil else { return }
        attempts[slot]?.isSending = true
        attempts[slot]?.error = nil
        await deliver(slot)
    }

    func clearAttempt(_ slot: String, matching receipt: MutationAttempt) -> Bool {
        guard let current = attempts[slot], current.firstSentAt == receipt.firstSentAt,
              current.operation.requestID == receipt.operation.requestID,
              current.canDismiss(liveInstance: isLive ? instance : nil) else { return false }
        attempts.removeValue(forKey: slot)
        return true
    }

    func reconcileLaunchTrust(questionID: String, result: JSONValue) {
        guard attempts["launch"]?.result?["trust"]?["id"]?.string == questionID,
              let outcome = result["outcome"]?.string, ["started", "declined"].contains(outcome) else { return }
        var resolved: [String: JSONValue] = ["outcome": .string(outcome == "started" ? "started" : "failed")]
        resolved["session"] = result["session"]
        resolved["reason"] = result["reason"] ?? .string(outcome == "started" ? "Folder trusted and session started." : "Folder trust was declined.")
        attempts["launch"]?.result = .object(resolved)
        attempts["launch"]?.error = nil
    }

    private func deliver(_ slot: String, onlyOn connection: UUID? = nil) async {
        guard let attempt = attempts[slot] else { return }
        do {
            let timeout: Duration = attempt.operation.data["transfer"] != nil ? BridgeTransfer.timeout : .seconds(120)
            let result = try await call(attempt.operation.op, data: attempt.operation.data,
                                        timeout: timeout, onlyOn: connection, onlyTo: attempt.hostInstance)
            attempts[slot]?.result = result
            if attempt.operation.op == "session.reply", result["outcome"]?.string == "queued",
               let id = attempt.operation.requestID, let session = attempt.operation.data["id"]?.string,
               let text = attempt.operation.data["text"]?.string
            {
                queueReads[session] = nil
                replyQueues[session, default: ReplyQueue()].accept(id: id, text: text,
                                                                   inbox: result["reason"]?.string?.hasPrefix("inbox:") == true)
                reconcileQueue(session)
            }
            if attempt.consumesReplyDraft {
                cleanReplyDraft(attempt, result: result)
            }
            onMutationResult?(attempt.operation, result)
        } catch { attempts[slot]?.error = "Delivery was not confirmed. Check the session before trying again." }
        attempts[slot]?.isSending = false
    }

    func dismissQueueCopy(_ id: UUID, session: String) {
        replyQueues[session]?.dismiss(id)
    }

    func expandQueuedMessage(_ request: UUID, session: String) async throws {
        guard can("sessions.read"), sessions.contains(where: { $0.id == session }),
              replyQueues[session]?.messages.contains(where: { $0.id == request && $0.preview && $0.state == .pending }) == true
        else { throw RelayError.disconnected }
        let raw = try await call("session.get", data: ["id": .string(session), "include": .string("queue"),
                                                       "queueRequest": .string(request.uuidString.lowercased())],
                                 onlyOn: connectionID, onlyTo: instance)
        guard sessions.contains(where: { $0.id == session }) else { throw RelayError.disconnected }
        try replyQueues[session]?.expand(raw, session: session, request: request)
    }

    func reconcileQueue(_ id: String, history: [ConversationHistory.Turn] = []) {
        guard var queue = replyQueues[id], !queue.messages.isEmpty else { return }
        let before = queue.messages.count
        if let session = sessions.first(where: { $0.id == id }),
           ConversationHistory.sender(from: session.activity?["userMessageFrom"]) == nil,
           let prompt = session.activity?["userMessage"]?.string
        {
            queue.matchPrompt(prompt)
        }
        for turn in history where turn.sender == nil {
            if let prompt = turn.prompt { queue.matchPrompt(prompt) }
        }
        if queue.messages.count != before { replyQueues[id] = queue }
    }

    func refreshQueue(session id: String) async {
        guard isLive, can("sessions.read"), sessions.contains(where: { $0.id == id }) else { return }
        let token = UUID(), connection = connectionID, process = instance
        queueReads[id] = token
        defer { if queueReads[id] == token { queueReads[id] = nil } }
        func current() -> Bool {
            !Task.isCancelled && isLive && connectionID == connection && instance == process &&
                queueReads[id] == token && sessions.contains(where: { $0.id == id })
        }
        do {
            var snapshot = ReplyQueue.Snapshot()
            // Cap one refresh at five pages and never apply a half-read or stale cursor chain.
            for _ in 0 ..< 5 {
                var data: [String: JSONValue] = ["id": .string(id), "include": .string("queue")]
                if let next = snapshot.next { data["queueCursor"] = .string(next) }
                // Leaving a view must not cancel the shared encrypted transport.
                let raw = try await Task { @MainActor [data] in
                    try await self.call("session.get", data: data, onlyOn: connection, onlyTo: process)
                }.value
                guard current() else { return }
                try snapshot.append(raw, sessionID: id)
                if snapshot.next == nil { break }
            }
            replyQueues[id, default: ReplyQueue()].refresh(snapshot)
            reconcileQueue(id)
        } catch {
            guard current() else { return }
            replyQueues[id, default: ReplyQueue()].refresh(nil)
        }
    }

    private func cleanReplyDraft(_ attempt: MutationAttempt, result: JSONValue) {
        let operation = attempt.operation
        guard operation.op == "session.reply", let outcome = result["outcome"]?.string,
              ["delivered", "queued", "unconfirmed"].contains(outcome),
              let request = operation.requestID,
              operation.data["request"]?.string.flatMap(UUID.init(uuidString:)) == request,
              let sessionID = operation.data["id"]?.string else { return }
        let files = attempt.submittedFiles
        needsReattachment.remove(sessionID)
        attachmentDrafts[sessionID]?.removeAll { files.contains($0.0) }
        guard let sent = operation.data["text"]?.string, cleanedReplyRequests[sessionID] != request else { return }
        if outcome == "unconfirmed" {
            if !sent.isEmpty {
                unconfirmedPrefixes[sessionID] = (sent.utf8.count, SHA256.hash(data: Data(sent.utf8)))
            }
            return
        }
        if !sent.isEmpty { unconfirmedPrefixes[sessionID] = nil }
        cleanedReplyRequests[sessionID] = request
        // Keep everything appended while this request was pending. Compare the exact wire
        // prefix; Swift's canonically equivalent String comparison is too broad here.
        guard !sent.isEmpty, let draft = replyDrafts[sessionID], draft.utf8.starts(with: sent.utf8) else { return }
        let remaining = String(decoding: draft.utf8.dropFirst(sent.utf8.count), as: UTF8.self)
        replyDrafts[sessionID] = String(remaining.drop(while: \.isWhitespace))
    }

    func start() {
        stop()
        let token = generation
        isConnecting = true
        task = Task { await run(generation: token) }
    }

    func stop() {
        generation = UUID()
        connectionID = UUID()
        task?.cancel()
        task = nil
        refreshTask?.cancel()
        snapshotTimer?.cancel()
        let old = transport
        transport = nil
        reportRequests.removeAll()
        if let old {
            Task { await old.close() }
        }
        isLive = false
        isConnecting = false
        onDisconnected?()
        status = sessions.isEmpty ? "Not connected" : "Disconnected · last received sessions"
    }

    func call(_ op: String, data: [String: JSONValue] = [:], timeout: Duration = .seconds(15),
              onlyOn connection: UUID? = nil, onlyTo hostInstance: String? = nil) async throws -> JSONValue
    {
        guard isLive, let transport, connection == nil || connection == connectionID,
              hostInstance == nil || hostInstance == instance else { throw RelayError.disconnected }
        let token = connectionID
        let result = try await send(op, data: data, transport: transport, timeout: timeout)
        guard token == connectionID, isLive else {
            throw RelayError.refused("The connection changed before the result was confirmed. Check the session before trying again.")
        }
        return result
    }

    func refreshUsage() async {
        guard can("usage") else { return }
        let token = connectionID
        do { _ = try await call("usage.get", data: ["shared": .bool(capabilities.contains("usage.shared"))]) }
        catch {
            if token == connectionID {
                status = BridgeShownError.sentence(for: error)
            }
        }
    }

    private func allocate() -> Int {
        nextID += 1; return nextID
    }

    private func send(_ op: String, data: [String: JSONValue] = [:], transport: HostTransport,
                      timeout: Duration = .seconds(15)) async throws -> JSONValue
    {
        let id = allocate()
        let connection = connectionID
        switch op {
        case "usage.get", "usage.subscribe": reportRequests[id] = .usage
        case "update.get", "update.subscribe": reportRequests[id] = .update
        default: break
        }
        do {
            let response = try await transport.send(.init(id: id, op: op, data: data), timeout)
            guard response.ok == true else { throw RelayError.hostRefused }
            return response.result ?? .null
        } catch {
            // A previous connection's late failure must not remove a reused request ID.
            if connection == connectionID {
                reportRequests.removeValue(forKey: id)
            }
            throw error
        }
    }

    private func receiveReport(_ envelope: BridgeEnvelope) {
        if let id = envelope.re, let report = reportRequests.removeValue(forKey: id), envelope.ok == true {
            switch report {
            case .usage: usage = envelope.result
            case .update: update = envelope.result
            }
        }
        if envelope.ev == "usage.update" {
            usage = envelope.data
        }
        if envelope.ev == "update.state" {
            update = envelope.data
        }
    }

    /// A relay host's id is the device id its Noise key proves; hello's machine.id is only its
    /// claim. The store groups hosts, routes notification actions and picks "This Mac" for
    /// transfers by machine.id, so a host claiming another machine's id could stand in for it and
    /// receive commands the user signed for that machine (#260 review sec-260).
    private func checkIdentity(_ greeting: JSONValue) throws {
        guard isLocal || greeting["machine"]?["id"]?.string == id else {
            throw RelayError.refused("This host claims to be a different machine than its key proves.")
        }
    }

    private func run(generation token: UUID) async {
        var delay = 1
        while !Task.isCancelled, token == generation {
            var opened: HostTransport?
            do {
                isConnecting = true
                status = "Connecting…"
                let current = try await provider()
                opened = current
                try Task.checkCancellation()
                guard token == generation else { await current.close(); return }
                transport = current
                connectionID = UUID()
                let attempt = connectionID
                nextID = 0
                reportRequests.removeAll()
                let greeting = try await send("hello", transport: current)
                guard greeting["protocol"] == .number(1),
                      greeting["capabilities"]?.array?.contains(.string("sessions.read")) == true
                else {
                    throw RelayError.refused("This host does not offer compatible session access.")
                }
                try checkIdentity(greeting)
                try Task.checkCancellation()
                guard token == generation else { await current.close(); return }
                hello = greeting
                name = greeting["machine"]?["name"]?.string ?? name
                var state = SessionStore()
                var initialSnapshot = true
                try await subscribe(&state, transport: current, generation: token)
                if capabilities.contains("usage") {
                    do {
                        _ = try await send("usage.subscribe", data: ["shared": .bool(capabilities.contains("usage.shared"))], transport: current)
                    } catch RelayError.hostRefused {
                        // The reports are optional. The host can still serve the session feed.
                    }
                    guard token == generation else { await current.close(); return }
                }
                if capabilities.contains("update") {
                    do {
                        _ = try await send("update.subscribe", transport: current)
                    } catch RelayError.hostRefused {
                        // The reports are optional. The host can still serve the session feed.
                    }
                    guard token == generation else { await current.close(); return }
                }
                refreshTask = Task {
                    do {
                        while !Task.isCancelled {
                            try await Task.sleep(for: .seconds(10))
                            let refreshed = try await send("hello", transport: current)
                            guard token == generation, attempt == connectionID else { return }
                            try checkIdentity(refreshed)
                            hello = refreshed
                            if !capabilities.contains("usage") {
                                usage = nil
                            }
                            if !capabilities.contains("update") {
                                update = nil
                            }
                        }
                    } catch { await current.close() }
                }
                for try await envelope in current.messages {
                    try Task.checkCancellation()
                    guard token == generation, attempt == connectionID else { break }
                    if !state.receive(envelope) {
                        isLive = false
                        status = "Resynchronizing…"
                        try await subscribe(&state, transport: current, generation: token)
                        if capabilities.contains("usage") {
                            do {
                                _ = try await send("usage.subscribe", data: ["shared": .bool(capabilities.contains("usage.shared"))], transport: current)
                            } catch RelayError.hostRefused {
                                // The reports are optional. The host can still serve the session feed.
                            }
                            guard token == generation else { await current.close(); return }
                        }
                        if capabilities.contains("update") {
                            do {
                                _ = try await send("update.subscribe", transport: current)
                            } catch RelayError.hostRefused {
                                // The reports are optional. The host can still serve the session feed.
                            }
                            guard token == generation else { await current.close(); return }
                        }
                    } else {
                        receiveReport(envelope)
                    }
                    if state.isSynchronized {
                        snapshotTimer?.cancel()
                        isConnecting = false
                        isLive = true
                        delay = 1
                        let previous = sessions
                        let latest = state.orderedSessions
                        if previous != latest {
                            // Preserve a small, clearly ended group, never actionable.
                            let currentIDs = Set(latest.map(\.id))
                            needsReattachment.formIntersection(currentIDs)
                            let removed = previous.filter { !currentIDs.contains($0.id) }
                            endedSessions = Array((removed + endedSessions).filter { !currentIDs.contains($0.id) }.prefix(20))
                            sessions = latest
                        }
                        if previous != latest || initialSnapshot {
                            onSessionsChanged?(previous, latest, initialSnapshot)
                        }
                        initialSnapshot = false
                        discoveryHold = state.discoveryHold
                        status = "Live · \(sessions.count) sessions"
                    }
                }
                throw RelayError.disconnected
            } catch {
                if let opened {
                    await opened.close()
                }
                guard token == generation else { return }
                transport = nil
                reportRequests.removeAll()
                refreshTask?.cancel()
                snapshotTimer?.cancel()
                isLive = false
                isConnecting = false
                onDisconnected?()
                status = Task.isCancelled ? "Disconnected" : BridgeShownError.reconnectingStatus(for: error)
                connectionID = UUID()
            }
            do { try await Task.sleep(for: .seconds(delay)) } catch { return }
            delay = min(delay * 2, 15)
        }
    }

    private func subscribe(_ state: inout SessionStore, transport: HostTransport, generation token: UUID) async throws {
        let id = allocate()
        state.expectSubscription(id)
        let response = try await transport.send(.init(id: id, op: "sessions.subscribe"), .seconds(15))
        guard response.ok == true else { throw RelayError.hostRefused }
        try Task.checkCancellation()
        guard token == generation else { throw CancellationError() }
        status = "Synchronizing…"
        snapshotTimer?.cancel()
        snapshotTimer = Task {
            do { try await Task.sleep(for: .seconds(15)) } catch { return }
            guard token == generation else { return }
            await transport.close()
        }
    }
}
