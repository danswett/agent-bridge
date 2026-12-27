import AgentBridgeAppleCore
import SwiftUI

struct SessionActions: View {
    let sessionID: String
    let store: BridgeStore
    @Bindable var host: HostStore
    @Environment(\.dismiss) private var dismiss
    @State private var values: [String: JSONValue] = [:]
    @State private var answerText = ""
    @State private var error: String?
    @State private var loadedQuestionID: String?
    @State private var stopConfirmation: BridgeStopConfirmation?
    @State private var stopConnection: UUID?
    @State private var confirmResend = false
    @State private var uploading = false
    @State private var attachments: [(UUID, String)] = []
    /// The question the confirm sheet shows, pinned when it opened: the sheet never re-renders onto a newer one.
    @State private var confirmingEscaped: BridgeQuestion?
    @State private var clearing: (box: BridgeReplyBox, reply: String, request: UUID?, connection: UUID)?
    @State private var keptBox: UUID?

    private var replyText: Binding<String> {
        Binding(get: { host.replyDrafts[sessionID] ?? "" }, set: { host.replyDrafts[sessionID] = $0 })
    }

    private var session: BridgeSession? {
        host.sessions.first { $0.id == sessionID }
    }

    private var question: BridgeQuestion? {
        session?.question.flatMap(BridgeQuestion.init)
    }

    private var slot: String {
        "session:\(sessionID)"
    }

    private var attempt: MutationAttempt? {
        host.attempts[slot]
    }

    private var stopSlot: String { "stop:\(sessionID)" }
    private var stopAttempt: MutationAttempt? { host.attempts[stopSlot] }

    private var busy: Bool {
        attempt?.isSending == true || stopAttempt?.isSending == true || uploading
    }

