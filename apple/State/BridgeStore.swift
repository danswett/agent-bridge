import AgentBridgeAppleCore
import Foundation
import Observation
import SwiftUI

@MainActor
struct SessionEntry: Identifiable {
    nonisolated let id: String
    nonisolated let machineID: String
    let session: BridgeSession
    let host: HostStore?
    var ended = false
    var machineName: String {
        host?.name ?? "Sample workspace"
    }

    var orderKey: String {
        SessionOrder.key(machine: machineID, session: session.id)
    }

    init(session: BridgeSession, host: HostStore?, ended: Bool = false) {
        machineID = host?.hello?["machine"]?["id"]?.string ?? host?.id ?? "sample"
        id = "\(machineID):\(session.id)"
        self.session = session
        self.host = host
        self.ended = ended
    }
}

@MainActor @Observable
final class BridgeStore {
    private(set) var hosts: [HostStore] = []
    private(set) var roster: [RelayMachine] = []
    private(set) var remoteStatus = "Not signed in"
    private(set) var account: RelayAccount?
    private(set) var signInCode: RelayDeviceCode?
    private(set) var signInStatus: String?
    private(set) var isSigningIn = false
    private(set) var isSample = false
    private(set) var isFixture = false
    private(set) var cachedUsage: JSONValue?
    private(set) var cacheStatus: String?
    var onOpenSession: (() -> Void)?
    @ObservationIgnored lazy var notifications = BridgeNotificationManager()
    @ObservationIgnored private let usageCache = BridgeUsageCache()
    @ObservationIgnored private lazy var usageLifecycle = BridgeUsageLifecycle(cache: usageCache)
    @ObservationIgnored private var cacheSession: BridgeUsageCacheSession?
    @ObservationIgnored private var hasRosterSnapshot = false
    @ObservationIgnored private var usageRoster = Set<String>()
    @ObservationIgnored private var usageRosterRevision = 0
    @ObservationIgnored private var pendingSelection: (machine: String, session: String)?
    private(set) var activeOrigin: String?
    private(set) var activeAccountID: String?
    var profile = UserDefaults.standard.string(forKey: "bridgeProfile") ?? "default"
    var relayAddress = UserDefaults.standard.string(forKey: "bridgeRelay") ?? "https://relay.slipgates.com"
    var deviceName = UserDefaults.standard.string(forKey: "bridgeDeviceName") ?? "Apple client"
    var selectedMachine: String?
    var selectedSessionID: String?
    var launchDrafts: [String: BridgeLaunchDraft] = [:]
    private var hasStarted = false
    @ObservationIgnored private var mobileLifecycle = MobileConnectionLifecycle()
    /// "manual" (Your order), "recent" or "machine": the scope's SessionOrder sort. bridgeSort is still
    /// written so an older build keeps the choice.
    var sortOrder: String {
        get {
            _ = orderRevision
            return order.sort == .yours ? "manual" : order.sort.rawValue
        }
        set {
            order.sort = SessionSort(rawValue: newValue == "manual" ? "yours" : newValue) ?? .yours
            UserDefaults.standard.set(newValue, forKey: "bridgeSort")
            orderRevision += 1
        }
    }

    /// The list's order, pins and groups, kept per preference scope (AppleCore SessionOrder). Not
    /// observable itself: every change bumps orderRevision.
    @ObservationIgnored private(set) var order = SessionOrder()
    private var orderRevision = 0
    private(set) var readVersions: [String: String] = [:]
    /// The scope's order roaming (#759 Phase 1), once the relay identity is known; rebuilt with the order.
    @ObservationIgnored private var roaming: OrderRoaming?
    @ObservationIgnored private var roamTask: Task<Void, Never>?
    @ObservationIgnored private var roamTicker: Task<Void, Never>?
    @ObservationIgnored private var appShown = true
    /// What holds the list still: the pointer over it, a touch scrolling it. Empty is the PWA's quiet list.
    @ObservationIgnored private var listHolds: Set<String> = []
    private var roamRevision = 0
    /// The "Sync session order" switch's second line.
    private(set) var roamStatus = ""

    var canSyncOrder: Bool {
        _ = roamRevision
        return roaming != nil
    }

    /// Off until turned on, per account, under the PWA's key (OrderRoaming.switchKey).
    var syncOrder: Bool {
        get {
            _ = roamRevision
            return roaming?.enabled ?? false
        }
        set {
            guard let roaming else { return }
            Task {
                do {
                    try await roaming.setEnabled(newValue)
                } catch {
                    roamStatus = BridgeShownError.sentence(for: error)
                }
                roamRevision += 1
            }
        }
    }

