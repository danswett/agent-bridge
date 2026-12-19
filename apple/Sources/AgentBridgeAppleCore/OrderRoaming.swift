import Foundation
import Synchronization

/// pwa/js/order-roam-wire.js (OrderRoaming): one account's "Sync session order" switch, off until the person
/// turns it on. While on and connected it pulls the order record (the caller ticks every `pullEvery` while
/// in the foreground), pushes this device's own edits `pushDelay` after the last, and draws a roamed record
/// only while the list is quiet. Phase 1 trusts the relay's same-account admission (account-key.md §6);
/// Phase 2 adds roster admission inside start (`begin`), not in the UI.
@MainActor
public final class OrderRoaming {
    public enum State: Sendable, Equatable {
        case off, waiting, synced, notFullySynced, unavailable
    }

    /// Runs the work after the delay unless the returned cancel runs first: the PWA's setTimeout.
    public typealias Delay = (Duration, @escaping @MainActor @Sendable () async -> Void) -> () -> Void

    public static let pullEvery = Duration.seconds(30)
    public static let pushDelay = Duration.seconds(1)
    /// The switch's label, as Settings in the PWA words it.
    public static let label = "Sync order, pins and groups across your devices"

    public private(set) var state = State.off
    public private(set) var enabled: Bool
    /// The switch's second line, "" when there is nothing to say.
    public var onStatus: (String) -> Void = { _ in }
    /// Whether rows may move now; a roamed record waits until they may.
    public var quiet: () -> Bool = { true }
    public var redraw: () -> Void = {}

    private let store: SessionOrderSyncStore
    private let account: String?
    private let device: NoiseKeyPair
    private let keys: any AccountKeyStore
    private let prefs: UserDefaults
    private let prefKey: String?
    private let delay: Delay
    private var records: (any AccountRecords)?
    private var run: RoamRun?
    private var sync: OrderSync?
    private var keyring: AccountKeyring?
    private var cancelPush: (() -> Void)?
    private var starting = false

    /// order: the order kept for `account`; nil is an order kept under no account, which never roams.
    /// prefs: where the switch is kept, under the PWA's key (`switchKey(_:)`). keys: this device's kept key and
    /// floors, per account. delay: the push's debounce, a test's own clock.
    public init(order: SessionOrder, account: String?, device: NoiseKeyPair, keys: any AccountKeyStore,
                prefs: UserDefaults, delay: Delay? = nil)
    {
        store = SessionOrderSyncStore(order)
        self.account = account
        self.device = device
        self.keys = keys
        self.prefs = prefs
        self.delay = delay ?? Self.sleep
        prefKey = account.map(Self.switchKey)
        enabled = prefKey.map { prefs.string(forKey: $0) == "on" } ?? false
        order.onChange = { [weak self] in
            MainActor.assumeIsolated { self?.edited() }
        }
    }

    /// The PWA's localStorage key for an account's switch: "agent-bridge.order-roam:" and the account as JSON.
    public nonisolated static func switchKey(_ account: String) -> String {
        let encoder = JSONEncoder()
        encoder.outputFormatting = .withoutEscapingSlashes
        let json = (try? encoder.encode(account)).map { String(decoding: $0, as: UTF8.self) } ?? ""
        return "agent-bridge.order-roam:" + json
    }

    /// Where this device keeps an account's key and floors (roamStores in order-roam-wire.js).
    public nonisolated static func storeName(_ name: String, _ account: String) -> String {
        "order-roam.\(name).\(account)"
    }

    public var line: String {
        switch state {
        case .waiting: "Waiting for another of your devices"
        case .notFullySynced, .unavailable: "Not fully synced"
        case .off, .synced: ""
        }
    }

    /// Turning it on starts at once when connected. Turning it off forgets this device's key for the account;
    /// the record stays for the other devices. Throws when the key could not be removed; the switch stays off.
    public func setEnabled(_ on: Bool) async throws {
        guard on != enabled, let account, let prefKey else { return }
        enabled = on
        prefs.set(on ? "on" : "off", forKey: prefKey)
        if on {
            if records != nil { await begin() }
            return
        }
        end()
        report(.off)
        try await forget(account)
    }