    private var deliveryBlocked: Bool {
        attempt?.uncertain == true || stopAttempt?.uncertain == true
    }

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    Text(session?.title ?? "Session ended").font(.headline)
                    Text(host.name).foregroundStyle(.secondary)
                    if !host.isLive {
                        Label(host.status, systemImage: "network.slash")
                    }
                    if let reason = host.readOnlyReason {
                        Text(reason)
                    }
                }
                if let attempt {
                    receipt(attempt, slot: slot)
                } else if let mark = host.unconfirmedReplies[sessionID] {
                    Section("Last reply or answer") {
                        Text("Unconfirmed").font(.headline)
                        Text("Sent, but not confirmed. Check the conversation before sending it again.")
                        if let reason = mark.reason {
                            Text(reason)
                        }
                    }
                }
                if let stopAttempt {
                    receipt(stopAttempt, slot: stopSlot)
                }
                if let question {
                    questionSection(question)
                } else if host.can("sessions.reply"), session != nil {
                    Section("Reply") {
                        TextField("Message", text: replyText, axis: .vertical).lineLimit(3 ... 12)
                            .disabled(busy)
                        AttachmentComposer(store: store, host: host, attachments: $attachments,
                                           disabled: attempt?.isSending == true || stopAttempt?.isSending == true || deliveryBlocked) { uploading = $0 }
                        Button("Send Reply", systemImage: "paperplane") {
                            if host.repeatsUnconfirmedReply(replyText.wrappedValue, sessionID: sessionID) {
                                confirmResend = true
                            } else {
                                sendReply()
                            }
                        }
                        .keyboardShortcut(.return, modifiers: .command)
                        .disabled(busy || deliveryBlocked || !host.isLive || replyText.wrappedValue.isEmpty && attachments.isEmpty)
                        .confirmationDialog("Send this reply again?", isPresented: $confirmResend, titleVisibility: .visible) {
                            Button("Send Again") { sendReply() }
                        } message: {
                            Text("Your previous reply may already be in the conversation.")
                        }
                    }
                } else if question == nil, session != nil {
                    Section { Text("This machine does not offer remote replies.").foregroundStyle(.secondary) }
                }
                if host.can("sessions.stop"), session != nil {
                    Section("End session") {
                        if let confirmation = stopConfirmation, confirmation.expiresAt > Date(), stopConnection == host.connectionID {
                            Text("The session is still running. Press Force End to confirm stopping it.")
                            Button("Force End", role: .destructive) { stop(confirmation) }.disabled(busy || stopAttempt?.uncertain == true)
                        } else {
                            Button("End Session", role: .destructive) { stop(nil) }.disabled(busy || stopAttempt?.uncertain == true)
                        }
                    }
                }
                if let error {
                    Section { Text(error).foregroundStyle(.red).textSelection(.enabled) }
                }
            }
            .formStyle(.grouped)
            .navigationTitle(question == nil ? "Session actions" : "Answer question")
            .toolbar { ToolbarItem(placement: .confirmationAction) { Button("Done") { dismiss() }.disabled(busy) } }
            .interactiveDismissDisabled(busy)
            .sheet(isPresented: Binding(get: { clearing != nil }, set: { if !$0 { clearing = nil } })) {
                if let clearing {
                    ClearAndSendSheet(box: clearing.box, reply: clearing.reply, title: session?.title ?? "Session", machine: host.name) {
                        clearAndSend(clearing.box, reply: clearing.reply, request: clearing.request, opened: clearing.connection)
                    }
                }
            }
            .onAppear { resetQuestion(); attachments = host.attachmentDrafts[sessionID] ?? []; removeSubmittedReplyAttachments() }
            .onChange(of: attachments.map(\.0)) { host.attachmentDrafts[sessionID] = attachments }
            .onChange(of: attempt?.result) { removeSubmittedReplyAttachments() }
            .onChange(of: question?.id) { resetQuestion() }
            .onChange(of: question) { if confirmingEscaped != nil, question != confirmingEscaped { confirmingEscaped = nil } }
            .onChange(of: host.connectionID) { stopConfirmation = nil; confirmResend = false; attachments = []; clearing = nil }
        }
        #if os(macOS)
        .frame(minWidth: 480, idealWidth: 600, minHeight: 480, idealHeight: 680)
        #endif
    }

    private func receipt(_ attempt: MutationAttempt, slot: String) -> some View {
        Section(slot == stopSlot ? "End session result" : "Last reply or answer") {
            if attempt.isSending {
                ProgressView("Waiting for the machine…")
            }
            if let queued = attempt.queuedReplyMessage {
                Text(queued).font(.headline)
            } else if let result = attempt.result {
                Text(result["outcome"]?.string?.capitalized ?? "Result received").font(.headline)
                if attempt.operation.op == "session.reply", result["outcome"]?.string == "unconfirmed" {
                    Text("Sent, but not confirmed. Check the conversation before sending it again.")
                }
                if let reason = result["reason"]?.string {
                    Text(reason)
                }
                if attempt.operation.op == "session.reply" {
                    replyBox(result, attempt: attempt)
                }
            }
            if let error = attempt.error {
                Text(error)
            }
            if attempt.uncertain {
                MutationRecovery(host: host, slot: slot, attempt: attempt) {
                    removeFiles(attempt.submittedFiles)
                }.disabled(busy)
            }
        }
    }

    /// The input box a reply was refused for, or what a confirmed clear deleted from it (#804). Never kept past this receipt.
    @ViewBuilder private func replyBox(_ result: JSONValue, attempt: MutationAttempt) -> some View {
        if let cleared = BridgeReplyBox.cleared(result) {
            Text("Deleted from the input box:").font(.subheadline)
            ApprovalMessage(cleared.text, marks: cleared.marks).font(.body.monospaced())
        }
        if let box = BridgeReplyBox.input(result), keptBox != attempt.operation.requestID {
            Text("Not sent. The input box holds:").font(.subheadline)
            ApprovalMessage(box.text, marks: box.marks).font(.body.monospaced())
            if box.truncated {
                Text("Only the start of the box is shown, so it can be cleared only at \(host.name).").font(.caption)
            }
            if box.clearable, !box.truncated, host.can(BridgeReplyBox.capability), attempt.operation.data["attachments"] == nil,
               !attempt.uncertain, let reply = attempt.operation.data["text"]?.string, session != nil
            {
                Button("Clear and Send…", systemImage: "delete.left") { clearing = (box, reply, attempt.operation.requestID, host.connectionID) }
                    .disabled(busy || deliveryBlocked || !host.isLive || host.readOnlyReason != nil)
            }
            Button("Keep It") { keptBox = attempt.operation.requestID }
        }
    }

    private func questionSection(_ question: BridgeQuestion) -> some View {
        Section("Question") {
            if question.isApproval {
                ApprovalMessage(question.message)
            } else {
                Text(question.message).textSelection(.enabled)
            }
            if let reason = host.readOnlyReason ?? question.readOnlyReason(capabilities: host.capabilities, sessionAgent: session?.agent ?? "unknown") {
                Text(reason).foregroundStyle(.secondary)
            } else if let mode = question.escapedApprove(capabilities: host.capabilities) {
                switch mode {
                case .confirm:
                    Button("Approve once…", systemImage: "checkmark.shield") { confirmingEscaped = question }.disabled(answerDisabled(question))
                case .device: Text("Approve this at \(host.name), or from a device approved there.").foregroundStyle(.secondary)
                case .machine: Text("\(host.name) takes this approval only at the machine.").foregroundStyle(.secondary)
                case .many: Text("Too many hidden characters to show here. Approve this at \(host.name).").foregroundStyle(.secondary)
                }
                Button("Deny", systemImage: "xmark", role: .destructive) { answer(["decision": .string("deny")]) }.disabled(answerDisabled(question))
            } else {
                if question.fields.isEmpty {
                    TextField("Answer", text: $answerText, axis: .vertical).lineLimit(2 ... 8)
                } else {
                    ForEach(question.fields) { field in QuestionFieldEditor(field: field, value: binding(field.name)) }.id(question.id)
                }
                Button("Send Answer", systemImage: "paperplane") { answer() }
                    .keyboardShortcut(.return, modifiers: .command)
                    .disabled(answerDisabled(question))
            }
        }
        .sheet(item: $confirmingEscaped) { shown in
            EscapedApprovalSheet(question: shown, title: session?.title ?? "Session", machine: host.name) { confirmEscaped(shown) }
        }
    }

    private func answerDisabled(_ question: BridgeQuestion) -> Bool {
        busy || !host.isLive || deliveryBlocked || loadedQuestionID != question.id
            || attempt?.operation.data["question"]?.string == question.id && attempt?.result?["outcome"]?.string == "delivered"
    }

    /// Signed on the sheet's own button, only for the question the sheet showed, on the connection it was shown on.
    private func confirmEscaped(_ shown: BridgeQuestion) {
        do {
            guard let question, question == shown, !answerDisabled(question), let session, host.readOnlyReason == nil,
                  let peer = host.peerKey else { throw BridgeOperationError("This approval changed. Review it again.") }
            let operation = try shown.confirmApproval(sessionID: sessionID, current: question, currentQuestionID: loadedQuestionID, capabilities: host.capabilities,
                                                      sessionAgent: session.agent, machinePublicKey: peer, signerPrivateKey: store.signingKey(for: host))
            let connection = host.connectionID
            Task {
                guard host.connectionID == connection else { return }
                await host.perform(operation, slot: slot)
            }
        } catch { self.error = BridgeShownError.sentence(for: error) }
    }

    private func binding(_ name: String) -> Binding<JSONValue?> {
        Binding(get: { values[name] }, set: { values[name] = $0 })
    }

    private func resetQuestion() {
        loadedQuestionID = question?.id
        values = [:]
        for field in question?.fields ?? [] {
            values[field.name] = field.defaultValue
        }
        answerText = ""
        error = nil
    }

    private func answer(_ chosen: [String: JSONValue]? = nil) {
        do {
            guard let question, let session else { return }
            if host.readOnlyReason != nil {
                throw BridgeOperationError("This machine is read-only. Answer at the machine.")
            }
            let operation = try question.answer(sessionID: sessionID, currentQuestionID: loadedQuestionID,
                                                values: chosen ?? values, text: question.fields.isEmpty ? answerText : nil, capabilities: host.capabilities, sessionAgent: session.agent)
            Task { await host.perform(operation, slot: slot) }
        } catch { self.error = BridgeShownError.sentence(for: error) }
    }

    private func sendReply() {
        do {
            guard !busy, !deliveryBlocked, host.can("sessions.reply"), let session else { return }
            let operation = try BridgeSessionOperations.reply(sessionID: sessionID, text: replyText.wrappedValue, attachments: attachments.map(\.0),
                                                              hasQuestion: session.question != nil, capabilities: host.capabilities)
            let connection = host.connectionID
            Task {
                guard host.connectionID == connection else { return }
                await host.perform(operation, slot: slot, consumesReplyDraft: true)
                guard host.attempts[slot]?.operation.requestID == operation.requestID else { return }
                removeSubmittedReplyAttachments()
            }
        } catch { self.error = BridgeShownError.sentence(for: error) }
    }

    /// Signed on the sheet's own button, only for the box the sheet showed, still the latest refusal, on the connection it was shown on.
    private func clearAndSend(_ shown: BridgeReplyBox, reply: String, request: UUID?, opened: UUID) {
        do {
            guard host.isLive else { throw BridgeOperationError("Not sent: this machine is unavailable.") }
            guard host.connectionID == opened else { throw BridgeOperationError("Not sent: the connection changed. Review it again.") }
            guard !busy, !deliveryBlocked, host.readOnlyReason == nil, session != nil, let attempt, attempt.operation.requestID == request,
                  let result = attempt.result, BridgeReplyBox.input(result) == shown, let peer = host.peerKey
            else { throw BridgeOperationError("The input box changed. Review it again.") }
            let operation = try shown.clearAndSend(sessionID: sessionID, text: reply, capabilities: host.capabilities,
                                                   machinePublicKey: peer, signerPrivateKey: store.signingKey(for: host))
            let connection = host.connectionID
            Task {
                guard host.connectionID == connection else { return }
                await host.perform(operation, slot: slot, consumesReplyDraft: true)
            }
        } catch { self.error = BridgeShownError.sentence(for: error) }
    }

    private func removeSubmittedReplyAttachments() {
        guard let attempt, attempt.operation.op == "session.reply", let result = attempt.result,
              ["delivered", "queued", "unconfirmed"].contains(result["outcome"]?.string ?? "") else { return }
        removeFiles(attempt.submittedFiles)
    }

    private func removeFiles(_ used: Set<UUID>) {
        guard !used.isEmpty else { return }
        attachments.removeAll { used.contains($0.0) }
        host.attachmentDrafts[sessionID]?.removeAll { used.contains($0.0) }
    }

    private func stop(_ confirmation: BridgeStopConfirmation?) {
        do {
            let operation = try BridgeSessionOperations.stop(sessionID: sessionID, confirmation: confirmation, capabilities: host.capabilities)
            let connection = host.connectionID
            stopConfirmation = nil
            Task {
                guard host.connectionID == connection, host.can("sessions.stop"), session != nil else { return }
                await host.perform(operation, slot: stopSlot)
                if let receipt = host.attempts[stopSlot], receipt.operation.requestID == operation.requestID, let result = receipt.result {
                    stopConfirmation = BridgeStopResult(json: result, sessionID: sessionID).confirmation
                    stopConnection = connection
                }
            }
        } catch { self.error = BridgeShownError.sentence(for: error) }
    }
}