    @ObservationIgnored private var relay: RelayBridge?
    @ObservationIgnored private var relayTask: Task<Void, Never>?
    @ObservationIgnored private var signInTask: Task<Void, Never>?
    @ObservationIgnored private var generation = UUID()
    @ObservationIgnored private var signInGeneration = UUID()
    @ObservationIgnored private var hostRelays: [String: ObjectIdentifier] = [:]
    /// Which session (lower case) holds which role, from the relay's seat read (#4977 R9): what the
    /// session order's setHolders takes, so a successor keeps its predecessor's row.
    private(set) var roleHolders: [String: String] = [:]
    @ObservationIgnored private var seatReadsMade: RoleSeatReads?
    /// Built on first use, not as a stored initial value: that would be an isolated default argument.
    private var seatReads: RoleSeatReads {
        if let seatReadsMade {
            return seatReadsMade
        }
        let made = RoleSeatReads(
            read: { [weak self] () async throws -> [String: String]? in try await self?.relay?.seatRead() },
            apply: { [weak self] (holders: [String: String]) in self?.setRoleHolders(holders) }
        )
        seatReadsMade = made
        return made
    }

    /// Role-keyed rows follow the seats: a successor takes its predecessor's place, pin and group.
    func setRoleHolders(_ holders: [String: String]) {
        if roleHolders != holders { roleHolders = holders }
        if order.setHolders(holders) { orderRevision += 1 }
    }

    var isLive: Bool {
        hosts.contains { $0.isLive }
    }

    var isConnecting: Bool {
        hosts.contains { $0.isConnecting }
    }

    var entries: [SessionEntry] {
        if isSample {
            return SampleSessions.sessions.map { SessionEntry(session: $0, host: nil) }
        }
        return canonicalHosts.flatMap { host in host.sessions.map { SessionEntry(session: $0, host: host) } }
    }

    var canonicalHosts: [HostStore] {
        let groups = Dictionary(grouping: hosts) { $0.hello?["machine"]?["id"]?.string ?? $0.id }
        return groups.values.compactMap { group in
            group.sorted {
                if $0.isLive != $1.isLive {
                    return $0.isLive
                }
                if $0.isLocal != $1.isLocal {
                    return $0.isLocal
                }
                return $0.id < $1.id
            }.first
        }.sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
    }

    func includesSelectedMachine(_ host: HostStore?) -> Bool {
        guard let selectedMachine else { return true }
        guard let host else { return false }
        if host.id == selectedMachine {
            return true
        }
        guard let selected = hosts.first(where: { $0.id == selectedMachine }),
              let machineID = selected.hello?["machine"]?["id"]?.string else { return false }
        return host.hello?["machine"]?["id"]?.string == machineID
    }

    var endedEntries: [SessionEntry] {
        canonicalHosts.flatMap { host in host.endedSessions.map { SessionEntry(session: $0, host: host, ended: true) } }
    }

    var sessions: [BridgeSession] {
        entries.map(\.session)
    }

    var connectionStatus: String {
        if isFixture {
            return "Demo fixture · simulated actions · no live hosts"
        }
        if isSample {
            return "Sample sessions · not connected"
        }
        let connected = canonicalHosts.filter(\.isLive).count
        if connected > 0 {
            return "\(connected) \(connected == 1 ? "machine" : "machines") connected · \(entries.count) sessions"
        }
        return hosts.first?.status ?? remoteStatus
    }

    private var preferenceScope: String {
        "bridge.\(activeOrigin ?? "local").\(activeAccountID ?? "local")"
    }

    static func notificationTarget(machineID: String, sessionID: String, hosts: [HostStore]) -> SessionEntry? {
        guard let host = hosts.first(where: { $0.isLive && ($0.hello?["machine"]?["id"]?.string ?? $0.id) == machineID }),
              let session = host.sessions.first(where: { $0.id == sessionID }) else { return nil }
        return SessionEntry(session: session, host: host)
    }

