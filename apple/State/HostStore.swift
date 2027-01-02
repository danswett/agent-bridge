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

/// A terminal unconfirmed reply: the length and SHA-256 of its exact UTF-8 text, never
/// the text itself, so a relaunch can warn before a repeat and show the outcome.
struct UnconfirmedReply: Codable, Equatable {
    let count: Int
    let digest: String
    let reason: String?
    let at: Double

    static func digest(_ data: Data) -> String {
        SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
    }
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
        firstSentAt.advanced(by: BridgeMutationRetry.limit(op: operation.op, data: operation.data))
    }

    var canRetry: Bool {
        uncertain && result == nil && ContinuousClock.now < retryDeadline
    }

    func canDismiss(liveInstance: String?, at now: ContinuousClock.Instant = .now) -> Bool {
        guard uncertain, ["session.reply", "session.answer", "session.stop", "session.launch"].contains(operation.op) else { return false }
        // An offline machine may still come back with the same request memory.
        return result != nil || now >= retryDeadline || (liveInstance != nil && liveInstance != hostInstance)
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
    private(set) var connectionID = UUID()
    private(set) var attempts: [String: MutationAttempt] = [:]
    var replyDrafts: [String: String] = [:]
    var attachmentDrafts: [String: [(UUID, String)]] = [:]
    var onSessionsChanged: (@MainActor ([BridgeSession], [BridgeSession], Bool) -> Void)?
    var onUsageChanged: (@MainActor (JSONValue?) -> Void)?
    var onDisconnected: (@MainActor () -> Void)?
    var onMutationResult: (@MainActor (BridgeOperation, JSONValue) -> Void)?

    @ObservationIgnored private var provider: @Sendable () async throws -> HostTransport
    @ObservationIgnored private var task: Task<Void, Never>?
    @ObservationIgnored private var refreshTask: Task<Void, Never>?
    @ObservationIgnored var now: @MainActor () -> ContinuousClock.Instant = { .now }
    @ObservationIgnored var sleep: @MainActor (Duration) async throws -> Void = { try await Task.sleep(for: $0) }
    @ObservationIgnored private var snapshotDeadline = ContinuousClock.now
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
    /// warning with the composer without retaining a second copy of its text. An
    /// unconfirmed reply is terminal (#5800): its mark survives a relaunch and is never
    /// resent; only a later delivered or queued reply to that session clears it.
    private(set) var unconfirmedReplies: [String: UnconfirmedReply] = [:]
    @ObservationIgnored private let replyMarks: UserDefaults?
    private static let markLimit = 64

    private var marksKey: String {
        "bridge.unconfirmedReplies.\(id)"
    }

    func repeatsUnconfirmedReply(_ text: String, sessionID: String) -> Bool {
        guard let prefix = unconfirmedReplies[sessionID], text.utf8.count >= prefix.count else { return false }
        return UnconfirmedReply.digest(Data(text.utf8.prefix(prefix.count))) == prefix.digest
    }

    init(id: String, name: String, isLocal: Bool, replyMarks: UserDefaults? = nil,
         provider: @escaping @Sendable () async throws -> HostTransport)
    {
        self.id = id
        self.name = name
        self.isLocal = isLocal
        self.replyMarks = replyMarks
        self.provider = provider
        if let data = replyMarks?.data(forKey: marksKey),
           let saved = try? JSONDecoder().decode([String: UnconfirmedReply].self, from: data)
        {
            unconfirmedReplies = saved
        }
    }

    private func markUnconfirmed(_ sessionID: String, _ mark: UnconfirmedReply?) {
        unconfirmedReplies[sessionID] = mark
        while unconfirmedReplies.count > Self.markLimit,
              let oldest = unconfirmedReplies.min(by: { $0.value.at < $1.value.at })?.key
        {
            unconfirmedReplies[oldest] = nil
        }
        guard let replyMarks else { return }
        if unconfirmedReplies.isEmpty {
            replyMarks.removeObject(forKey: marksKey)
        } else if let data = try? JSONEncoder().encode(unconfirmedReplies) {
            replyMarks.set(data, forKey: marksKey)
        }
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

    func perform(_ operation: BridgeOperation, slot: String, consumesReplyDraft: Bool = false) async {
        if operation.op == "session.stop" {
            guard let id = operation.data["id"]?.string, slot == "stop:\(id)" else { return }
        }
        guard isLive, readOnlyReason == nil, attempts[slot]?.isSending != true, attempts[slot]?.uncertain != true,
              !blockedByOtherAction(operation) else { return }
        attempts[slot] = MutationAttempt(operation: operation, hostInstance: instance, consumesReplyDraft: consumesReplyDraft)
        await deliver(slot)
    }

    func retry(_ slot: String, matching receipt: MutationAttempt? = nil) async {
        guard let attempt = attempts[slot], attempt.canRetry, !attempt.isSending,
              receipt == nil || receipt?.firstSentAt == attempt.firstSentAt, !blockedByOtherAction(attempt.operation),
              attempt.hostInstance == instance, isLive, readOnlyReason == nil else { return }
        attempts[slot]?.isSending = true
        attempts[slot]?.error = nil
        await deliver(slot, isRetry: true)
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

    private func deliver(_ slot: String, isRetry: Bool = false) async {
        guard let attempt = attempts[slot] else { return }
        do {
            let timeout: Duration = attempt.operation.data["transfer"] != nil ? BridgeTransfer.timeout : .seconds(120)
            let result = try await call(attempt.operation.op, data: attempt.operation.data,
                                        timeout: timeout, onlyTo: attempt.hostInstance)
            guard BridgeMutationRetry.settles(op: attempt.operation.op, data: attempt.operation.data, result: result, isRetry: isRetry) else {
                attempts[slot]?.error = "The clear's signature lapsed before delivery was confirmed. Check the session before trying again."
                attempts[slot]?.isSending = false
                return
            }
            attempts[slot]?.result = result
            settleReply(attempt, result: result)
            onMutationResult?(attempt.operation, result)
        } catch { attempts[slot]?.error = "Delivery was not confirmed. Check the session before trying again." }
        attempts[slot]?.isSending = false
    }

    /// Every reply receipt updates the repeat warning, a notification reply's too (#8944);
    /// only the composer's own reply clears its draft and attachments.
    private func settleReply(_ attempt: MutationAttempt, result: JSONValue) {
        let operation = attempt.operation
        guard operation.op == "session.reply", let outcome = result["outcome"]?.string,
              ["delivered", "queued", "unconfirmed"].contains(outcome),
              let request = operation.requestID,
              operation.data["request"]?.string.flatMap(UUID.init(uuidString:)) == request,
              let sessionID = operation.data["id"]?.string else { return }
        if attempt.consumesReplyDraft {
            let files = attempt.submittedFiles
            attachmentDrafts[sessionID]?.removeAll { files.contains($0.0) }
        }
        guard let sent = operation.data["text"]?.string, cleanedReplyRequests[sessionID] != request else { return }
        if outcome == "unconfirmed" {
            if !sent.isEmpty {
                markUnconfirmed(sessionID, UnconfirmedReply(count: sent.utf8.count, digest: UnconfirmedReply.digest(Data(sent.utf8)),
                                                            reason: result["reason"]?.string, at: Date().timeIntervalSince1970))
            }
            return
        }
        if !sent.isEmpty, unconfirmedReplies[sessionID] != nil { markUnconfirmed(sessionID, nil) }
        guard attempt.consumesReplyDraft else { return }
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
        attachmentDrafts = [:]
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
        var backoff = ReconnectBackoff(cap: ReconnectBackoff.hostCap)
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
                refreshTask = Task {
                    var missed = false
                    do {
                        while !Task.isCancelled {
                            try await sleep(.seconds(10))
                            guard !Task.isCancelled, token == generation, attempt == connectionID else { return }
                            let refreshed: JSONValue
                            do {
                                refreshed = try await send("hello", transport: current)
                                missed = false
                            } catch where Self.isRequestTimeout(error) && (!missed || !isLive) {
                                // A snapshot has its own inactivity limit. Once live, two
                                // consecutive missed refreshes still detect a silent host.
                                missed = isLive
                                continue
                            }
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
                    let previousCount = state.snapshotSessionCount
                    if !state.receive(envelope) {
                        isLive = false
                        status = "Resynchronizing…"
                        // The old feed can still have responses and events in the stream.
                        // They must not restore a report if the new subscription times out.
                        reportRequests.removeAll()
                        try await subscribe(&state, transport: current, generation: token)
                    } else {
                        if state.snapshotSessionCount > previousCount {
                            snapshotDeadline = now() + .seconds(15)
                        }
                        if !state.waitingForSnapshot {
                            receiveReport(envelope)
                        }
                    }
                    if state.isSynchronized {
                        discoveryHold = state.discoveryHold
                        guard let latest = state.takePendingProjection() else { continue }
                        snapshotTimer?.cancel()
                        isConnecting = false
                        isLive = true
                        backoff.reset()
                        let previous = sessions
                        let changed = previous != latest
                        if changed {
                            // Preserve a small, clearly ended group, never actionable.
                            let currentIDs = Set(latest.map(\.id))
                            let removed = previous.filter { !currentIDs.contains($0.id) }
                            endedSessions = Array((removed + endedSessions).filter { !currentIDs.contains($0.id) }.prefix(20))
                            sessions = latest
                        }
                        if changed || initialSnapshot {
                            onSessionsChanged?(previous, latest, initialSnapshot)
                        }
                        initialSnapshot = false
                        let liveStatus = "Live · \(sessions.count) sessions"
                        if status != liveStatus {
                            status = liveStatus
                        }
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
            do { try await Task.sleep(for: backoff.next()) } catch { return }
        }
    }

    private static func isRequestTimeout(_ error: any Error) -> Bool {
        #if os(macOS)
            if case LocalBridge.Failure.timeout = error { return true }
        #endif
        return error as? RelayError == .timeout
    }

    private func subscribe(_ state: inout SessionStore, transport: HostTransport, generation token: UUID) async throws {
        snapshotTimer?.cancel()
        let id = allocate()
        state.expectSubscription(id)
        let response = try await transport.send(.init(id: id, op: "sessions.subscribe"), .seconds(15))
        guard response.ok == true else { throw RelayError.hostRefused }
        try Task.checkCancellation()
        guard token == generation else { throw CancellationError() }
        status = "Synchronizing…"
        for report in ["usage", "update"] where capabilities.contains(report) {
            let data = report == "usage" ? ["shared": JSONValue.bool(capabilities.contains("usage.shared"))] : [:]
            do {
                _ = try await send("\(report).subscribe", data: data, transport: transport)
            } catch where Self.isRequestTimeout(error) {
                guard token == generation else { throw CancellationError() }
                if report == "usage" { usage = nil } else { update = nil }
            }
            guard token == generation else { throw CancellationError() }
        }

        // The reader can only consume buffered snapshot rows after report setup.
        // Move one deadline as rows arrive instead of spawning a task per row.
        snapshotDeadline = now() + .seconds(15)
        snapshotTimer = Task {
            while !Task.isCancelled, token == generation {
                let remaining = now().duration(to: snapshotDeadline)
                if remaining <= .zero {
                    await transport.close()
                    return
                }
                do { try await sleep(remaining) } catch { return }
            }
        }
    }
}