struct MutationRecovery: View {
    let host: HostStore
    let slot: String
    let attempt: MutationAttempt
    let onDismiss: () -> Void
    @State private var checkedAt = ContinuousClock.now

    var body: some View {
        if attempt.canDismiss(liveInstance: host.isLive ? host.instance : nil, at: checkedAt) {
            Text("Check the session first. Dismissing this receipt does not cancel the request. Sending again can duplicate it.").font(.caption)
            Button("Dismiss Receipt") {
                if host.clearAttempt(slot, matching: attempt) { onDismiss() }
            }
        } else {
            Text("Checking again uses the same request and requires the original host process.").font(.caption)
            Button(slot == "launch" ? "Check Launch Again" : "Check Delivery Again") {
                Task { await host.retry(slot, matching: attempt) }
            }
            .disabled(!host.isLive || host.readOnlyReason != nil || host.instance != attempt.hostInstance || host.blockedByOtherAction(attempt.operation))
            .task(id: attempt.firstSentAt) {
                // A quiet session may not deliver another event to refresh the sheet at expiry.
                do {
                    try await Task.sleep(until: attempt.retryDeadline, clock: .continuous)
                    checkedAt = .now
                } catch {}
            }
        }
    }
}

private struct QuestionFieldEditor: View {
    let field: BridgeQuestionField
    @Binding var value: JSONValue?
    @State private var other = ""
    @State private var number = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(field.title).font(.headline)
            if let description = field.description {
                Text(description).font(.caption).foregroundStyle(.secondary)
            }
            switch field.kind {
            case .choice:
                ForEach(field.displayOptions) { option in
                    Button { value = .string(option.value) } label: {
                        Label(option.label, systemImage: value == .string(option.value) ? "largecircle.fill.circle" : "circle")
                    }.buttonStyle(.plain)
                }
                if field.allowOther {
                    otherField(multiple: false)
                }
            case .multi:
                ForEach(field.displayOptions) { option in
                    Toggle(option.label, isOn: Binding(get: { value?.array?.contains(.string(option.value)) == true }, set: { selected in
                        var values = value?.array ?? []
                        values.removeAll { $0 == .string(option.value) }
                        if selected {
                            values.append(.string(option.value))
                        }
                        value = .array(values)
                    }))
                }
                if field.allowOther {
                    otherField(multiple: true)
                }
            case .boolean:
                Picker(field.title, selection: Binding(get: { value?.bool.map { $0 ? "true" : "false" } ?? "" }, set: { value = $0.isEmpty ? nil : .bool($0 == "true") })) {
                    Text("Choose…").tag(""); Text("Yes").tag("true"); Text("No").tag("false")
                }
            case .number:
                TextField("Number", text: $number)
                    .onAppear { number = value?.number.map { String($0) } ?? "" }
                    .onChange(of: number) { value = Double(number).map(JSONValue.number) }
            case .text:
                TextField("Answer", text: Binding(get: { value?.string ?? "" }, set: { value = .string($0) }), axis: .vertical)
            }
        }.padding(.vertical, 4)
    }

    private func otherField(multiple: Bool) -> some View {
        TextField("Other answer", text: $other).onChange(of: other) {
            if multiple {
                var values = value?.array?.filter { $0["other"] == nil } ?? []
                if !other.isEmpty {
                    values.append(.object(["other": .string(other)]))
                }
                value = .array(values)
            } else {
                value = other.isEmpty ? nil : .object(["other": .string(other)])
            }
        }
    }
}