    func startOnce() {
        guard !hasStarted else { return }
        hasStarted = true
        notifications.onSelectSession = { [weak self] machineID, sessionID in
            guard let self else { return }
            // A launch may precede its first upsert. A tapped notice refers to a
            // session we already saw and must never navigate on an unrelated update.
            pendingSelection = nil
            if let entry = Self.notificationTarget(machineID: machineID, sessionID: sessionID, hosts: canonicalHosts) {
                selectedSessionID = entry.id
            } else {
                notifications.feedback.report("This session is no longer available or its machine is offline.")
            }
            onOpenSession?()
        }
        notifications.onAction = { [weak self] request in
            guard let self, request.scope == preferenceScope,
                  let host = canonicalHosts.first(where: { ($0.hello?["machine"]?["id"]?.string ?? $0.id) == request.notice.machineID })
            else {
                return "Not sent. This account or machine is no longer connected. Review the session."
            }
            let token = generation
            return await BridgeNotificationDelivery.perform(request, host: host, scope: preferenceScope, onInterruptedRead: {
                if request.scope == self.preferenceScope {
                    self.notifications.feedback.interrupted(request)
                }
            }) { [self] in
                token == generation && request.scope == preferenceScope && hosts.contains(where: { $0 === host })
            }
        }
        Task { await notifications.refreshAuthorization() }
        #if DEBUG
            if ProcessInfo.processInfo.arguments.contains("--ui-fixture") {
                isFixture = true
                let fixture = PreviewHost()
                let host = HostStore(id: "preview", name: "Demo machine", isLocal: false) { await fixture.connect() }
                hosts = [host]
                host.start()
                selectedSessionID = "preview:preview-review"
                return
            }
        #endif
        if ProcessInfo.processInfo.arguments.contains("--sample-sessions") {
            showSamples()
            selectedSessionID = entries.first?.id
        } else {
            connect()
        }
    }

    func connect() {
        guard !isFixture else { return }
        let previousScope = preferenceScope
        disconnect()
        isSample = false
        isFixture = false
        hasRosterSnapshot = false
        loadPreferences()
        #if os(macOS)
            let chosenProfile = profile
            UserDefaults.standard.set(profile, forKey: "bridgeProfile")
            let localID = "local:\(profile)"
            hosts.filter { $0.isLocal && $0.id != localID }.forEach { $0.stop() }
            hosts.removeAll { $0.isLocal && $0.id != localID }
            notifications.retainMachines(knownMachineIDs)
            let local = hosts.first { $0.id == localID } ?? HostStore(id: localID, name: "This Mac", isLocal: true, replyMarks: .standard) {
                let transport = LocalBridge()
                let stream = try await transport.connect(path: LocalEndpoint.socketPath(profile: chosenProfile))
                return HostTransport(messages: stream, send: { try await transport.request($0, timeout: $1) },
                                     close: { await transport.disconnect() }, peerKey: nil)
            }
            if !hosts.contains(where: { $0.id == localID }) {
                hosts.append(local)
            }
            observe(local)
            local.start()
        #endif
        do {
            relayAddress = try RelayAddress.validated(relayAddress).absoluteString
            UserDefaults.standard.set(relayAddress, forKey: "bridgeRelay")
            UserDefaults.standard.set(deviceName, forKey: "bridgeDeviceName")
            if let data = try BridgeKeychain.load("account:\(relayAddress)") {
                account = try JSONDecoder().decode(RelayAccount.self, from: data)
            } else {
                account = nil
            }
            activeOrigin = relayAddress
            activeAccountID = account?.accountId
            if previousScope != preferenceScope {
                launchDrafts = [:]
                pendingSelection = nil
                notifications.clearAll()
                cachedUsage = nil
                cacheSession = nil
                hosts.removeAll { !$0.isLocal }
                roster = []
                hostRelays = [:]
                selectedMachine = nil
                // The other scope's seats: never adopted into this scope's order.
                roleHolders = [:]
            }
            loadPreferences()
            activateUsageCache()
            if let account {
                startRelay(account)
            } else {
                remoteStatus = "Sign in to connect your other machines"
            }
        } catch {
            account = nil
            activeAccountID = nil
            cachedUsage = nil
            cacheSession = nil
            cacheStatus = nil
            notifications.clearAll()
            usageLifecycle.deactivate()
            launchDrafts = [:]
            hosts.removeAll { !$0.isLocal }
            roster = []
            setRoleHolders([:])
            remoteStatus = BridgeShownError.sentence(for: error)
        }
    }

    func disconnect() {
        mobileLifecycle = MobileConnectionLifecycle()
        stopConnections()
    }

    private func stopConnections() {
        generation = UUID()
        relayTask?.cancel()
        relayTask = nil
        let old = relay
        relay = nil
        stopRoaming()
        seatReads.cancel()
        if let old {
            Task { await old.disconnect() }
        }
        hosts.forEach { $0.stop() }
        remoteStatus = "Disconnected"
    }

    func mobilePhaseChanged(_ phase: ScenePhase) {
        switch mobileLifecycle.transition(to: phase, started: hasStarted, preview: isSample || isFixture) {
        case .suspend: stopConnections()
        case .resume: connect()
        case .none: break
        }
    }

