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
                    microphone
                    SendMessageButton(enabled: canSend && !dictation.active, sending: sending, action: send)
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
