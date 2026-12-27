@testable import AgentBridgeAppleCore
import Foundation
import Testing

// Case for case with pwa/test/unit/order-roam-wire.test.mjs and order-sync.test.mjs where Apple has the same rule.

/// One relay's account records, compare-and-swap as the relay keeps them, counting each request.
private actor Relay: AccountRecords {
    private var rows: [String: (version: Int64, body: Data)] = [:]
    private(set) var traffic = 0

    func recordGet(kind: String, id: String) -> AccountRecordResult {
        traffic += 1
        guard let row = rows[kind + "/" + id] else { return AccountRecordResult(error: "not-found", version: 0, body: nil) }
        return AccountRecordResult(error: nil, version: row.version, body: row.body)
    }

    func recordPut(kind: String, id: String, expectedVersion: Int64, body: Data) -> AccountRecordResult {
        traffic += 1
        let current = rows[kind + "/" + id]?.version ?? 0
        guard current == expectedVersion else {
            return AccountRecordResult(error: "conflict", version: current, body: nil)
        }
        rows[kind + "/" + id] = (current + 1, body)
        return AccountRecordResult(error: nil, version: current + 1, body: nil)
    }

    func orderVersion() -> Int64? {
        rows["order/p1"]?.version
    }
}

private let account = "12345"

private let list = [("a", 3), ("b", 2), ("c", 1)].map { (pair: (String, Int)) -> SessionOrderEntry in
    let (id, n) = pair
    let fields: [String: JSONValue] = ["id": .string(id), "title": .string(id),
                                       "updatedAt": .string(String(format: "2026-11-01T12:00:%02d.000Z", n))]
    return SessionOrderEntry(machine: "h1", session: BridgeSession(json: .object(fields))!)
}

private func key(_ id: String) -> String {
    SessionOrder.key(machine: "h1", session: id)
}

private func view(_ order: SessionOrder) -> [[String]] {
    let r = order.arrange(list)
    return [r.pinned.map(\.session.id), r.sessions.map(\.session.id)]
}

private func freshPrefs() -> UserDefaults {
    UserDefaults(suiteName: "order-roam-tests." + UUID().uuidString)!
}

/// A device's switch over its own order of the three sessions and its own key store.
@MainActor
private func device(_ order: SessionOrder, account: String? = account, keys: any AccountKeyStore,
                    prefs: UserDefaults) -> OrderRoaming
{
    _ = order.arrange(list)
    return OrderRoaming(order: order, account: account, device: NoiseKeyPair(), keys: keys, prefs: prefs,
                        switchKey: "order-roam")
}

@MainActor @Test func aMoveAndAPinRoamToAnotherDeviceOnceAHolderServesItAndTheListIsQuiet() async {
    let relay = Relay()
    let (oneOrder, twoOrder) = (SessionOrder(), SessionOrder())
    let one = device(oneOrder, keys: MemoryAccountKeyStore(), prefs: freshPrefs())
    let two = device(twoOrder, keys: MemoryAccountKeyStore(), prefs: freshPrefs())
    #expect(oneOrder.place(key("c"), near: key("a")))
    oneOrder.setPinned(key("b"), true)
    await one.setEnabled(true)
    await one.connected(records: relay, relayAccount: account)
    #expect(one.state == .synced && one.line == "")
    #expect(await relay.orderVersion() == 1)

    var lines: [String] = []
    two.onStatus = { lines.append($0) }
    await two.setEnabled(true)
    await two.connected(records: relay, relayAccount: account)
    #expect(two.state == .waiting && lines == ["Waiting for another of your devices"])
    await one.tick()
    var quiet = false
    two.quiet = { quiet }
    let before = view(twoOrder)
    await two.tick()
    #expect(two.state == .synced && view(twoOrder) == before, "staged until the list is quiet")
    quiet = true
    #expect(two.release())
    #expect(view(twoOrder) == [["b"], ["c", "a"]] && view(twoOrder) == view(oneOrder))
}

@MainActor @Test func theSwitchIsOffUntilTurnedOnAndOffMeansNoTrafficAndNoKey() async {
    let relay = Relay(), keys = MemoryAccountKeyStore(), prefs = freshPrefs()
    let roam = device(SessionOrder(), keys: keys, prefs: prefs)
    #expect(!roam.enabled)
    await roam.connected(records: relay, relayAccount: account)
    await roam.tick()
    #expect(roam.state == .off && !roam.release())
    #expect(await relay.traffic == 0)

    await roam.setEnabled(true)
    #expect(roam.state == .synced && prefs.string(forKey: "order-roam") == "on")
    #expect(await keys.values[AccountKeyP1.storeName(account)] != nil)
    #expect(device(SessionOrder(), keys: keys, prefs: prefs).enabled, "kept for the next start")
    await roam.setEnabled(false)
    let before = await relay.traffic
    await roam.tick()
    #expect(roam.state == .off && prefs.string(forKey: "order-roam") == "off")
    #expect(await relay.traffic == before)
    #expect(await keys.values.isEmpty, "turning it off forgets this device's key")
}