    func signIn() {
        guard !isFixture else { return }
        cancelSignIn()
        let token = signInGeneration
        isSigningIn = true
        signInStatus = "Requesting a sign-in code…"
        let address = relayAddress
        signInTask = Task {
            do {
                let address = try RelayAddress.validated(address).absoluteString
                let flow = try RelaySignIn(relay: address)
                let code = try await flow.start()
                guard token == signInGeneration else { return }
                signInCode = code
                signInStatus = "Enter this code on GitHub. This window will update when you finish."
                let signedIn = try await flow.wait(for: code)
                try Task.checkCancellation()
                guard token == signInGeneration else { return }
                try BridgeKeychain.save(JSONEncoder().encode(signedIn), name: "account:\(address)")
                relayAddress = address
                account = signedIn
                isSigningIn = false
                signInCode = nil
                signInStatus = "Signed in as \(signedIn.login)"
                connect()
            } catch {
                guard token == signInGeneration else { return }
                isSigningIn = false
                signInCode = nil
                signInStatus = BridgeShownError.signInSentence(for: error)
            }
        }
    }

    func cancelSignIn() {
        signInGeneration = UUID()
        signInTask?.cancel()
        signInTask = nil
        isSigningIn = false
        signInCode = nil
        signInStatus = nil
    }

    func signOut() {
        let oldOrigin = activeOrigin
        let oldAccount = activeAccountID
        let leaving = roaming
        cancelSignIn()
        disconnect()
        do {
            if let activeOrigin {
                try BridgeKeychain.remove("account:\(activeOrigin)")
            }
        } catch { remoteStatus = BridgeShownError.sentence(for: error); return }
        if let leaving {
            Task {
                do {
                    try await leaving.signedOut()
                } catch {
                    remoteStatus = BridgeShownError.sentence(for: error)
                }
            }
        }
        account = nil
        activeAccountID = nil
        roster = []
        pendingSelection = nil
        notifications.clearAll()
        cacheSession = nil
        cachedUsage = nil
        if let oldOrigin, let oldAccount {
            let clearing = usageLifecycle.clear(relay: oldOrigin, account: oldAccount)
            Task {
                do { try await clearing.value }
                catch { cacheStatus = "Could not clear saved usage. Try again." }
            }
        } else {
            usageLifecycle.deactivate()
        }
        hosts = []
        readVersions = [:]
        launchDrafts = [:]
        roleHolders = [:]
        selectedMachine = nil
        remoteStatus = "Signed out"
        connect()
    }

    private func startRelay(_ account: RelayAccount) {
        let token = generation
        let address = relayAddress
        let name = deviceName
        relayTask = Task {
            var delay = 1
            while !Task.isCancelled, token == generation {
                do {
                    let identity: NoiseKeyPair
                    if let bytes = try BridgeKeychain.load("identity:\(address):\(account.accountId)") {
                        identity = try NoiseKeyPair(rawRepresentation: bytes)
                    } else {
                        identity = NoiseKeyPair()
                        try BridgeKeychain.save(identity.rawRepresentation, name: "identity:\(address):\(account.accountId)")
                    }
                    makeRoaming(identity: identity)
                    let kind = "app"
                    let connection = try RelayBridge(relay: address, account: account, identity: identity, name: name, kind: kind)
                    relay = connection
                    remoteStatus = "Connecting to relay…"
                    let events = try await connection.connect()
                    try Task.checkCancellation()
                    guard token == generation else { await connection.disconnect(); return }
                    delay = 1
                    remoteStatus = "Signed in as \(account.login)"
                    seatReads.soon()
                    startRoaming(records: connection, relayAccount: account.accountId)
                    for try await event in events {
                        guard token == generation else { await connection.disconnect(); return }
                        switch event {
                        case let .presence(machines): applyPresence(machines, connection: connection)
                        }
                    }
                    throw RelayError.disconnected
                } catch {
                    guard token == generation else { return }
                    let old = relay
                    if let old {
                        await old.disconnect()
                    }
                    guard token == generation else { return }
                    relay = nil
                    stopRoaming()
                    hosts.filter { !$0.isLocal }.forEach { $0.stop() }
                    remoteStatus = BridgeShownError.reconnectingStatus(for: error)
                }
                do { try await Task.sleep(for: .seconds(delay)) } catch { return }
                delay = min(delay * 2, 30)
            }
        }
    }

