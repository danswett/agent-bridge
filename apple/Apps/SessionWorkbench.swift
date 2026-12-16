import AgentBridgeAppleCore
import SwiftUI

struct SessionWorkbench: View {
    @Bindable var store: BridgeStore
    @State private var search = ""
    @State private var focusRequest = UUID()
    #if os(macOS)
        @State private var localChats: [MacChat] = [MacChat()]
        @State private var showSearch = false
    #else
        @Environment(\.horizontalSizeClass) private var horizontalSize
    #endif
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
        @State private var pendingDestination: SessionDestination?

        private var availableDestination: SessionDestination? {
            guard store.hasStarted, !showingActions, !showingConnection, !showingMachines, !showingLaunch, renameDraft == nil else { return nil }
            return pendingDestination
        }

        private var feed: SessionFeed { SessionFeed(store) }
    #endif

    private var selected: SessionEntry? {
        (store.entries + store.endedEntries).first { $0.id == store.selectedSessionID }
    }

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

    private func focusSearch() {
        #if os(macOS)
            showSearch = true
        #endif
        searchFocused = true
    }

    private var filters: some View {
        Menu {
            if !searching {
                attentionToggle
            }
            Button("Search Sessions", systemImage: "magnifyingglass", action: focusSearch)
                .keyboardShortcut("k", modifiers: .command)
            Divider()
            Picker("Order", selection: $store.sortOrder) {
                Text("Your order").tag("manual"); Text("Most recent").tag("recent"); Text("Machine").tag("machine")
            }
            Picker("Machine", selection: $store.selectedMachine) {
                Text("All machines").tag(String?.none)
                ForEach(store.canonicalHosts) { host in Text(host.name).tag(Optional(host.id)) }
            }
            Divider()
            Button("Machines", systemImage: "desktopcomputer") { showingMachines = true }
            Button("Connection Settings", systemImage: "network") { showingConnection = true }
            Button("Reconnect", systemImage: "arrow.clockwise", action: store.connect).disabled(store.isSample || store.isFixture)
        } label: { Image(systemName: attention.isOn || store.selectedMachine != nil ? "line.3.horizontal.decrease.circle.fill" : "line.3.horizontal.decrease") }
            .accessibilityLabel("Session filters and connections")
    }

    #if os(macOS)
        private func selectBlankChat() {
            let chat = localChats.first(where: \.isBlank) ?? MacChat()
            if !localChats.contains(where: { $0 === chat }) { localChats.insert(chat, at: 0) }
            store.selectedSessionID = chat.id
        }

        private func newChat() {
            selectBlankChat()
            attention = NeedsYouFilter()
            store.selectedMachine = nil
            search = ""
            showSearch = false
        }

        private var visibleChats: [MacChat] {
            localChats.filter {
                !$0.isBlank && (searching ? $0.title.localizedCaseInsensitiveContains(search) : !attention.isOn && store.selectedMachine == nil)
            }
        }

        private var sidebarHeader: some View {
            VStack(alignment: .leading, spacing: 15) {
                HStack(spacing: 14) {
                    Text("Slipgates").font(.title2.bold())
                    Spacer(minLength: 4)
                    filters.menuIndicator(.hidden).menuStyle(.button).fixedSize()
                    Button("Search sessions", systemImage: "magnifyingglass", action: focusSearch)
                        .labelStyle(.iconOnly)
                        .help("Search sessions (⌘K)")
                }
                if showSearch || searching {
                    HStack {
                        TextField("Search all machines", text: $search).textFieldStyle(.plain)
                            .focused($searchFocused)
                            .onAppear { searchFocused = true }
                        Button("Close search", systemImage: "xmark.circle.fill") { search = ""; showSearch = false }
                            .labelStyle(.iconOnly).foregroundStyle(.secondary)
                    }
                    .padding(7).background(.quaternary, in: .rect(cornerRadius: 9))
                }
                HStack {
                    Button("New chat", systemImage: "square.and.pencil", action: newChat)
                        .font(.system(size: 14))
                        .help("Start a local chat on this Mac")
                        .keyboardShortcut("n", modifiers: .command)
                    Spacer()
                    Menu {
                        launchButton
                        NewLocalAgentButton()
                    } label: { Image(systemName: "chevron.down") }
                        .accessibilityLabel("More ways to start a session")
                        .menuIndicator(.hidden).menuStyle(.button).fixedSize()
                }
                if canLaunch {
                    Button("Launch or Resume", systemImage: "desktopcomputer") { showingLaunch = true }
                        .font(.system(size: 14))
                }
            }
            .buttonStyle(.plain)
            .padding(.horizontal, 18).padding(.vertical, 12)
        }

        private func close(_ chat: MacChat) {
            guard chat.running == nil else { return }
            localChats.removeAll { $0 === chat }
            if localChats.isEmpty { localChats.append(MacChat()) }
            if store.selectedSessionID == chat.id { store.selectedSessionID = nil }
        }

        private func stopLocalChats() {
            for chat in localChats { chat.stop() }
        }
    #endif

