import AgentBridgeAppleCore
import SwiftUI

struct SessionDetail: View {
    let session: BridgeSession
    var readOnlyReason: String?
    var machineName: String?
    var canAnswer = false
    var onLoadHistory: (@MainActor (String) async throws -> JSONValue)?
    var onLoadDelegate: (@MainActor (String, String) async throws -> JSONValue)?
    var onAskMainToStop: (@MainActor (String) -> Void)?
    var historyHost: HostStore?
    var queueHost: HostStore?
    var ended = false

    @State private var position = ScrollPosition(edge: .bottom)
    @State private var showJump = false
    @State private var historyExpanded = false
    @State private var infoPresented = false
    @State private var fullSession: JSONValue?
    @AppStorage("bridge.reading.showDetails") private var showDetails = true
    @State private var selectedDelegate: DelegateSelection?
    @State private var backgroundExpanded = false
    @State private var finishedExpanded = false
    @State private var pendingStop: (@MainActor () -> Void)?

    private struct DelegateSelection: Identifiable {
        let id: String
        let load: (@MainActor (String, String) async throws -> JSONValue)?
        let ask: (@MainActor (String) -> Void)?
    }

    /// The last response can still belong to the previous prompt while a new turn runs.
    private var responseIsEarlier: Bool {
        guard let turn = session.activity?["turn"]?.string,
              let responseTurn = session.activity?["responseTurn"]?.string else { return false }
        return turn != responseTurn
    }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 24) {
                if historyHost == nil, onLoadHistory != nil {
                    Text("Earlier messages aren’t available from this machine.")
                        .font(.caption).foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity)
                }
                if let host = historyHost {
                    EarlierMessages(host: host, session: session)
                } else if responseIsEarlier, session.response != nil || session.responseTruncated {
                    VStack(alignment: .leading, spacing: 10) {
                        Text("Earlier \(session.agent.capitalized) response").foregroundStyle(.secondary)
                        response
                    }
                }
                if let prompt = SessionPresentation.agentPrompt(session: session) {
                    VStack(alignment: .leading, spacing: 6) {
                        Label("Sent by an agent", systemImage: "diamond.fill").font(.headline)
                        DisclosureGroup(prompt.label) { Text(verbatim: prompt.text).textSelection(.enabled) }
                    }
                } else if let message = session.activity?["userMessage"]?.string, !message.isEmpty {
                    if let sender = ConversationHistory.sender(from: session.activity?["userMessageFrom"]) {
                        VStack(alignment: .leading, spacing: 6) {
                            Text(sender).font(.subheadline.bold()).foregroundStyle(.secondary)
                            Text(verbatim: message).textSelection(.enabled)
                        }
                    } else {
                        ConversationPrompt(message: DeliveryEnvelopeDisplay.text(message))
                    }
                }
                activity
                if !responseIsEarlier {
                    response
                }
                delegates
                if let question = session.question {
                    questionView(question)
                }
                if let host = queueHost {
                    QueuedReplies(host: host, session: session, ended: ended)
                }
            }
            .frame(maxWidth: 760, alignment: .leading)
            #if os(macOS)
                .padding(.horizontal, 24)
            #else
                .padding(.horizontal, 18)
            #endif
                .padding(.vertical, 24)
                .frame(maxWidth: .infinity)
        }
        .scrollPosition($position)
        .onScrollGeometryChange(for: CGFloat.self) { geometry in
            max(0, geometry.contentSize.height - geometry.containerSize.height)
        } action: { previous, extent in
            // The first history page can make a previously short transcript scrollable.
            // Keep the live turn in view without pulling someone out of earlier messages.
            if previous == 0, extent > 0, !position.isPositionedByUser {
                position.scrollTo(edge: .bottom)
            }
        }
        .onScrollGeometryChange(for: Bool.self) { geometry in
            geometry.contentSize.height - geometry.visibleRect.maxY > 100
        } action: { _, away in showJump = away }
        .overlay(alignment: .bottom) {
            if showJump {
                Button("Jump to latest", systemImage: "arrow.down") {
                    position.scrollTo(edge: .bottom)
                }
                .buttonStyle(.glass).labelStyle(.iconOnly).buttonBorderShape(.circle)
                .controlSize(.large).help("Jump to latest").padding(.bottom, 8)
            }
        }
        .defaultScrollAnchor(.bottom, for: .initialOffset)
        .defaultScrollAnchor(.bottom, for: .sizeChanges)
        .scrollDismissesKeyboard(.interactively)
        #if os(macOS)
            .background(Color(nsColor: .textBackgroundColor))
        #else
            .navigationBarTitleDisplayMode(.inline)
        #endif
            .navigationTitle(session.title)
            .toolbar {
                ToolbarItem {
                    Button("Session Details", systemImage: "info.circle") { infoPresented = true }
                        .labelStyle(.iconOnly)
                        .help("Session details")
                }
            }
            .sheet(isPresented: $infoPresented) { information }
            .sheet(item: $selectedDelegate, onDismiss: {
                let action = pendingStop
                pendingStop = nil
                action?()
            }) { selection in
                DelegateInspector(session: session, delegateID: selection.id, onLoad: selection.load,
                                  onSelect: { selectedDelegate = DelegateSelection(id: $0, load: selection.load, ask: selection.ask) },
                                  onAskMainToStop: selection.ask != nil && onAskMainToStop != nil ? {
                                      pendingStop = { selection.ask?(selection.id) }
                                      selectedDelegate = nil
                                  } : nil)
                    .id(session.id + ":" + selection.id)
            }
            .onChange(of: session.id) {
                historyExpanded = false
                fullSession = nil
            }
    }

    @ViewBuilder private var response: some View {
        if let response = session.response, !response.isEmpty {
            BridgeMarkdown(response).textSelection(.enabled)
        }
        if session.responseTruncated {
            Text(session.response?.isEmpty == false ? "Earlier response text was omitted by the host." : "The main agent’s response was omitted by the host’s message limit.")
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    @ViewBuilder private var activity: some View {
        let tool = session.activity?["currentTool"]
        let hasTool = tool != nil && tool != .null
        let hasDetails = showDetails && (session.reasoning?.isEmpty == false || onLoadHistory != nil)
        let summary = Text("\(session.agent.capitalized) · \(session.statusText)").foregroundStyle(.secondary)
        if hasTool || hasDetails {
            DisclosureGroup(isExpanded: $historyExpanded) {
                if historyExpanded {
                    VStack(alignment: .leading, spacing: 14) {
                        if hasTool, let tool {
                            Label(tool["name"]?.string ?? "Tool", systemImage: "terminal")
                                .font(.body.monospaced()).textSelection(.enabled)
                            if let summary = tool["summary"]?.string {
                                Text(summary).foregroundStyle(.secondary).textSelection(.enabled)
                            }
                        }
                        if showDetails, let reasoning = session.reasoning, !reasoning.isEmpty {
                            Text("Reasoning").font(.headline)
                            BridgeMarkdown(reasoning).textSelection(.enabled)
                        }
                        if showDetails, let onLoadHistory {
                            Text("Tool history").font(.headline)
                            SessionHistoryView(sessionID: session.id, updatedAt: session.updatedAt, onLoad: onLoadHistory) {
                                fullSession = $0
                            }
                            .id(session.id)
                            .textSelection(.enabled)
                        }
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.top, 10)
                }
            } label: {
                summary.accessibilityHint("Show or hide agent activity")
            }
        } else {
            summary
        }
    }

    private func questionView(_ question: JSONValue) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(session.waitingOn == nil ? "Main agent asks" : session.statusText)
                .font(.headline).accessibilityAddTraits(.isHeader)
            if question["kind"]?.string == "approval" {
                ApprovalMessage(question["message"]?.string ?? "")
            } else {
                BridgeMarkdown(question["message"]?.string ?? "This session is waiting for an answer.").textSelection(.enabled)
            }
            Label(canAnswer ? "Use Answer to respond" : "Answer at the machine", systemImage: canAnswer ? "questionmark.bubble" : "desktopcomputer")
                .font(.callout).foregroundStyle(.secondary)
            if let readOnlyReason {
                Text(readOnlyReason).font(.caption).foregroundStyle(.secondary).textSelection(.enabled)
            }
            if question["truncated"]?.bool == true {
                Text("The complete question is available at the machine.").font(.caption)
            }
        }
        .padding(.leading, 16)
        .overlay(alignment: .leading) { Capsule().fill(.orange).frame(width: 3) }
    }

    @ViewBuilder private var delegates: some View {
        let groups = BridgeDelegatePresentation.groups(session.delegates)
        if SessionPresentation.backgroundSummary(session: session) != nil || !session.delegates.isEmpty || session.delegatesMore > 0 {
            DisclosureGroup(isExpanded: $backgroundExpanded) {
                VStack(alignment: .leading, spacing: 12) {
                    DelegateRows(entries: groups.active, all: session.delegates, onSelect: selectDelegate)
                    if !groups.finished.isEmpty {
                        DisclosureGroup("\(groups.finished.count) finished", isExpanded: $finishedExpanded) {
                            DelegateRows(entries: groups.finished, all: session.delegates, onSelect: selectDelegate)
                        }
                    }
                    if session.delegatesMore > 0 {
                        Text("\(session.delegatesMore) more delegates not listed by the host.").font(.caption).foregroundStyle(.secondary)
                    }
                    let events = BridgeDelegatePresentation.events(session.delegates)
                    if !events.isEmpty {
                        DisclosureGroup("Delegate activity") {
                            ForEach(events) { event in
                                VStack(alignment: .leading, spacing: 4) {
                                    if let id = event.delegateID {
                                        Button(event.text) { selectDelegate(id) }.buttonStyle(.borderless)
                                    } else {
                                        Text(event.text).textSelection(.enabled)
                                    }
                                    Text(SessionPresentation.timestamp(event.at)).font(.caption).foregroundStyle(.secondary)
                                }
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .padding(.top, 8)
                            }
                        }
                    }
                }.padding(.top, 10)
            } label: {
                Label(SessionPresentation.backgroundSummary(session: session) ?? "Background activity", systemImage: "square.stack.3d.up")
                    .foregroundStyle(.secondary)
                    .accessibilityLabel(SessionPresentation.backgroundSummary(session: session) ?? "Background activity")
            }
        }
    }

    private var information: some View {
        NavigationStack {
            Form {
                ForEach(SessionPresentation.details(session: session, fullSession: fullSession, machineName: machineName)) { detail in
                    LabeledContent(detail.label) {
                        Text(detail.value)
                            .fontDesign(detail.monospaced ? .monospaced : .default)
                            .multilineTextAlignment(.trailing)
                    }
                }
            }
            .formStyle(.grouped)
            .textSelection(.enabled)
            .navigationTitle("Session Details")
            .toolbar {
                ToolbarItem(placement: .confirmationAction) { Button("Done") { infoPresented = false } }
            }
        }
        #if os(macOS)
        .frame(minWidth: 420, idealWidth: 480, minHeight: 380, idealHeight: 520)
        #else
        .presentationDetents([.medium, .large])
        #endif
    }

    private func selectDelegate(_ id: String) {
        guard session.delegates.contains(where: { $0.id == id }) else { return }
        selectedDelegate = DelegateSelection(id: id, load: onLoadDelegate, ask: onAskMainToStop)
    }
}