    private func applyPresence(_ machines: [RelayMachine], connection: RelayBridge) {
        roster = machines
        notifications.retainMachines(knownMachineIDs)
        hasRosterSnapshot = true
        pruneCachedRoster()
        for host in hosts {
            if let usage = host.usage {
                cacheUsage(usage, from: host)
            }
        }
        for host in hosts where !host.isLocal && !machines.contains(where: { $0.id == host.id && $0.online }) {
            host.stop()
        }
        for machine in machines where machine.online {
            let existing = hosts.first { $0.id == machine.id }
            if let existing, existing.isRunning, hostRelays[machine.id] == ObjectIdentifier(connection) {
                continue
            }
            let provider: @Sendable () async throws -> HostTransport = {
                let channel = try await connection.open(peerID: machine.id)
                return HostTransport(messages: channel.messages, send: { try await channel.request($0, timeout: $1) },
                                     close: { await channel.disconnect() }, peerKey: channel.peerKey)
            }
            if let existing {
                existing.reconnect(provider: provider)
            } else {
                let host = HostStore(id: machine.id, name: machine.name, isLocal: false, replyMarks: .standard, provider: provider)
                observe(host)
                hosts.append(host)
                host.start()
            }
            hostRelays[machine.id] = ObjectIdentifier(connection)
        }
    }

    func showSamples() {
        notifications.clearAll()
        usageLifecycle.deactivate()
        cachedUsage = nil
        cacheSession = nil
        pendingSelection = nil
        disconnect(); hosts = []; isSample = true; selectedMachine = nil
        // Samples are arranged in memory, never into the scope's saved order.
        let sort = order.sort
        order = SessionOrder()
        order.sort = sort
        orderRevision += 1
    }

    func closeSamples() {
        isSample = false; connect()
    }

    func remoteHost(for host: HostStore) -> HostStore? {
        if !host.isLocal {
            return host
        }
        guard let machineID = host.hello?["machine"]?["id"]?.string else { return nil }
        return hosts.first { !$0.isLocal && $0.hello?["machine"]?["id"]?.string == machineID && $0.isLive }
    }

    func launchReceiptHost(for host: HostStore) -> HostStore {
        let candidates = launchHosts(for: host)
        if let pending = candidates.first(where: { $0.attempts["launch"]?.isSending == true || $0.attempts["launch"]?.uncertain == true }) {
            return pending
        }
        return candidates.filter { $0.attempts["launch"] != nil }.max {
            $0.attempts["launch"]!.firstSentAt < $1.attempts["launch"]!.firstSentAt
        } ?? remoteHost(for: host) ?? host
    }

    func performLaunch(_ operation: BridgeOperation, on host: HostStore) async {
        guard !launchHosts(for: host).contains(where: { $0.attempts["launch"]?.isSending == true || $0.attempts["launch"]?.uncertain == true }) else { return }
        await host.perform(operation, slot: "launch")
    }

    func reconcileTrust(questionID: String, on host: HostStore, result: JSONValue) {
        for candidate in launchHosts(for: host) {
            candidate.reconcileLaunchTrust(questionID: questionID, result: result)
        }
    }

    private func launchHosts(for host: HostStore) -> [HostStore] {
        let machineID = host.hello?["machine"]?["id"]?.string
        return hosts.filter { $0.id == host.id || machineID != nil && $0.hello?["machine"]?["id"]?.string == machineID }
    }

    func signingKey(for host: HostStore) throws -> Data {
        guard !host.isLocal, host.isLive, let key = host.peerKey,
              try RelayWire.deviceID(publicKey: key) == host.id,
              let activeOrigin, let activeAccountID, account?.accountId == activeAccountID,
              let identity = try BridgeKeychain.load("identity:\(activeOrigin):\(activeAccountID)")
        else {
            throw BridgeOperationError("Connect this machine through the signed-in relay before sending a signed command.")
        }
        return identity
    }

    func uploadBlob(_ url: URL, type: String?, to host: HostStore, onlyOn connection: UUID) async throws -> UUID {
        // Validate the composer's captured connection on this actor. Checking in
        // a separate actor hop would let reconnect replace it before upload starts.
        guard host.isLive, host.connectionID == connection else { throw BridgeOperationError("The machine connection changed. Attach the file again.") }
        guard !host.isLocal, host.can("sessions.attach.blob"), let relay, let activeOrigin else { throw RelayError.disconnected }
        let token = generation
        let (attachment, ticket, key) = try await RelayBlobUpload.prepare(file: url, name: url.lastPathComponent,
                                                                          type: type, recipient: host.id, relay: relay, origin: RelayAddress.validated(activeOrigin))
        return try await BridgeBlobStaging.confirm(attachment, ticket: ticket, key: key, capabilities: host.capabilities,
                                                   validateConnection: {
                                                       try await MainActor.run {
                                                           guard token == self.generation, host.connectionID == connection, host.isLive else { throw RelayError.disconnected }
                                                       }
                                                   }, send: { operation, timeout in
                                                       try await host.call(operation.op, data: operation.data, timeout: timeout, onlyOn: connection)
                                                   }, deleteBlob: {
                                                       try await relay.blobDelete(ticket: ticket, timeout: .seconds(5))
                                                   })
    }