    private var sidebar: some View {
        let sessions = filtered
        let ended = searching || attention.isOn ? [] : store.endedEntries.filter { store.includesSelectedMachine($0.host) }
        let pinned = searching ? [] : sessions.filter { store.pinned.contains($0.id) }
        let rest = searching ? sessions : sessions.filter { !store.pinned.contains($0.id) }
        return VStack(spacing: 0) {
            #if os(macOS)
                sidebarHeader
            #endif
            List(selection: $store.selectedSessionID) {
                if !searching, !waiting.isEmpty || attention.isOn, !sessions.isEmpty || !ended.isEmpty {
                    attentionToggle.toggleStyle(.button)
                }
                if !pinned.isEmpty {
                    Section("Pinned") {
                        ForEach(pinned) { entry in row(entry) }
                    }
                }
                #if os(macOS)
                    if !visibleChats.isEmpty {
                        Section("On this Mac") {
                            ForEach(visibleChats) { chat in
                                NavigationLink(value: chat.id) {
                                    Label(chat.title, systemImage: chat.running == nil ? "bubble.left" : "circle.dashed")
                                        .font(.system(size: 14)).lineLimit(1)
                                }
                                .contextMenu {
                                    Button("Rename…", systemImage: "pencil") {
                                        renameDraft = RenameDraft(title: chat.title, hasCustomTitle: chat.displayTitle != nil, machine: "This Mac") { value in
                                            let title = try SessionTitle.normalized(value)
                                            chat.displayTitle = title.isEmpty ? nil : title
                                        }
                                    }
                                    .accessibilityIdentifier("session.rename")
                                    Button("Close Chat", systemImage: "xmark") { close(chat) }.disabled(chat.running != nil)
                                }
                            }
                        }
                    }
                #endif
                if !rest.isEmpty {
                    Section(searching ? "Search results" : "Sessions") {
                        ForEach(rest) { entry in row(entry) }
                    }
                }
                if !sessions.isEmpty {
                    if !searching, attention.isOn, waiting.isEmpty {
                        Text("Nothing else needs you").foregroundStyle(.secondary)
                    }
                    otherQuestions
                }
                if !ended.isEmpty {
                    Section("Recently ended") {
                        ForEach(ended) { entry in row(entry).opacity(0.6) }
                    }
                }
            }
            .overlay {
                if sessions.isEmpty, ended.isEmpty {
                    #if os(macOS)
                        if visibleChats.isEmpty { emptyState }
                    #else
                        emptyState
                    #endif
                }
            }
            connectionFooter
        }
        #if os(macOS)
        .navigationSplitViewColumnWidth(min: 236, ideal: 260, max: 420)
        #else
        .navigationTitle("Sessions")
        .navigationSplitViewColumnWidth(min: 260, ideal: 310, max: 440)
        .searchable(text: $search, prompt: "Search all machines")
        .searchFocused($searchFocused)
        .toolbar {
            ToolbarItem { filters }
            ToolbarItem(placement: .primaryAction) { launchButton }
        }
        #endif
    }

    var body: some View {
        NavigationSplitView {
            sidebar
        } detail: {
            if let entry = selected {
                detail(entry)
            } else {
                #if os(macOS)
                    if let chat = localChats.first(where: { $0.id == store.selectedSessionID }) {
                        MacChatView(store: store, chat: chat).id(chat.id)
                    } else if store.selectedSessionID == nil {
                        Color.clear.task {
                            guard store.selectedSessionID == nil else { return }
                            selectBlankChat()
                        }
                    } else {
                        ContentUnavailableView {
                            Label("Session unavailable", systemImage: "bubble.left")
                        } description: {
                            Text("Choose another session or start a chat on this Mac.")
                        } actions: {
                            Button("New chat", action: newChat).buttonStyle(.glass)
                        }
                    }
                #else
                    ContentUnavailableView("Select a session", systemImage: "bubble.left.and.bubble.right",
                                           description: Text("Activity and questions appear here."))
                #endif
            }
        }
        #if os(macOS)
        .toolbar {
            ToolbarItem(placement: .primaryAction) {
                Button("Machines", systemImage: "desktopcomputer") { showingMachines = true }
                    .help("Machines")
            }
        }
        .onDisappear { stopLocalChats() }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.willTerminateNotification)) { _ in stopLocalChats() }
        #endif
        .tint(Color.accentColor)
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
        .onOpenURL { url in
            guard let destination = SessionDestination(url: url) else { return }
            pendingDestination = destination
        }
        .onChange(of: availableDestination) { _, destination in
            guard let destination else { return }
            pendingDestination = nil
            search = ""
            store.selectedMachine = nil
            store.selectedSessionID = nil
            attention.set(destination == .waiting, waiting: waiting)
        }
        .alert("Session updates", isPresented: Binding(get: { glances.problem != nil }, set: { if !$0 { glances.problem = nil } })) {
            Button("OK", role: .cancel) {}
        } message: {
            Text(glances.problem ?? "")
        }
        #endif
        .onChange(of: waiting) { _, ids in attention.remember(ids) }
        .onChange(of: store.activeOrigin) { previous, _ in
            if previous != nil { attention = NeedsYouFilter() }
        }
        .onChange(of: store.account?.accountId) { previous, _ in
            #if os(macOS)
                if !localChats.contains(where: { $0.id == store.selectedSessionID }) { store.selectedSessionID = nil }
            #else
                store.selectedSessionID = nil
            #endif
            if previous != nil { attention = NeedsYouFilter() }
        }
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
            #if os(iOS)
                if horizontalSize == .compact {
                    ToolbarItem { activityButton }
                }
            #endif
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
            focusRequest = UUID()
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
        .accessibilityIdentifier("connection.open")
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
