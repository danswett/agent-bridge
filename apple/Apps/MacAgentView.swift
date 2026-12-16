#if os(macOS)
    import SwiftUI

    /// Only a local window owns these processes. Their IDs never enter the
    /// machine roster, relay, notifications or remote action dispatcher.
    @Observable @MainActor
    final class MacChat: Identifiable {
        nonisolated let id = "local-" + UUID().uuidString
        private let runner = MacAgentProcess()
        var agent = MacAgent.codex
        var folder: URL?
        var prompt = ""
        var conversation: UUID?
        var turns: [Turn] = []
        var running: Task<Void, Never>?
        var stopping = false
        var issue: String?
        var allowEdits = false

        struct Turn: Identifiable {
            let id = UUID()
            let prompt: String
            var answer = ""
            var failure: String?
        }

        func restricted(in store: BridgeStore) -> Bool {
            store.isSample || store.isFixture || store.hosts.contains { $0.isLocal && $0.readOnlyReason != nil }
        }

        func canSend(in store: BridgeStore) -> Bool {
            !restricted(in: store) && running == nil && (conversation != nil || turns.isEmpty) && folder != nil && agent.executable != nil &&
                !prompt.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && prompt.utf8.count <= 49152
        }

        var displayTitle: String?

        var title: String {
            if let displayTitle { return displayTitle }
            guard let first = turns.first?.prompt ?? (prompt.isEmpty ? nil : prompt) else { return "New chat" }
            return String(first.prefix(80)).trimmingCharacters(in: .whitespacesAndNewlines)
        }

        var isBlank: Bool { displayTitle == nil && turns.isEmpty && prompt.isEmpty && folder == nil && running == nil && !allowEdits }

        func stop() {
            guard let running else { return }
            stopping = true
            running.cancel()
            runner.stop()
        }

        func submit(store: BridgeStore) {
            guard canSend(in: store), let executable = agent.executable, let folder else { return }
            let message = prompt
            let arguments = agent.arguments(for: conversation, allowEdits: allowEdits)
            issue = nil
            running = Task { @MainActor [self] in
                defer { running = nil; stopping = false }
                guard await LocalAgentGate.available(), !restricted(in: store) else {
                    issue = "Couldn’t confirm that the earlier bridge is inactive. No agent started."
                    return
                }
                guard !Task.isCancelled else { return }
                // A user may keep typing while the local launch check runs.
                if prompt.utf8.starts(with: message.utf8) {
                    prompt = String(decoding: prompt.utf8.dropFirst(message.utf8.count), as: UTF8.self)
                }
                let index = turns.count
                turns.append(Turn(prompt: message))
                var turn = MacAgentTurn(agent, resuming: conversation)
                do {
                    let status = try await runner.run(executable: executable, directory: folder, arguments: arguments, input: message) { line in
                        turn.receive(line)
                        if !turn.failed { self.turns[index].answer = turn.response }
                    }
                    guard status == 0, !turn.failed, turn.completed, let session = turn.session else {
                        turns[index].failure = "The CLI didn’t confirm the turn. Check its sign-in and project access in Terminal before retrying."
                        return
                    }
                    conversation = session
                } catch is CancellationError {
                    turns[index].failure = "Turn stopped. Any completed changes may remain."
                } catch MacAgentProcess.Failure.stopTimedOut {
                    turns[index].failure = "The agent hasn’t stopped. Check the process in Activity Monitor."
                    // The task is already cancelled. Wait without spinning until
                    // this exact child exits before allowing another send.
                    await runner.waitForExit()
                    turns[index].failure = "The agent exited after the stop request. Check for partial changes."
                } catch {
                    turns[index].failure = "Couldn’t complete the turn. Check the agent and folder in Terminal."
                    await runner.waitForExit()
                }
            }
        }
    }

    struct MacAgentView: View {
        let store: BridgeStore
        @State private var chat = MacChat()

        var body: some View {
            MacChatView(store: store, chat: chat)
                .onDisappear { chat.stop() }
                .onReceive(NotificationCenter.default.publisher(for: NSApplication.willTerminateNotification)) { _ in chat.stop() }
                .frame(minWidth: 510, minHeight: 520)
        }
    }

    struct MacChatView: View {
        let store: BridgeStore
        @Bindable var chat: MacChat
        @State private var confirmStop = false
        @State private var focusRequest = UUID()

        private var configurable: Bool { chat.turns.isEmpty && chat.running == nil }

        var body: some View {
            VStack(spacing: 0) {
                Group {
                    if chat.turns.isEmpty {
                        ViewThatFits(in: .vertical) {
                            welcome.fixedSize(horizontal: false, vertical: true)
                            ScrollView { welcome }
                        }
                    } else {
                        transcript
                    }
                }
                .frame(minWidth: 0, maxWidth: .infinity, minHeight: 0, maxHeight: .infinity)
                composer
            }
            .background(Color(nsColor: .textBackgroundColor))
            .navigationTitle(chat.turns.isEmpty && chat.displayTitle == nil ? "New chat" : chat.title)
            .confirmationDialog("Stop the current turn?", isPresented: $confirmStop) {
                Button("Stop Turn", role: .destructive) { chat.stop() }
            }
        }

        private var composer: some View {
            ConversationComposer(text: $chat.prompt, placeholder: chat.turns.isEmpty ? "Ask \(chat.agent.rawValue) to work on a project" : "Ask a follow-up",
                                 enabled: true, canSend: chat.canSend(in: store), focusRequest: focusRequest,
                                 submit: { chat.submit(store: store) }, showsSend: chat.running == nil)
            {
                if let issue = chat.issue {
                    Text(issue).foregroundStyle(.red).textSelection(.enabled)
                }
                if chat.prompt.utf8.count > 49152 {
                    Text("Shorten the prompt to 48 KB or less.").foregroundStyle(.orange)
                }
            } leading: {
                Button(chat.folder?.lastPathComponent ?? "Choose folder", systemImage: "folder", action: chooseFolder)
                    .help(chat.folder?.path ?? "Choose a trusted project folder")
                    .lineLimit(1).truncationMode(.middle)
                    .disabled(!configurable)
                Toggle(isOn: $chat.allowEdits) {
                    Label(chat.allowEdits ? "File edits" : "Read only", systemImage: chat.allowEdits ? "pencil" : "lock")
                }
                .toggleStyle(.button)
                .tint(.orange)
                .help("Allow file edits in this conversation")
                .accessibilityLabel("Allow file edits")
                .disabled(!configurable)
            } trailing: {
                Menu(chat.agent.rawValue) {
                    Picker("Agent", selection: $chat.agent) {
                        ForEach(MacAgent.allCases) { Text($0.rawValue).tag($0) }
                    }
                }
                .menuStyle(.borderlessButton)
                .fixedSize()
                .disabled(!configurable)
                if chat.running != nil {
                    Button("Stop turn", systemImage: "stop.circle.fill", role: .destructive) { confirmStop = true }
                        .labelStyle(.iconOnly).font(.system(size: 28)).disabled(chat.stopping)
                        .help("Stop this turn")
                }
            }
            .fixedSize(horizontal: false, vertical: true)
        }

        private var welcome: some View {
            VStack(spacing: 14) {
                Text("What should we work on?").font(.largeTitle.weight(.semibold))
                if chat.restricted(in: store) {
                    Text("Local launches are unavailable during previews or while the local host is read-only.")
                } else if let binary = chat.agent.executable {
                    if let folder = chat.folder {
                        Label(folder.path, systemImage: "folder").textSelection(.enabled)
                        Text("The CLI uses its own account, settings and project hooks. Prompts go to the agent provider. This chat stays off the Bridge relay.")
                        Text(binary.path).font(.caption.monospaced()).textSelection(.enabled)
                    } else {
                        Button("Choose a project on this Mac", systemImage: "folder", action: chooseFolder)
                            .buttonStyle(.glass).controlSize(.large)
                    }
                } else {
                    Label("Install the \(chat.agent.rawValue) CLI to use this agent.", systemImage: "exclamationmark.triangle")
                }
            }
            .multilineTextAlignment(.center)
            .frame(maxWidth: 430)
            .padding(24)
        }

        private var transcript: some View {
            ScrollViewReader { proxy in
                ScrollView {
                    LazyVStack(alignment: .leading, spacing: 24) {
                        ForEach(chat.turns) { turn in
                            ConversationPrompt(message: turn.prompt)
                            if !turn.answer.isEmpty { BridgeMarkdown(turn.answer) }
                            if let failure = turn.failure {
                                Label(failure, systemImage: "exclamationmark.triangle")
                                    .font(.callout).foregroundStyle(.secondary)
                            }
                        }
                        if chat.running != nil {
                            ProgressView(chat.stopping ? "Stopping…" : "Working…").controlSize(.small)
                        } else if chat.conversation == nil {
                            Button("Start Over") {
                                chat.turns.removeAll()
                                chat.issue = nil
                            }.buttonStyle(.glass)
                        }
                        Color.clear.frame(height: 1).id("bottom")
                    }
                    .textSelection(.enabled)
                    .frame(maxWidth: 760, alignment: .leading)
                    .padding(24)
                    .frame(maxWidth: .infinity)
                }
                .defaultScrollAnchor(.bottom, for: .initialOffset)
                .onChange(of: chat.turns.count) { proxy.scrollTo("bottom") }
            }
        }

        private func chooseFolder() {
            guard configurable else { return }
            let panel = NSOpenPanel()
            panel.canChooseFiles = false
            panel.canChooseDirectories = true
            panel.prompt = "Choose Project"
            if panel.runModal() == .OK, configurable {
                chat.folder = panel.url?.resolvingSymlinksInPath()
                focusRequest = UUID()
            }
        }
    }
#endif