    func forget(_ machineID: String) async throws {
        guard let relay, roster.contains(where: { $0.id == machineID && !$0.online }) else { throw RelayError.disconnected }
        let token = generation
        try await relay.forget(machineID: machineID)
        guard token == generation else { return }
        hosts.first { $0.id == machineID }?.stop()
        hosts.removeAll { $0.id == machineID }
        roster.removeAll { $0.id == machineID }
        hostRelays.removeValue(forKey: machineID)
        notifications.clear(machineID: machineID)
        if let cacheSession {
            let (allowed, revision) = usageMembership()
            try? await usageCache.prune(allowedMachineIDs: allowed, session: cacheSession, revision: revision)
            guard token == generation else { return }
            let report = try? await usageCache.report(session: cacheSession)
            guard token == generation, cacheSession == self.cacheSession, revision == usageRosterRevision else { return }
            cachedUsage = report
        }
    }

    private func observe(_ host: HostStore) {
        host.onMutationResult = { [weak self, weak host] operation, result in
            guard let self, let host, hosts.contains(where: { $0 === host }),
                  operation.op == "launch.trust.answer", let questionID = operation.data["question"]?.string else { return }
            reconcileTrust(questionID: questionID, on: host, result: result)
        }
        host.onDisconnected = { [weak self, weak host] in
            guard let self, let host, !isFixture, !isSample else { return }
            let machineID = host.hello?["machine"]?["id"]?.string ?? host.id
            if !hosts.contains(where: { $0.isLive && $0.hello?["machine"]?["id"]?.string == machineID }) {
                notifications.disconnect(machineID: machineID)
            }
        }
        host.onSessionsChanged = { [weak self, weak host] before, after, initial in
            guard let self, let host, !isFixture, !isSample else { return }
            registerSessions(after, host: host)
            resolvePendingSelection()
            // A synced list, a new session or one gone may move a role's seat: pwa/js/main.js readSeats.
            if initial || Set(after.map(\.id)) != Set(before.map(\.id)) {
                seatReads.soon()
            }
            let machineID = host.hello?["machine"]?["id"]?.string ?? host.id
            if !host.isLocal, hosts.contains(where: { $0.isLocal && $0.isLive && $0.hello?["machine"]?["id"]?.string == machineID }) {
                return
            }
            notifications.update(machineID: machineID, machineName: host.name, before: before, after: after, initialSnapshot: initial,
                                 capabilities: host.capabilities, scope: preferenceScope)
        }
        host.onUsageChanged = { [weak self, weak host] value in
            guard let self, let host, let value else { return }
            cacheUsage(value, from: host)
        }
    }

    private func activateUsageCache() {
        let token = generation
        guard let activeOrigin, let activeAccountID else { cacheSession = nil; usageLifecycle.deactivate(); return }
        let activation = usageLifecycle.activate(relay: activeOrigin, account: activeAccountID)
        Task {
            do {
                guard let lease = try await activation.value, token == generation else { return }
                let report = try await usageCache.report(session: lease)
                let status = await usageCache.statusMessage
                guard token == generation else { return }
                cacheSession = lease
                cachedUsage = report
                cacheStatus = status
                pruneCachedRoster()
                for host in hosts {
                    if let value = host.usage {
                        cacheUsage(value, from: host)
                    }
                }
            } catch {
                if token == generation {
                    cacheStatus = BridgeShownError.sentence(for: error)
                }
            }
        }
    }

    private func cacheUsage(_ value: JSONValue, from host: HostStore) {
        guard let lease = cacheSession, hasRosterSnapshot, !isFixture, !isSample else { return }
        let token = generation
        let machineID = host.hello?["machine"]?["id"]?.string ?? host.id
        Task {
            do {
                guard token == generation, lease == cacheSession else { return }
                let (allowed, revision) = usageMembership()
                let report = try await usageCache.merge(report: BridgeUsageReport(json: value), machineID: machineID,
                                                        machineName: host.name, allowedMachineIDs: allowed, session: lease, revision: revision)
                guard token == generation, lease == cacheSession, revision == usageRosterRevision else { return }
                cachedUsage = report
            } catch {
                if token == generation {
                    cacheStatus = BridgeShownError.sentence(for: error)
                }
            }
        }
    }

