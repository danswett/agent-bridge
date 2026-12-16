import AgentBridgeAppleCore
import SwiftUI

struct SessionWorkbench: View {
    @Bindable var store: BridgeStore
    @State private var focusRequest = UUID()
    @State private var search = ""
    @State private var showingConnection = false
    @State private var showingMachines = false
    @State private var showingActions = false
    @State private var showingLaunch = false
    @State private var renameDraft: RenameDraft?
    @State private var attention = NeedsYouFilter()
    @FocusState private var searchFocused: Bool
    @Environment(\.openWindow) private var openWindow

    #if os(iOS)
        @Environment(\.scenePhase) private var phase
        @Environment(SessionGlances.self) private var glances
        private var feed: SessionFeed { SessionFeed(store) }
    #endif

    private var waiting: Set<String> {
        Set(store.entries.compactMap { $0.needsYou ? $0.id : nil })
    }

    private var searching: Bool {
        !search.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }

    private var canLaunch: Bool {
        store.hosts.contains { $0.can("sessions.launch") || $0.can("launch.trust") || $0.attempts["launch"] != nil }
    }

    private var launchButton: some View {
        Button("Launch or Resume", systemImage: "plus") { showingLaunch = true }
            .disabled(!canLaunch)
            .help("Launch or resume a session on a connected machine")
    }

    private var attentionToggle: some View {
        Toggle(isOn: Binding(get: { attention.isOn }, set: { attention.set($0, waiting: waiting) })) {
            Label("Needs you · \(waiting.count)", systemImage: "questionmark.bubble")
                .monospacedDigit()
        }
    }

    @ViewBuilder private var otherQuestions: some View {
        if attention.isOn, store.selectedMachine != nil, !searching {
            let count = store.entries.filter { $0.needsYou && !store.includesSelectedMachine($0.host) }.count
            if count > 0 {
                Button("\(count) more on other machines") { store.selectedMachine = nil }
            }
        }
    }

    private var selected: SessionEntry? {
        (store.entries + store.endedEntries).first { $0.id == store.selectedSessionID }
    }

    private var needsYou: [SessionEntry] {
        store.entries.filter { $0.session.question != nil }.sorted {
            ($0.session.question?["askedAt"]?.string ?? $0.session.updatedAt ?? "") < ($1.session.question?["askedAt"]?.string ?? $1.session.updatedAt ?? "")
        }
    }

    private var filtered: [SessionEntry] {
        let terms = search.split(whereSeparator: \.isWhitespace).map(String.init)
        let matched = store.entries.filter { entry in
            if !terms.isEmpty {
                let fields = [entry.session.title, entry.session.agent, entry.session.repository ?? "", entry.session.branch ?? "", entry.session.cwd ?? "", entry.machineName]
                return terms.allSatisfy { term in fields.contains { $0.localizedCaseInsensitiveContains(term) } }
            }
            return store.includesSelectedMachine(entry.host) && attention.includes(entry)
        }
        if !terms.isEmpty {
            let query = search.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            return matched.sorted {
                let leftPrefix = $0.session.title.lowercased().hasPrefix(query)
                let rightPrefix = $1.session.title.lowercased().hasPrefix(query)
                if leftPrefix != rightPrefix {
                    return leftPrefix
                }
                if $0.session.updatedAt != $1.session.updatedAt {
                    return ($0.session.updatedAt ?? "") > ($1.session.updatedAt ?? "")
                }
                return $0.id < $1.id
            }
        }
        return store.sorted(matched)
    }