@MainActor @Test func anotherAccountsRelayOrAnOrderOfNoAccountNeverRoams() async {
    let relay = Relay(), prefs = freshPrefs()
    prefs.set("on", forKey: "order-roam")
    let mine = device(SessionOrder(), keys: MemoryAccountKeyStore(), prefs: prefs)
    #expect(mine.enabled)
    var lines: [String] = []
    mine.onStatus = { lines.append($0) }
    await mine.connected(records: relay, relayAccount: "54321")
    await mine.tick()
    await mine.connected(records: relay, relayAccount: nil)
    #expect(mine.state == .unavailable && lines == ["Not fully synced"])

    let none = device(SessionOrder(), account: nil, keys: MemoryAccountKeyStore(), prefs: prefs)
    #expect(!none.enabled)
    await none.setEnabled(true)
    await none.connected(records: relay, relayAccount: account)
    #expect(!none.enabled && none.state == .off)
    #expect(await relay.traffic == 0)

    // Its own account's relay roams it; once disconnected a tick sends nothing.
    await mine.connected(records: relay, relayAccount: account)
    #expect(mine.state == .synced)
    mine.disconnected()
    let after = await relay.traffic
    await mine.tick()
    #expect(await relay.traffic == after)
}

/// The relay with its first manifest PUT held at the door until released, as a slow reply would hold it;
/// a keywrap GET can be held the same way once armed.
private actor HeldManifest: AccountRecords {
    let relay = Relay()
    private(set) var reached = false
    private var held: CheckedContinuation<Void, Never>?
    private var released = false
    private var wrapArmed = false
    private(set) var wrapReached = false
    private var wrapHeld: CheckedContinuation<Void, Never>?
    private var wrapReleased = false

    func recordGet(kind: String, id: String) async -> AccountRecordResult {
        if kind == "keywrap", wrapArmed {
            wrapArmed = false; wrapReached = true
            if !wrapReleased { await withCheckedContinuation { wrapHeld = $0 } }
        }
        return await relay.recordGet(kind: kind, id: id)
    }

    func holdNextWrapGet() { wrapArmed = true }

    func releaseWrap() {
        wrapReleased = true
        wrapHeld?.resume()
        wrapHeld = nil
    }

    func recordPut(kind: String, id: String, expectedVersion: Int64, body: Data) async -> AccountRecordResult {
        if kind == "manifest", !reached {
            reached = true
            if !released { await withCheckedContinuation { held = $0 } }
        }
        return await relay.recordPut(kind: kind, id: id, expectedVersion: expectedVersion, body: body)
    }

    func release() {
        released = true
        held?.resume()
        held = nil
    }
}

@MainActor @Test func offWhileTheFirstManifestPutIsInFlightKeepsTheStagedKeySoTheNextStartSyncs() async {
    let relay = HeldManifest(), keys = MemoryAccountKeyStore()
    let roam = device(SessionOrder(), keys: keys, prefs: freshPrefs())
    await roam.connected(records: relay, relayAccount: account)
    let first = Task { await roam.setEnabled(true) }
    while !(await relay.reached) { await Task.yield() }
    await roam.setEnabled(false)
    await relay.release()
    await first.value
    #expect(await keys.values[AccountKeyP1.storeName(account)] != nil, "the staged key outlives the ended run")

    await roam.setEnabled(true)
    await roam.tick()
    #expect(roam.state == .synced, "the committed manifest's key was kept, not orphaned")
}

/// A second Off while the restart repairs the missing self-wrap keeps the staged key: it is promoted only once
/// its wrap is on the relay, so forget() never deletes the only copy of the committed epoch key (#8261 Q23).
@MainActor @Test func aSecondOffDuringTheSelfWrapRepairKeepsTheOnlyKey() async {
    let relay = HeldManifest(), keys = MemoryAccountKeyStore()
    let roam = device(SessionOrder(), keys: keys, prefs: freshPrefs())
    await roam.connected(records: relay, relayAccount: account)
    let first = Task { await roam.setEnabled(true) }
    while !(await relay.reached) { await Task.yield() }
    await roam.setEnabled(false)
    await relay.release()
    await first.value

    await relay.holdNextWrapGet()
    let second = Task { await roam.setEnabled(true) }
    while !(await relay.wrapReached) { await Task.yield() }
    await roam.setEnabled(false)
    await relay.releaseWrap()
    await second.value
    #expect(await keys.values[AccountKeyP1.storeName(account)] != nil, "the second Off kept the only key")

    await roam.setEnabled(true)
    await roam.tick()
    #expect(roam.state == .synced, "the committed manifest's key survived both Offs")
}