    /// relayAccount: the account the relay serves. A relay of another account, or of none, never roams this
    /// order (the PWA keys the relay's stores by its account but does not compare it with the order's).
    public func connected(records: any AccountRecords, relayAccount: String?) async {
        end()
        self.records = relayAccount != nil && relayAccount == account ? records : nil
        guard self.records != nil else {
            report(enabled ? .unavailable : .off)
            return
        }
        if enabled { await begin() }
    }

    public func disconnected() {
        end()
        records = nil
    }

    /// Signing out takes the account's key off this device, as turning it off does, and throws as it does.
    public func signedOut() async throws {
        end()
        records = nil
        if let account { try await forget(account) }
    }

    /// On connect and every `pullEvery` while in the foreground: another device's change arrives without a
    /// push from the relay, and a holder's keyring pass wraps the key to devices that asked since
    /// (account-key.md §6 Flow 3).
    public func tick() async {
        if let sync, let keyring {
            await settle(sync)
            _ = try? await keyring.pull()
        } else if enabled, records != nil, !starting {
            await begin()
        }
    }

    /// The list went quiet: a staged roamed record is drawn as one batch.
    @discardableResult
    public func release() -> Bool {
        guard let sync, quiet() else { return false }
        do {
            guard try sync.releaseBatch() else { return false }
        } catch {
            report(.notFullySynced)
            return false
        }
        redraw()
        return true
    }

    /// The order changed here: push `pushDelay` after the last change. A roamed record drawn is not an edit.
    private func edited() {
        guard sync != nil else { return }
        cancelPush?()
        cancelPush = delay(Self.pushDelay) { [weak self] in
            guard let self, let sync else { return }
            cancelPush = nil
            await settle(sync)
        }
    }

    private func begin() async {
        guard let records, let account else { return }
        let run = RoamRun(records: records, keys: keys, account: account)
        self.run?.end()
        self.run = run
        starting = true
        let keyring = AccountKeyring(records: run, device: device, account: account, store: run)
        let pulled = try? await keyring.pull()
        guard self.run === run else { return }
        guard case let .ready(epochKey, epoch)? = pulled else {
            starting = false
            report(pulled == .waiting ? .waiting : .unavailable)
            return
        }
        // Phase 2 hook: roster admission of this device and the writers it trusts goes here, before any
        // record is opened or sealed. Phase 1 trusts the relay's same-account admission (account-key.md §6).
        let kept: OrderFloors?
        do {
            kept = try await Self.keptFloors(run, account: account, epoch: epoch)
        } catch {
            kept = nil
        }
        guard self.run === run else { return }
        starting = false
        // Unreadable or unparsable floors fence this writer (account-key.md §3.1): never a restart at zero.
        guard let kept else {
            report(.unavailable)
            return
        }
        let context = AccountKeyContext(account: account, generation: AccountKeyP1.generation, epoch: epoch)
        guard let sealer = try? OrderSealer(epochKey: epochKey, context: context, kind: OrderSync.kind, id: OrderRecord.id,
                                            deviceID: device.deviceID, floors: kept)
        else {
            report(.unavailable)
            return
        }
        let sync = OrderSync(records: run, sealer: sealer, order: store)
        sync.keepFloors = { floors in
            try await run.put(floors.kept, name: Self.floorsName(account, epoch: epoch))
        }
        (self.sync, self.keyring) = (sync, keyring)
        await settle(sync)
    }

    private func settle(_ sync: OrderSync) async {
        let current = run
        let result = await sync.pull()
        guard run === current else { return }
        switch result {
        case .synced: report(.synced)
        case .waiting: report(.waiting)
        case .notFullySynced: report(.notFullySynced)
        }
        release()
    }

    private func end() {
        run?.end()
        run = nil
        cancelPush?()
        cancelPush = nil
        sync?.stop()
        (sync, keyring, starting) = (nil, nil, false)
    }

    /// The floors stay: they never decrease (account-key.md §3.1), so a key wrapped back later continues them.
    /// Also deletes a key kept under AccountKeyP1's own name, as it was before the PWA's name was used.
    private func forget(_ account: String) async throws {
        try await keys.delete(Self.storeName("keyring", account))
        try await keys.delete(AccountKeyP1.storeName(account))
    }

