import AgentBridgeAppleCore
import SwiftUI

/// The input and its controls share a single surface. Its parent reserves space
/// below the transcript, so even a multiline draft can't obscure the last reply.
struct ConversationComposer<Extras: View, Leading: View, Trailing: View>: View {
    @Binding var text: String
    let placeholder: String
    let enabled: Bool
    let canSend: Bool
    let focusRequest: UUID
    let submit: () -> Void
    var pasteImage: (() -> Void)?
    var showsSend = true
    var sending = false
    @State private var dictation = ComposerDictation()
    @Environment(\.scenePhase) private var phase
    @Environment(\.appearsActive) private var appearsActive
    @ViewBuilder var extras: () -> Extras
    @ViewBuilder var leading: () -> Leading
    @ViewBuilder var trailing: () -> Trailing
    #if os(macOS)
        @State private var focused = false
        @State private var cursor = MacMessageEditor.Cursor()
        private var controlSpacing: CGFloat { 10 }
    #else
        @FocusState private var focused: Bool
        @State private var selection: TextSelection?
        @Environment(\.verticalSizeClass) private var verticalSize
        @Environment(\.horizontalSizeClass) private var horizontalSize
        private var controlSpacing: CGFloat { horizontalSize == .compact ? 4 : 10 }
    #endif

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 23, style: .continuous)
        VStack(alignment: .leading, spacing: 10) {
            extras()
            dictationStatus
            #if os(macOS)
                MacMessageEditor(text: $text, focused: $focused, enabled: editable, placeholder: placeholder,
                                 focusRequest: focusRequest, cursor: cursor, submit: send, pasteImage: pasteImage)
                    .overlay(alignment: .topLeading) {
                        if text.isEmpty {
                            Text(placeholder).font(.system(size: 15)).foregroundStyle(.secondary)
                                .padding(.horizontal, 5).allowsHitTesting(false).accessibilityHidden(true)
                        }
                    }
            #else
                TextField(placeholder, text: $text, selection: $selection, axis: .vertical)
                    .accessibilityIdentifier("conversation.input")
                    .accessibilityLabel("Message")
                    .textFieldStyle(.plain)
                    .font(.body)
                    .lineLimit(1 ... (verticalSize == .compact ? 2 : 6))
                    .focused($focused)
                    .disabled(!editable)
                    .padding(.horizontal, 5)
                    .onChange(of: focusRequest) { focused = enabled }
            #endif
            HStack(spacing: controlSpacing) {
                leading()
                Spacer(minLength: 0)
                trailing()
                if showsSend {
                    HStack(spacing: 0) {
                        microphone
                        SendMessageButton(enabled: canSend && !dictation.active, sending: sending, action: send)
                    }
                    .padding(.horizontal, 3)
                    .padding(.vertical, 2)
                    .modifier(ComposerButtonSurface())
                }
            }
            .font(.callout)
            .buttonStyle(.plain)
        }
        .padding(.top, 14)
        .padding(.horizontal, 11)
        .padding(.bottom, 10)
        .background(.background, in: shape)
        .overlay { shape.stroke(.primary.opacity(focused ? 0.20 : 0.10), lineWidth: 1).allowsHitTesting(false) }
        .shadow(color: .black.opacity(0.07), radius: 14, y: 3)
        .frame(maxWidth: 760)
        #if os(macOS)
            .padding(.horizontal, 24).padding(.bottom, 16)
        #else
            .padding(.horizontal, 12).padding(.bottom, 8)
        #endif
            .padding(.top, 6)
            .frame(maxWidth: .infinity)
            .onDisappear { dictation.cancel() }
            .onChange(of: canDictate) { if !canDictate, dictation.active { dictation.cancel() } }
            .onChange(of: phase == .active && appearsActive, initial: true) {
                dictation.windowActivity(phase == .active && appearsActive)
            }
            .onChange(of: phase) { if phase == .background { dictation.cancel() } }
    }

    private var editable: Bool { enabled && !dictation.active }
    private var canDictate: Bool { enabled && showsSend && !sending }

    private func send() {
        guard canSend, !dictation.active, !sending else { return }
        submit()
    }

    private var microphone: some View {
        let listening = dictation.phase == .listening
        let action = listening ? "Stop dictation" : "Start dictation"
        return Button(action: toggleDictation) {
            Image(systemName: listening ? "stop.circle.fill" : "mic")
                .font(.system(size: listening ? 22 : 17, weight: .medium))
                .foregroundStyle(listening ? Color.red : Color.primary)
            #if os(macOS)
                .frame(width: 26, height: 30)
            #else
                .frame(width: 44, height: 44)
            #endif
                .contentShape(.rect)
        }
        .accessibilityLabel(action)
        .accessibilityIdentifier(listening ? "conversation.dictation.stop" : "conversation.dictate")
        .help(action)
        .disabled(!canDictate || (dictation.active && !listening))
    }

    private var statusText: String {
        switch dictation.phase {
        case .idle: dictation.problem ?? ""
        case .permission: "Waiting for microphone access…"
        case .downloading: "Downloading Apple dictation language files…"
        case .preparing: "Preparing dictation…"
        case .listening: dictation.preview.isEmpty ? "Listening…" : dictation.preview
        case .finishing: "Finishing dictation…"
        }
    }

    @ViewBuilder private var dictationStatus: some View {
        if dictation.active || dictation.problem != nil {
            HStack(spacing: 8) {
                if dictation.phase == .listening {
                    Image(systemName: "waveform").foregroundStyle(.red).accessibilityLabel("Listening")
                } else if dictation.active {
                    ProgressView().controlSize(.small)
                }
                Text(verbatim: statusText)
                    .font(.callout)
                    .lineLimit(dictation.active ? 2 : nil).truncationMode(.head)
                Spacer(minLength: 0)
                Button { dictation.cancel() } label: {
                    Image(systemName: "xmark.circle.fill")
                    #if os(iOS)
                        .frame(width: 44, height: 44)
                    #endif
                        .contentShape(.rect)
                }
                .accessibilityLabel(dictation.active ? "Cancel dictation" : "Dismiss dictation message")
                .accessibilityIdentifier("conversation.dictation.cancel")
                .buttonStyle(.plain).foregroundStyle(.secondary)
                .keyboardShortcut(.escape, modifiers: [])
            }.padding(.horizontal, 5)
        }
    }

    private func toggleDictation() {
        if dictation.active {
            dictation.stop()
            return
        }
        guard canDictate else { return }
        let draft = text
        let insertion: DictationInsertion
        #if os(macOS)
            guard cursor.editor?.hasMarkedText() != true else { return }
            insertion = DictationInsertion(text: draft, selection: cursor.editor?.selectedRange())
        #else
            if let selection, case let .selection(indices) = selection.indices {
                insertion = DictationInsertion(text: draft, editorSelection: indices)
            } else {
                insertion = DictationInsertion(text: draft)
            }
        #endif
        dictation.start { words in
            guard let result = insertion.applying(words, to: text) else {
                dictation.problem = "The draft changed during dictation. Your edits were kept."
                return
            }
            #if os(macOS)
                cursor.restore = result.caret
            #endif
            text = result.text
            #if os(iOS)
                if let caret = Range(result.caret, in: result.text) {
                    selection = TextSelection(insertionPoint: caret.lowerBound)
                }
                focused = true
            #endif
        }
    }
}