    private var knownMachineIDs: Set<String> {
        Set(roster.map(\.id) + hosts.filter(\.isLocal).compactMap { $0.hello?["machine"]?["id"]?.string })
    }

    private func usageMembership() -> (Set<String>, Int) {
        let allowed = knownMachineIDs
        if allowed != usageRoster {
            usageRosterRevision += 1; usageRoster = allowed
        }
        return (allowed, usageRosterRevision)
    }

    private func pruneCachedRoster() {
        guard hasRosterSnapshot, let lease = cacheSession else { return }
        let token = generation
        let (allowed, revision) = usageMembership()
        Task {
            do {
                guard token == generation, lease == cacheSession else { return }
                try await usageCache.prune(allowedMachineIDs: allowed, session: lease, revision: revision)
                let report = try await usageCache.report(session: lease)
                guard token == generation, lease == cacheSession, revision == usageRosterRevision else { return }
                cachedUsage = report
            } catch {
                if token == generation {
                    cacheStatus = BridgeShownError.sentence(for: error)
                }
            }
        }
    }

    func isPinned(_ entry: SessionEntry) -> Bool {
        _ = orderRevision
        return order.isPinned(entry.orderKey)
    }

    func togglePin(_ entry: SessionEntry) {
        order.setPinned(entry.orderKey, !order.isPinned(entry.orderKey))
        orderRevision += 1
    }

    func markRead(_ entry: SessionEntry) {
        readVersions[entry.id] = entry.session.updatedAt ?? ""
        UserDefaults.standard.set(readVersions, forKey: preferenceScope + ".read")
    }

    func isUnread(_ entry: SessionEntry) -> Bool {
        !entry.ended && readVersions[entry.id] != nil && readVersions[entry.id] != entry.session.updatedAt && entry.session.updatedAt != nil
    }

    private func resolvePendingSelection() {
        guard let pendingSelection,
              let entry = entries.first(where: { $0.session.id == pendingSelection.session && ($0.host?.hello?["machine"]?["id"]?.string ?? $0.host?.id) == pendingSelection.machine }) else { return }
        selectedSessionID = entry.id
        self.pendingSelection = nil
    }

    func openSession(_ sessionID: String, on host: HostStore) {
        pendingSelection = (host.hello?["machine"]?["id"]?.string ?? host.id, sessionID)
        resolvePendingSelection()
        onOpenSession?()
    }

    private func registerSessions(_ sessions: [BridgeSession], host: HostStore) {
        let machineID = host.hello?["machine"]?["id"]?.string ?? host.id
        // The host's whole synchronized list: rows it no longer has are forgotten, as in the PWA.
        order.synced(machine: machineID, liveIDs: Set(sessions.map(\.id)))
        orderRevision += 1
        let prefix = machineID + ":"
        let live = Set(sessions.map { prefix + $0.id })
        readVersions = readVersions.filter { !$0.key.hasPrefix(prefix) || $0.key.dropFirst(prefix.count).contains(":") || live.contains($0.key) }
        for session in sessions where readVersions[prefix + session.id] == nil {
            readVersions[prefix + session.id] = session.updatedAt ?? ""
        }
        UserDefaults.standard.set(readVersions, forKey: preferenceScope + ".read")
    }

    /// A drag among the rows on screen, in Your order. visible: the rows as the list last drew them;
    /// a stale list (rows since moved, gone or re-sorted) moves nothing.
    @discardableResult
    func move(_ offsets: IndexSet, to destination: Int, visible: [SessionEntry]) -> Bool {
        let keys = visible.map(\.orderKey)
        // A row since ended was forgotten: reject before sorted(), which would place it again.
        guard sortOrder == "manual", keys.allSatisfy({ order.isPlaced($0) }), sorted(visible).map(\.id) == visible.map(\.id),
              let next = SessionOrdering.moving(offsets, to: destination, visible: keys, pinned: Set(keys.filter { order.isPinned($0) })),
              order.permute(keys, to: next) else { return false }
        orderRevision += 1
        return true
    }

    /// Move Up (-1) or Move Down (1) among the rows on screen, within the row's pin group.
    @discardableResult
    func move(_ entry: SessionEntry, by distance: Int, visible: [SessionEntry]) -> Bool {
        guard let index = visible.firstIndex(where: { $0.id == entry.id }), distance == -1 || distance == 1 else { return false }
        return move(IndexSet(integer: index), to: distance < 0 ? index - 1 : index + 2, visible: visible)
    }

