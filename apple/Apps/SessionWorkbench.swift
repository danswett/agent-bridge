import AgentBridgeAppleCore
import SwiftUI

struct SessionWorkbench: View {
    @Bindable var store: BridgeStore
    @State private var search = ""
    @State private var showingConnection = false
    @State private var showingMachines = false
    @State private var showingActions = false
    @State private var showingLaunch = false
    @State private var needsOnly = false
    @State private var retained: [String] = []
    @FocusState private var searchFocused: Bool
    @Environment(\.openWindow) private var openWindow

    private var selected: SessionEntry? {
        (store.entries + store.endedEntries).first { $0.id == store.selectedSessionID }
    }

    private var searching: Bool {
        !search.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }

    private var canNavigateQuestions: Bool {
        !searching && !searchFocused && !showingConnection && !showingMachines && !showingLaunch && !showingActions
    }

    private func nextWaitingSession() {
        // A question can be answered elsewhere while the menu is still open.
        guard canNavigateQuestions else { return }
        let current = SessionAttentionList(store.entries, samples: store.isSample, includes: { store.includesSelectedMachine($0.host) })
        if let id = current.nextWaitingID(after: store.selectedSessionID) {
            store.selectedSessionID = id
        }
    }

    private func matches(_ entries: [SessionEntry]) -> [SessionEntry] {
        guard searching else { return store.sorted(entries.filter { store.includesSelectedMachine($0.host) }) }
        return SessionPresentation.search(entries: entries, query: search, session: { $0.session },
                                          machineName: { $0.machineName }, identity: { $0.id })
    }