private struct ComposerButtonSurface: ViewModifier {
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency
    @Environment(\.colorSchemeContrast) private var contrast

    func body(content: Content) -> some View {
        // Only the controls receive glass. Keep a solid backing behind the cursor and draft.
        content.background {
            if ComposerControls.usesGlass(reduceTransparency: reduceTransparency, increasedContrast: contrast == .increased) {
                Capsule().fill(.clear).glassEffect(.regular, in: .capsule)
            } else {
                Capsule().fill(.background)
                    .overlay { Capsule().strokeBorder(.primary.opacity(contrast == .increased ? 0.7 : 0.32), lineWidth: 1) }
            }
        }
    }
}

struct SendMessageButton: View {
    let enabled: Bool
    var sending = false
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            ZStack {
                Circle().fill(enabled ? Color.accentColor : Color.secondary.opacity(0.18))
                if sending {
                    ProgressView().controlSize(.small)
                } else {
                    Image(systemName: "arrow.up").font(.system(size: 16, weight: .semibold))
                        .foregroundStyle(enabled ? Color.white : Color.secondary)
                }
            }
            #if os(macOS)
            .frame(width: 30, height: 30)
            #else
            .frame(width: 35, height: 35)
            .frame(width: 44, height: 44)
            #endif
            .contentShape(Circle())
        }
        .accessibilityIdentifier("conversation.send")
        .accessibilityLabel(sending ? "Sending" : "Send message")
        .help("Send message (⌘Return)")
        .keyboardShortcut(.return, modifiers: .command)
        .disabled(!enabled || sending)
    }
}

struct SessionComposer: View {
    let store: BridgeStore
    let host: HostStore
    let session: BridgeSession
    let connection: UUID
    let focusRequest: UUID
    let canAnswer: Bool
    let showActions: () -> Void
    #if os(iOS)
        @Environment(\.horizontalSizeClass) private var sizeClass
    #endif
    @State private var confirmResend = false
    @State private var uploading = false
    @State private var error: String?

    private var attempt: MutationAttempt? { host.attempts["session:\(session.id)"] }
    private var draft: Binding<String> {
        Binding(get: { host.replyDrafts[session.id] ?? "" }, set: { host.replyDrafts[session.id] = $0 })
    }

    private var files: Binding<[(UUID, String)]> {
        Binding(get: { host.replyAttachments(for: session.id, on: connection) },
                set: { host.setReplyAttachments($0, for: session.id, on: connection) })
    }

    private var stopAttempt: MutationAttempt? { host.attempts["stop:\(session.id)"] }
    private var blocked: String? {
        if !host.isLive { return "Offline · reconnect to send" }
        if host.readOnlyReason != nil { return "This machine is read-only" }
        if session.status == "ending" { return "Session ending" }
        if !host.can("sessions.reply") { return "Replies unavailable on this machine" }
        return nil
    }

