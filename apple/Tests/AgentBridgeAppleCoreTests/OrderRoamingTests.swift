@testable import AgentBridgeAppleCore
import Foundation
import Testing

// Case for case with pwa/test/unit/order-roam-wire.test.mjs and order-sync.test.mjs where Apple has the same rule.

/// One relay's account records, compare-and-swap as the relay keeps them, counting each request.
private actor Relay: AccountRecords {
    private var rows: [String: (version: Int64, body: Data)] = [:]
    private(set) var gets = 0
    private(set) var puts = 0
    /// Puts to refuse as conflict, as if another device wrote first.
    private var conflicts = 0

    func recordGet(kind: String, id: String) -> AccountRecordResult {
        gets += 1
        guard let row = rows[kind + "/" + id] else { return AccountRecordResult(error: "not-found", version: 0, body: nil) }
        return AccountRecordResult(error: nil, version: row.version, body: row.body)
    }

    func recordPut(kind: String, id: String, expectedVersion: Int64, body: Data) -> AccountRecordResult {
        puts += 1
        let current = rows[kind + "/" + id]?.version ?? 0
        guard conflicts == 0, current == expectedVersion else {
            conflicts = max(0, conflicts - 1)
            return AccountRecordResult(error: "conflict", version: current, body: nil)
        }
        rows[kind + "/" + id] = (current + 1, body)
        return AccountRecordResult(error: nil, version: current + 1, body: nil)
    }

    func orderVersion() -> Int64? {
        rows["order/p1"]?.version
    }

    func conflict(_ count: Int) {
        conflicts = count
    }

    var traffic: Int {
        gets + puts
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

@MainActor @Test func aConflictedPutReReadsAndRetriesAtMostThreeTimes() async throws {
    let epoch = String(repeating: "ab", count: 16)
    let context = AccountKeyContext(account: account, generation: AccountKeyP1.generation, epoch: epoch)
    let sealer = try OrderSealer(epochKey: Data(repeating: 1, count: 32), context: context, kind: "order", id: "p1",
                                 deviceID: NoiseKeyPair().deviceID, floors: OrderFloors(epoch: epoch))
    let order = SessionOrder()
    _ = order.arrange(list)
    order.setPinned(key("a"), true)
    let relay = Relay()
    let sync = OrderSync(records: relay, sealer: sealer, order: SessionOrderSyncStore(order))
    await relay.conflict(3)
    #expect(await sync.pull() == .notFullySynced("retry-limit"))
    #expect(await (relay.gets, relay.puts) == (3, 3))
    await relay.conflict(1)
    #expect(await sync.pull() == .synced)
    #expect(await (relay.gets, relay.puts) == (5, 5))
    #expect(await relay.orderVersion() == 1)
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
