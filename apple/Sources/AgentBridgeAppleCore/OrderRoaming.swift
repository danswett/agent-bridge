import Foundation
import Synchronization

/// pwa/js/order-roam-wire.js (OrderRoaming): one account's "Sync session order" switch, off until the person
/// turns it on. While on and connected it pulls the order record (the caller ticks every `pullEvery`), puts
/// this device's changes with each pull, and draws a roamed record only while the list is quiet. Phase 1
/// trusts the relay's same-account admission (account-key.md §6); Phase 2 adds roster admission inside
/// AccountKeyring (its serve hook), not here.
@MainActor
public final class OrderRoaming {
    public enum State: Sendable, Equatable {
        case off, waiting, synced, notFullySynced, unavailable
    }

    public static let pullEvery = Duration.seconds(30)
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
    private let switchKey: String
    private var records: (any AccountRecords)?
    private var run: RoamRun?
    private var sync: OrderSync?
    private var keyring: AccountKeyring?
    private var floors: OrderFloors?
    private var starting = false

    /// order: the order kept for `account`; nil is an order kept under no account, which never roams.
    /// switchKey: where this account's switch is kept, beside its other preferences.
    public init(order: SessionOrder, account: String?, device: NoiseKeyPair, keys: any AccountKeyStore,
                prefs: UserDefaults, switchKey: String)
    {
        store = SessionOrderSyncStore(order)
        self.account = account
        self.device = device
        self.keys = keys
        self.prefs = prefs
        self.switchKey = switchKey
        enabled = account != nil && prefs.string(forKey: switchKey) == "on"
    }

    public var line: String {
        switch state {
        case .waiting: "Waiting for another of your devices"
        case .notFullySynced, .unavailable: "Not fully synced"
        case .off, .synced: ""
        }
    }

    /// Turning it on starts at once when connected. Turning it off forgets this device's key and floors
    /// for the account (a staged first key stays; see `forget`); the record stays for the other devices.
    public func setEnabled(_ on: Bool) async {
        guard on != enabled, let account else { return }
        enabled = on
        prefs.set(on ? "on" : "off", forKey: switchKey)
        if on {
            if records != nil { await begin() }
            return
        }
        end()
        report(.off)
        await forget(account)
    }

    /// relayAccount: the account the relay serves. A relay of another account, or of none, never roams this order.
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

    /// Signing out takes the account's key and floors off this device, as turning it off does; a first key still staged
    /// for an in-flight manifest PUT stays, so a committed manifest is never orphaned (see `forget`).
    public func signedOut() async {
        end()
        records = nil
        if let account { await forget(account) }
    }

    /// Every `pullEvery`: another device's change arrives without a push from the relay, and a holder's
    /// keyring pass wraps the key to devices that asked since (account-key.md §6 Flow 3).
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

    private func begin() async {
        guard let records, let account else { return }
        let run = RoamRun(records: records, keys: keys)
        self.run?.end()
        self.run = run
        starting = true
        let keyring = AccountKeyring(records: run, device: device, account: account, store: run)
        let pulled = try? await keyring.pull()
        guard self.run === run else { return }
        starting = false
        guard case let .ready(epochKey, epoch)? = pulled else {
            report(pulled == .waiting ? .waiting : .unavailable)
            return
        }
        let context = AccountKeyContext(account: account, generation: AccountKeyP1.generation, epoch: epoch)
        let kept = floors?.epoch == epoch ? floors : nil
        guard let sealer = try? OrderSealer(epochKey: epochKey, context: context, kind: OrderSync.kind, id: OrderRecord.id,
                                            deviceID: device.deviceID, floors: kept ?? OrderFloors(epoch: epoch))
        else {
            report(.unavailable)
            return
        }
        let sync = OrderSync(records: run, sealer: sealer, order: store)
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
        if let sync { floors = sync.floors }
        (sync, keyring, starting) = (nil, nil, false)
    }

    /// A staged first key (49 bytes, last byte 1) stays: its manifest PUT may still commit after the run ended,
    /// and then it is the only copy of the epoch key. The next pass promotes it if the manifest holds it, reuses
    /// it if not, and `kept()` deletes it once a manifest names another key. It stays staged until its self-wrap
    /// is on the relay, so a promoted 48-byte key always has a wrap to recover it from.
    private func forget(_ account: String) async {
        floors = nil
        let name = AccountKeyP1.storeName(account)
        if let value = try? await keys.get(name), value.count == 49, value.last == 1 { return }
        try? await keys.delete(name)
    }

    private func report(_ next: State) {
        let before = line
        state = next
        if line != before { onStatus(line) }
    }
}

/// One start's relay and key-store steps (the run guard in order-roam-wire.js): once ended each throws, so a
/// start turned off or signed out midway publishes nothing more and saves no key beyond one it already staged.
private final class RoamRun: AccountRecords, AccountKeyStore {
    private let records: any AccountRecords
    private let keys: any AccountKeyStore
    private let live = Mutex(true)

    init(records: any AccountRecords, keys: any AccountKeyStore) {
        self.records = records
        self.keys = keys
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
        return try await keys.get(name)
    }

    func put(_ value: Data, name: String) async throws {
        try check()
        try await keys.put(value, name: name)
    }

    func delete(_ name: String) async throws {
        try check()
        try await keys.delete(name)
    }
}