    var body: some View {
        let entries = store.entries
        let attention = SessionAttentionList(entries, samples: store.isSample, includes: { store.includesSelectedMachine($0.host) })
        let filtering = needsOnly && !searching
        let matches = matches(entries)
        let filtered = filtering ? attention.rows(in: matches, retaining: retained) : matches
        let count = attention.waiting.count
        let canAdvance = canNavigateQuestions && !attention.scoped.isEmpty
        NavigationSplitView {
            List(selection: $store.selectedSessionID) {
                #if os(macOS)
                    if !searching, count > 0 || needsOnly {
                        Toggle(isOn: $needsOnly) {
                            Label("Needs you · \(count)", systemImage: "questionmark.bubble")
                        }
                        .toggleStyle(.button)
                    }
                #endif
                if !filtered.isEmpty {
                    Section(searching ? "Results across all machines" : filtering ? "Needs you · \(attention.scoped.count)" : "Sessions") {
                        ForEach(filtered) { entry in row(entry) }
                    }
                }
                if filtering {
                    if attention.elsewhere > 0 {
                        Button("\(attention.elsewhere) more on other machines") { store.selectedMachine = nil }
                    } else if count == 0 {
                        Text("Nothing else needs you").foregroundStyle(.secondary)
                    }
                }
                if !searching, !needsOnly, !store.endedEntries.isEmpty {
                    Section("Recently ended") {
                        ForEach(store.endedEntries.filter { store.includesSelectedMachine($0.host) }) { entry in row(entry).opacity(0.6) }
                    }
                }
            }
            .overlay {
                if !filtering, !searching, entries.isEmpty, store.endedEntries.isEmpty {
                    emptyState
                } else if filtered.isEmpty, searching {
                    ContentUnavailableView.search(text: search)
                }
            }
            .navigationTitle("Sessions")
            .navigationSplitViewColumnWidth(min: 260, ideal: 330, max: 440)
            #if os(macOS)
                .frame(minWidth: 260)
            #endif
                .searchable(text: $search, prompt: "Search all machines")
                .searchFocused($searchFocused)
                .toolbar {
                    ToolbarItem {
                        Menu {
                            Toggle("Needs you · \(count)", isOn: $needsOnly)
                                .disabled(searching)
                            Button("Search Sessions", systemImage: "magnifyingglass") { searchFocused = true }
                                .keyboardShortcut("k", modifiers: .command)
                            Button("Next Waiting Session", systemImage: "arrow.right.circle", action: nextWaitingSession)
                                .disabled(!canAdvance)
                            Picker("Order", selection: $store.sortOrder) {
                                Text("Your order").tag("manual"); Text("Most recent").tag("recent"); Text("Machine").tag("machine")
                            }
                            Picker("Machine", selection: $store.selectedMachine) {
                                Text("All machines").tag(String?.none)
                                ForEach(store.canonicalHosts) { host in Text(host.name).tag(Optional(host.id)) }
                            }
                            Button("Machines", systemImage: "desktopcomputer") { showingMachines = true }
                            Button("Connection Settings", systemImage: "network") { showingConnection = true }
                            Button("Reconnect", systemImage: "arrow.clockwise", action: store.connect).disabled(store.isSample || store.isFixture)
                            Button("Launch or Resume", systemImage: "plus") { showingLaunch = true }
                                .disabled(!store.hosts.contains { $0.can("sessions.launch") || $0.capabilities.contains("launch.trust") || $0.attempts["launch"] != nil })
                        } label: {
                            HStack(spacing: 4) {
                                Image(systemName: needsOnly && !searching ? "line.3.horizontal.decrease.circle.fill" : "line.3.horizontal.decrease")
                                #if os(iOS)
                                    if count > 0 || needsOnly {
                                        Text("\(count)").monospacedDigit()
                                    }
                                #endif
                            }
                        }
                        .accessibilityLabel("Session filters and connections. Needs you · \(count)")
                    }
                    ToolbarItem {
                        Button("Machines", systemImage: "desktopcomputer") { showingMachines = true }
                    }
                }
        } detail: {
            if let entry = selected {
                detail(entry)
            } else {
                ContentUnavailableView("Select a session", systemImage: "terminal", description: Text("Activity and questions appear here."))
            }
        }
        .onChange(of: filtering ? attention.retainedIDs(visible: filtered, previous: retained) : [], initial: true) { _, ids in
            if filtering { retained = ids }
        }
        .onChange(of: needsOnly) {
            if !needsOnly { retained = [] }
        }
        .onChange(of: store.activeOrigin) { retained = [] }
        .onChange(of: store.activeAccountID) { retained = [] }
        .safeAreaInset(edge: .bottom) { connectionFooter }
        .focusedSceneValue(\.nextWaitingSession, canAdvance ? nextWaitingSession : nil)
        .tint(.teal)
        .sheet(isPresented: $showingConnection) { ConnectionView(store: store) }
        .sheet(isPresented: $showingMachines) { MachinesView(store: store) }
        .sheet(isPresented: $showingLaunch) { LaunchView(store: store) }
        .task {
            store.onOpenSession = {
                #if os(macOS)
                    openWindow(id: "workbench")
                    NSApp.activate(ignoringOtherApps: true)
                #endif
            }
            store.notifications.setForeground(true)
            store.startOnce()
        }
        .onChange(of: store.selectedSessionID) {
            store.notifications.focus(machineID: selected?.host?.hello?["machine"]?["id"]?.string, sessionID: selected?.session.id)
            if let selected {
                store.markRead(selected)
            }
        }
        .onChange(of: selected?.session.updatedAt) {
            if let selected {
                store.markRead(selected)
            }
        }
        .onChange(of: store.account?.accountId) { store.selectedSessionID = nil }
    }

    private func row(_ entry: SessionEntry) -> some View {
        NavigationLink(value: entry.id) {
            VStack(alignment: .leading, spacing: 4) {
                SessionRow(session: entry.session)
                HStack(spacing: 6) {
                    if store.pinned.contains(entry.id) {
                        Image(systemName: "pin.fill")
                    }
                    if store.isUnread(entry) {
                        Circle().frame(width: 6, height: 6).accessibilityLabel("Unread")
                    }
                    Text(entry.machineName)
                    if entry.ended {
                        Text("Ended")
                    } else if entry.host?.isLive == false {
                        Text("Offline")
                    }
                }.font(.caption2).foregroundStyle(.secondary)
            }
        }
        .contextMenu {
            Button(store.pinned.contains(entry.id) ? "Unpin" : "Pin", systemImage: "pin") { store.togglePin(entry.id) }
            Button("Move Up", systemImage: "arrow.up") { store.move(entry.id, by: -1) }
            Button("Move Down", systemImage: "arrow.down") { store.move(entry.id, by: 1) }
            Button("Mark Read") { store.markRead(entry) }
        }
    }