    var body: some View {
        NavigationSplitView {
            List(selection: $store.selectedSessionID) {
                if search.isEmpty, !attention.isOn, !needsYou.isEmpty {
                    Section("Needs you · \(needsYou.count)") { ForEach(needsYou) { entry in row(entry) } }
                }
                Section(attention.isOn ? "Needs you" : search.isEmpty ? "Sessions" : "Search results") {
                    ForEach(filtered) { entry in row(entry) }
                }
                if search.isEmpty, !attention.isOn, !store.endedEntries.isEmpty {
                    Section("Recently ended") {
                        ForEach(store.endedEntries.filter { store.includesSelectedMachine($0.host) }) { entry in row(entry).opacity(0.6) }
                    }
                }
            }
            .overlay {
                if store.entries.isEmpty, store.endedEntries.isEmpty {
                    emptyState
                } else if filtered.isEmpty, !search.isEmpty {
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
                            Button("Search Sessions", systemImage: "magnifyingglass") { searchFocused = true }
                                .keyboardShortcut("k", modifiers: .command)
                            attentionToggle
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
                        } label: { Image(systemName: "line.3.horizontal.decrease") }
                            .accessibilityLabel("Session filters and connections")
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
        .safeAreaInset(edge: .bottom) { connectionFooter }
        .tint(.teal)
        .sheet(item: $renameDraft) { RenameSessionView(draft: $0) }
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
        #if os(iOS)
        .task(id: phase == .active && store.hasStarted ? feed : nil) {
            guard phase == .active, store.hasStarted else { return }
            await glances.refresh(feed)
        }
        #endif
        .onChange(of: waiting) { _, ids in attention.remember(ids) }
        .onChange(of: store.activeOrigin) { previous, _ in
            if previous != nil { attention = NeedsYouFilter() }
        }
        .onChange(of: store.account?.accountId) { store.selectedSessionID = nil; attention = NeedsYouFilter() }
    }

    private func row(_ entry: SessionEntry) -> some View {
        NavigationLink(value: entry.id) {
            SessionRow(entry: entry, pinned: store.pinned.contains(entry.id), unread: store.isUnread(entry))
        }
        #if DEBUG
        .accessibilityIdentifier("session.\(entry.id)")
        #endif
        .contextMenu {
            if let target = SessionRename(entry) {
                Button("Rename…", systemImage: "pencil") {
                    renameDraft = RenameDraft(title: entry.session.title, hasCustomTitle: entry.session.displayTitle != nil,
                                              machine: entry.machineName)
                    { value in
                        try await target.save(value, on: store.canonicalHosts)
                    }
                }
                .accessibilityIdentifier("session.rename")
                Divider()
            }
            Button(store.pinned.contains(entry.id) ? "Unpin" : "Pin", systemImage: "pin") { store.togglePin(entry.id) }
            Button("Move Up", systemImage: "arrow.up") { store.move(entry.id, by: -1) }
            Button("Move Down", systemImage: "arrow.down") { store.move(entry.id, by: 1) }
            Button("Mark Read") { store.markRead(entry) }
        }
    }

    private func detail(_ entry: SessionEntry) -> some View {
        let answerAvailable = canAnswer(entry)
        return VStack(spacing: 0) {
            SessionDetail(session: entry.session, readOnlyReason: entry.host?.readOnlyReason,
                          machineName: entry.machineName, canAnswer: answerAvailable,
                          onLoadHistory: entry.host.map { host in
                              { @MainActor @Sendable id in
                                  // Leaving the detail must not cancel the shared transport.
                                  try await Task { try await host.call("session.get", data: ["id": .string(id)]) }.value
                              }
                          }, onLoadDelegate: delegateLoader(for: entry), onAskMainToStop: delegateStopDraft(for: entry),
                          historyHost: entry.ended ? nil : entry.host.flatMap { $0.can("sessions.history") ? $0 : nil },
                          queueHost: entry.host, ended: entry.ended)
            if let host = entry.host, !entry.ended {
                SessionComposer(store: store, host: host, session: entry.session, connection: host.connectionID,
                                focusRequest: focusRequest, canAnswer: answerAvailable, showActions: { showingActions = true })
                    .id(host.connectionID)
            }
        }
        #if os(macOS)
        .background(Color(nsColor: .textBackgroundColor))
        #endif
        .id(entry.id)
        .toolbar {
            if let host = entry.host, !entry.ended,
               entry.session.question != nil || host.can("sessions.stop") || host.attempts["session:\(entry.session.id)"] != nil || host.attempts["stop:\(entry.session.id)"] != nil
            {
                ToolbarItem {
                    Button("Session actions", systemImage: "ellipsis") { showingActions = true }
                        .labelStyle(.iconOnly).help("Session actions")
                }
            }
        }
        .sheet(isPresented: $showingActions) {
            if let host = entry.host {
                SessionActions(sessionID: entry.session.id, host: host).id(entry.id)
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

    private var emptyMessage: (title: String, detail: String) {
        if store.isLive {
            return ("No active sessions", "Sessions appear when an agent starts on a connected machine.")
        }
        if store.isSigningIn {
            return ("Signing in", "Open Connection Settings to finish signing in with GitHub.")
        }
        if store.account != nil {
            return ("Waiting for machines", store.remoteStatus)
        }
        return (store.isConnecting ? "Connecting" : "Connect to Slipgates",
                store.signInStatus ?? "Follow your agents across your machines.")
    }

    @ViewBuilder private var emptyState: some View {
        if searching {
            ContentUnavailableView.search(text: search)
        } else if attention.isOn || store.selectedMachine != nil {
            ContentUnavailableView {
                Label(attention.isOn ? "No matching questions" : "No sessions on this machine", systemImage: "line.3.horizontal.decrease.circle")
            } actions: {
                otherQuestions
                Button("Show All Sessions") {
                    attention = NeedsYouFilter()
                    store.selectedMachine = nil
                }.buttonStyle(.glass)
            }
        } else {
            ContentUnavailableView {
                Label(emptyMessage.title, systemImage: "terminal")
            } description: {
                Text(emptyMessage.detail)
            } actions: {
                VStack(spacing: 12) {
                    if canLaunch {
                        Button("Launch or Resume") { showingLaunch = true }.buttonStyle(.glassProminent)
                    } else {
                        Button("Connection Settings") { showingConnection = true }.buttonStyle(.glassProminent)
                    }
                    if !store.isSample, !store.isFixture, !store.isLive {
                        Button("Explore Sample Sessions", action: store.showSamples).buttonStyle(.glass)
                    }
                }
            }
        }
    }

    private var connectionFooter: some View {
        VStack(spacing: 8) {
            if store.notifications.actionStatus != nil || store.hosts.contains(where: { $0.discoveryHold != nil }) {
                ViewThatFits(in: .vertical) {
                    notices.fixedSize(horizontal: false, vertical: true)
                    ScrollView { notices }
                }
                .frame(maxWidth: 520, maxHeight: 120)
                .padding(12)
                .glassEffect(in: .rect(cornerRadius: 20))
            }
            HStack(spacing: 8) {
                statusButton
                #if os(iOS)
                    activityButton.buttonStyle(.glass)
                #endif
            }
        }
        .font(.callout)
        .padding([.horizontal, .bottom], 12)
    }

    #if os(iOS)
        @ViewBuilder private var activityButton: some View {
            if glances.following || (feed.counts?.total ?? 0) > 0 {
                Button(glances.following ? "End Live Activity" : "Start Live Activity",
                       systemImage: glances.following ? "waveform.circle.fill" : "waveform.circle")
                {
                    Task { await glances.toggle(feed) }
                }
                .labelStyle(.iconOnly)
                .controlSize(.large)
                .help(glances.following ? "End Live Activity" : "Start Live Activity")
            }
        }
    #endif

    private var statusButton: some View {
        Button { showingConnection = true } label: {
            HStack(spacing: 8) {
                // AppKit probes the sidebar at near-zero width on launch. An
                // unrestricted label then makes every character a line and
                // sets that height as the minimum for both split columns.
                Label(store.connectionStatus, systemImage: store.isLive ? "checkmark.circle" : "network")
                    .lineLimit(2)
                    .help(store.connectionStatus)
                Spacer(minLength: 0)
                Image(systemName: "gearshape").accessibilityHidden(true)
            }.contentShape(.rect)
                .padding(.horizontal, 4).padding(.vertical, 9)
        }
        .buttonStyle(.plain)
        .foregroundStyle(.secondary)
        .accessibilityHint("Open connection settings")
    }

    private var notices: some View {
        VStack(alignment: .leading, spacing: 8) {
            if let actionStatus = store.notifications.actionStatus {
                HStack(alignment: .top) {
                    Label(actionStatus, systemImage: "bubble.left")
                    Spacer(minLength: 8)
                    Button("Dismiss action result", systemImage: "xmark", action: store.notifications.dismissActionStatus)
                        .labelStyle(.iconOnly)
                }
            }
            ForEach(store.hosts.filter { $0.discoveryHold != nil }) { host in
                Label("\(host.name): \(host.discoveryHold ?? "")", systemImage: "exclamationmark.triangle")
            }
        }
    }
}