    private struct FloorsUnreadable: Error {}

    /// An epoch's floors, kept under their own name so another epoch's are retained, never overwritten.
    public nonisolated static func floorsName(_ account: String, epoch: String) -> String {
        storeName("floors", account) + "." + epoch
    }

    /// This epoch's kept floors, or fresh ones when none were ever kept. A store that fails or holds what does
    /// not parse as this epoch's floors throws. Floors kept under the account alone, before they were named per
    /// epoch, still count for their own epoch.
    private nonisolated static func keptFloors(_ run: RoamRun, account: String, epoch: String) async throws -> OrderFloors {
        if let saved = try await run.get(floorsName(account, epoch: epoch)) {
            guard let floors = OrderFloors(kept: saved), floors.epoch == epoch else { throw FloorsUnreadable() }
            return floors
        }
        guard let legacy = try await run.get(storeName("floors", account)) else { return OrderFloors(epoch: epoch) }
        guard let floors = OrderFloors(kept: legacy) else { throw FloorsUnreadable() }
        return floors.epoch == epoch ? floors : OrderFloors(epoch: epoch)
    }

    private func report(_ next: State) {
        let before = line
        state = next
        if line != before { onStatus(line) }
    }

    private nonisolated static func sleep(_ wait: Duration, _ work: @escaping @MainActor @Sendable () async -> Void) -> () -> Void {
        let task = Task { @MainActor in
            try await Task.sleep(for: wait)
            await work()
        }
        return { task.cancel() }
    }
}

/// The floors as the PWA keeps them: `{"epoch", "next", "seen": {writer: counter}}`, counters as decimal text.
extension OrderFloors {
    private struct Kept: Codable {
        var epoch: String
        var next: String
        var seen: [String: String]
    }

    init?(kept: Data) {
        guard let value = try? JSONDecoder().decode(Kept.self, from: kept), let next = UInt64(value.next) else { return nil }
        var seen: [String: UInt64] = [:]
        for (writer, counter) in value.seen {
            guard let counter = UInt64(counter) else { return nil }
            seen[writer] = counter
        }
        self.init(epoch: value.epoch)
        self.next = next
        self.seen = seen
    }

    var kept: Data {
        let value = Kept(epoch: epoch, next: String(next), seen: seen.mapValues { String($0) })
        return (try? JSONEncoder().encode(value)) ?? Data()
    }
}

/// One start's relay and key-store steps (the run guard in order-roam-wire.js): once ended each throws, so a
/// start turned off or signed out midway publishes nothing more and keeps no key. It keeps the account's key under
/// the PWA's name for it, order-roam.keyring.<account>.
private final class RoamRun: AccountRecords, AccountKeyStore {
    private let records: any AccountRecords
    private let keys: any AccountKeyStore
    private let account: String
    private let live = Mutex(true)

    init(records: any AccountRecords, keys: any AccountKeyStore, account: String) {
        self.records = records
        self.keys = keys
        self.account = account
    }

    private func kept(_ name: String) -> String {
        name == AccountKeyP1.storeName(account) ? OrderRoaming.storeName("keyring", account) : name
    }

    func end() {
        live.withLock { $0 = false }
    }

    private func check() throws {
        guard live.withLock({ $0 }) else { throw CancellationError() }
    }

    func recordGet(kind: String, id: String) async throws -> AccountRecordResult {
        try check()
        return try await records.recordGet(kind: kind, id: id)
    }

    func recordPut(kind: String, id: String, expectedVersion: Int64, body: Data) async throws -> AccountRecordResult {
        try check()
        return try await records.recordPut(kind: kind, id: id, expectedVersion: expectedVersion, body: body)
    }

    func get(_ name: String) async throws -> Data? {
        try check()
        return try await keys.get(kept(name))
    }

    func put(_ value: Data, name: String) async throws {
        try check()
        try await keys.put(value, name: kept(name))
    }

    func delete(_ name: String) async throws {
        try check()
        try await keys.delete(kept(name))
    }
}