    private func detail(_ entry: SessionEntry) -> some View {
        let answerAvailable = canAnswer(entry)
        return SessionDetail(session: entry.session, readOnlyReason: entry.host?.readOnlyReason,
                             machineName: entry.machineName, canAnswer: answerAvailable,
                             onLoadHistory: entry.host.map { host in
                                 { @MainActor @Sendable id in
                                     // Leaving the detail must not cancel the shared transport.
                                     try await Task { try await host.call("session.get", data: ["id": .string(id)]) }.value
                                 }
                             }, onLoadDelegate: delegateLoader(for: entry), onAskMainToStop: delegateStopDraft(for: entry))
            .id(entry.id)
            .toolbar {
                if let host = entry.host, !entry.ended {
                    ToolbarItem {
                        Button(entry.session.question == nil ? "Reply / Actions" : answerAvailable ? "Answer" : "View Question", systemImage: entry.session.question == nil ? "paperplane" : "questionmark.bubble") { showingActions = true }
                            .disabled(!host.isLive)
                    }
                }
            }
            .sheet(isPresented: $showingActions) {
                if let host = entry.host {
                    SessionActions(sessionID: entry.session.id, store: store, host: host).id(entry.id)
                }
            }
    }

    private func canAnswer(_ entry: SessionEntry) -> Bool {
        guard !entry.ended, let host = entry.host, host.can("sessions.answer"), host.readOnlyReason == nil,
              let raw = entry.session.question, let question = BridgeQuestion(json: raw) else { return false }
        return question.readOnlyReason(capabilities: host.capabilities, sessionAgent: entry.session.agent) == nil
    }

    private func delegateLoader(for entry: SessionEntry) -> (@MainActor (String, String) async throws -> JSONValue)? {
        guard let host = entry.host, !entry.ended else { return nil }
        let connection = host.connectionID
        return { sessionID, delegateID in
            guard sessionID == entry.session.id, store.selectedSessionID == entry.id,
                  host.sessions.first(where: { $0.id == sessionID })?.delegates.contains(where: { $0.id == delegateID }) == true
            else {
                throw BridgeOperationError("This delegate is no longer selected or listed.")
            }
            // The selection owns the connection; navigating away must not cancel the shared channel.
            let result = try await Task {
                try await host.call("session.get", data: ["id": .string(sessionID), "agent": .string(delegateID)], onlyOn: connection)
            }.value
            guard store.selectedSessionID == entry.id else { throw BridgeOperationError("The selected session changed.") }
            return result
        }
    }

    private func delegateStopDraft(for entry: SessionEntry) -> (@MainActor (String) -> Void)? {
        guard let host = entry.host, !entry.ended, host.can("sessions.reply"), entry.session.question == nil else { return nil }
        let connection = host.connectionID
        return { id in
            guard store.selectedSessionID == entry.id, host.connectionID == connection, host.can("sessions.reply"),
                  let session = host.sessions.first(where: { $0.id == entry.session.id }), session.question == nil,
                  session.delegates.contains(where: { $0.id == id && $0.status != "ended" }),
                  let draft = BridgeDelegatePresentation.stopDraft(delegateID: id, existing: host.replyDrafts[session.id] ?? "") else { return }
            host.replyDrafts[session.id] = draft
            showingActions = true
        }
    }

    private var emptyState: some View {
        ContentUnavailableView {
            Label(store.isConnecting ? "Connecting" : store.isLive ? "No active sessions" : "Connect to \(Brand.shortName)", systemImage: "terminal")
        } description: {
            Text(store.isLive ? "Sessions appear when an agent starts on a connected machine." : "Follow your agents across your machines.")
        } actions: {
            Button("Connection Settings") { showingConnection = true }
            if !store.isSample {
                Button("Explore Sample Sessions", action: store.showSamples)
            }
        }
    }

    private var connectionFooter: some View {
        VStack(alignment: .leading, spacing: 4) {
            if let actionStatus = store.notifications.actionStatus {
                HStack(alignment: .top) {
                    Label(actionStatus, systemImage: "bubble.left")
                    Spacer(minLength: 8)
                    Button("Dismiss action result", systemImage: "xmark", action: store.notifications.dismissActionStatus)
                        .labelStyle(.iconOnly)
                }
            }
            Label(store.connectionStatus, systemImage: store.isLive ? "checkmark.circle" : "network")
            ForEach(store.hosts.filter { $0.discoveryHold != nil }) { host in
                Label("\(host.name): \(host.discoveryHold ?? "")", systemImage: "exclamationmark.triangle")
            }
        }
        .font(.caption).foregroundStyle(.secondary)
        .frame(maxWidth: .infinity, alignment: .leading).padding(12).background(.bar)
        .accessibilityElement(children: .combine)
    }
}