    func sorted(_ entries: [SessionEntry]) -> [SessionEntry] {
        _ = orderRevision
        let byKey = Dictionary(entries.map { ($0.orderKey, $0) }, uniquingKeysWith: { (first: SessionEntry, _: SessionEntry) in first })
        let names = Dictionary(entries.map { ($0.machineID, $0.machineName) }, uniquingKeysWith: { (first: String, _: String) in first })
        func rows(_ list: [SessionEntry]) -> [SessionOrderEntry] {
            list.map { SessionOrderEntry(machine: $0.machineID, session: $0.session) }
        }
        let arranged = order.arrange(rows(entries), nameOf: { names[$0] }, knownLive: rows(self.entries))
        return (arranged.pinned + arranged.sessions).compactMap { byKey[$0.key] }
    }

    private func loadPreferences() {
        SessionOrdering.migrate(.standard, scope: preferenceScope)
        order = SessionOrder(storage: ScopedOrderStorage(defaults: .standard, scope: preferenceScope))
        order.setHolders(roleHolders)
        orderRevision += 1
        readVersions = UserDefaults.standard.dictionary(forKey: preferenceScope + ".read") as? [String: String] ?? [:]
        stopRoaming()
        roaming = nil
        roamStatus = ""
        roamRevision += 1
        if let origin = activeOrigin, let accountID = activeAccountID,
           let bytes = try? BridgeKeychain.load("identity:\(origin):\(accountID)"),
           let identity = try? NoiseKeyPair(rawRepresentation: bytes)
        {
            makeRoaming(identity: identity)
        }
    }

    /// One OrderRoaming per scope over its order. Its key and floors are kept per relay and account, the switch
    /// per account, so switching account or relay never mixes orders.
    private func makeRoaming(identity: NoiseKeyPair) {
        guard roaming == nil, let origin = activeOrigin, let accountID = activeAccountID else { return }
        let made = OrderRoaming(order: order, account: accountID, device: identity,
                                keys: KeychainAccountKeyStore(scope: "accountkey:\(origin):"),
                                prefs: .standard)
        made.onStatus = { [weak self] (line: String) in
            self?.roamStatus = line
            self?.roamRevision += 1
        }
        made.redraw = { [weak self] in
            self?.orderRevision += 1
        }
        made.quiet = { [weak self] in
            self?.listHolds.isEmpty ?? true
        }
        roaming = made
        roamRevision += 1
    }

    /// Connected: pull now, then every OrderRoaming.pullEvery while shown. An off switch makes no traffic.
    private func startRoaming(records: RelayBridge, relayAccount: String) {
        stopRoaming()
        guard let roaming else { return }
        roamTask = Task {
            await roaming.connected(records: records, relayAccount: relayAccount)
        }
        tickRoaming(now: false)
    }

    /// The PWA's whileVisible: shown again, it pulls at once and then every pullEvery; hidden, it pulls
    /// nothing. Hidden is the scene in the background (the page's visibilityState), not merely inactive.
    func roamShown(_ shown: Bool) {
        guard shown != appShown else { return }
        appShown = shown
        tickRoaming(now: true)
    }

    private func tickRoaming(now: Bool) {
        roamTicker?.cancel()
        roamTicker = nil
        guard appShown, let roaming, let connecting = roamTask else { return }
        roamTicker = Task {
            await connecting.value
            if now, !Task.isCancelled { await roaming.tick() }
            while !Task.isCancelled {
                try? await Task.sleep(for: OrderRoaming.pullEvery)
                if Task.isCancelled { return }
                await roaming.tick()
            }
        }
    }

    /// A hold on the list taken or let go. The last let go draws a roamed order waiting for it (onQuiet).
    func holdList(_ reason: String, _ held: Bool) {
        let had = listHolds.contains(reason)
        if held { listHolds.insert(reason) } else { listHolds.remove(reason) }
        if had, !held, listHolds.isEmpty { roaming?.release() }
    }

    var listHeld: Bool {
        !listHolds.isEmpty
    }

    /// The list went away mid-interaction, so its hover-exit or idle never comes: nothing holds it now.
    func releaseListHolds() {
        guard !listHolds.isEmpty else { return }
        listHolds = []
        roaming?.release()
    }

    private func stopRoaming() {
        listHolds = []
        roamTask?.cancel()
        roamTask = nil
        roamTicker?.cancel()
        roamTicker = nil
        roaming?.disconnected()
    }
}