    private var busy: Bool {
        attempt?.isSending == true || attempt?.uncertain == true ||
            stopAttempt?.isSending == true || stopAttempt?.uncertain == true
    }

    private var canSend: Bool {
        blocked == nil && session.question == nil && !busy && !uploading &&
            (!draft.wrappedValue.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || !files.wrappedValue.isEmpty)
    }

    var body: some View {
        InlineAttachments(store: store, host: host, attachments: files, disabled: busy || blocked != nil || session.question != nil,
                          onBusy: { uploading = $0 })
        { chips, plus in
            ConversationComposer(text: draft, placeholder: inputHint, enabled: blocked == nil,
                                 canSend: canSend, focusRequest: focusRequest, submit: send, pasteImage: pasteHandler(plus),
                                 showsSend: session.question == nil, sending: attempt?.isSending == true)
            {
                if host.needsReattachment.contains(session.id) {
                    Text("The connection changed. Attach your files again before sending.").font(.callout)
                }
                chips
                if let blocked, !draft.wrappedValue.isEmpty {
                    Text(blocked).font(.caption).foregroundStyle(.secondary)
                }
                receipt
            } leading: {
                plus
                if session.question == nil {
                    hostLabel
                        .lineLimit(1).truncationMode(.middle).foregroundStyle(.secondary)
                }
            } trailing: {
                if session.question != nil {
                    Button(canAnswer ? "Answer question" : "View question", systemImage: "questionmark.bubble", action: showActions)
                        .buttonStyle(.glassProminent)
                        .disabled(uploading)
                } else {
                    Text(session.model ?? session.agent.capitalized)
                        .lineLimit(1).truncationMode(.middle)
                    #if os(iOS)
                        .font(.subheadline)
                    #endif
                }
            }
        }
        .onChange(of: draft.wrappedValue) { error = nil; confirmResend = false }
        .confirmationDialog("Send this reply again?", isPresented: $confirmResend, titleVisibility: .visible) {
            Button("Send Again") { submit(allowRepeat: true) }
        } message: {
            Text("Your previous reply may already be in the conversation.")
        }
    }

    @ViewBuilder private var hostLabel: some View {
        #if os(iOS)
            if sizeClass == .compact {
                Text(host.name).font(.subheadline)
            } else {
                Label(host.name, systemImage: "desktopcomputer")
            }
        #else
            Label(host.name, systemImage: host.isLocal ? "laptopcomputer" : "desktopcomputer")
        #endif
    }

    private func pasteHandler(_ menu: AttachmentMenu) -> (() -> Void)? {
        #if os(macOS)
            if menu.available, !menu.disabled { return { menu.select(.clipboard) } }
        #endif
        return nil
    }

    private var inputHint: String {
        if let blocked { return blocked }
        if session.question != nil { return "Draft a follow-up for after the question" }
        return "Ask \(session.agent.capitalized) anything"
    }

    @ViewBuilder private var receipt: some View {
        if let error {
            Text(error).font(.callout).foregroundStyle(.red).textSelection(.enabled)
        } else if stopAttempt?.uncertain == true {
            Button("End session result · Review", systemImage: "exclamationmark.triangle", action: showActions)
                .buttonStyle(.plain).foregroundStyle(.orange).font(.callout)
        } else if let attempt, attempt.uncertain || attempt.delivery?.outcome == .unconfirmed {
            Button("Delivery unconfirmed · Review", systemImage: "exclamationmark.triangle", action: showActions)
                .buttonStyle(.plain).foregroundStyle(.orange).font(.callout)
        } else if let attempt, attempt.operation.op == "session.reply" {
            if attempt.isSending {
                Text("Sending to \(host.name)…").font(.caption).foregroundStyle(.secondary)
            } else if attempt.delivery?.outcome == .queued {
                EmptyView() // The conversation tracks all outstanding replies, even after another send.
            } else if attempt.delivery?.outcome == .delivered {
                if draft.wrappedValue.isEmpty, files.wrappedValue.isEmpty {
                    Text(store.isFixture ? "Simulated delivery" : "Delivered")
                        .font(.caption).foregroundStyle(.secondary)
                }
            } else {
                Button("Message wasn’t delivered · Review", systemImage: "exclamationmark.circle", action: showActions)
                    .buttonStyle(.plain).font(.callout)
            }
        }
    }

    private func send() {
        if host.repeatsUnconfirmedReply(draft.wrappedValue, sessionID: session.id) {
            confirmResend = true
        } else {
            submit(allowRepeat: false)
        }
    }

    private func submit(allowRepeat: Bool) {
        guard canSend, store.selectedSessionID == SessionEntry(session: session, host: host).id,
              store.canonicalHosts.contains(where: { $0 === host }) else { return }
        do {
            try host.sendDraft(sessionID: session.id, connection: connection, allowRepeat: allowRepeat)
            error = nil
        } catch { self.error = BridgeShownError.sentence(for: error) }
    }
}
