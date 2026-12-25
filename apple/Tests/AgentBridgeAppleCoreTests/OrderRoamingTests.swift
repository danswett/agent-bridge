@testable import AgentBridgeAppleCore
import Foundation
import Testing

// Case for case with pwa/test/unit/order-roam-wire.test.mjs, then the floors kept across a restart (order-roam.js).
// The PWA's adoption of the order kept before accounts is PWA-only: Apple has kept its order per account from the start.

/// One relay's account records, compare-and-swap as the relay keeps them, counting each request.
private actor Relay: AccountRecords {
    private var rows: [String: (version: Int64, body: Data)] = [:]
    private var holding = false
    private var held: CheckedContinuation<Void, Never>?
    private(set) var traffic = 0
    private(set) var puts = 0
    private var getRefusal: String?
    private var putRefusal: String?
    private var timingOut = false

    private struct Timeout: Error {}

    func recordGet(kind: String, id: String) async throws -> AccountRecordResult {
        traffic += 1
        if holding, kind == "manifest" { await withCheckedContinuation { held = $0 } }
        if timingOut { throw Timeout() }
        if let getRefusal { return AccountRecordResult(error: getRefusal, version: 0, body: nil) }
        guard let row = rows[kind + "/" + id] else { return AccountRecordResult(error: "not-found", version: 0, body: nil) }
        return AccountRecordResult(error: nil, version: row.version, body: row.body)
    }

    func recordPut(kind: String, id: String, expectedVersion: Int64, body: Data) throws -> AccountRecordResult {
        traffic += 1
        puts += 1
        if timingOut { throw Timeout() }
        if let putRefusal { return AccountRecordResult(error: putRefusal, version: 0, body: nil) }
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

    func orderBody() -> Data? {
        rows["order/p1"]?.body
    }

    /// A relay replaying an older body as the record's next version.
    func replace(_ body: Data) {
        rows["order/p1"] = ((rows["order/p1"]?.version ?? 0) + 1, body)
    }

    /// The relay's reply to every get, every put, or both; nil answers normally.
    func refuse(gets: String?, puts: String?) {
        (getRefusal, putRefusal) = (gets, puts)
    }

    func timeOut() {
        timingOut = true
    }

    func stored() -> Int {
        rows.count
    }

    func count(_ kind: String) -> Int {
        rows.keys.filter { $0.hasPrefix(kind + "/") }.count
    }

    func holdManifest() {
        holding = true
    }

    func isHolding() -> Bool {
        held != nil
    }

    func answer() {
        holding = false
        held?.resume()
        held = nil
    }
}

/// The PWA test's timers: a push waits in the queue until flushed.
@MainActor
private final class Timers {
    private(set) var queue: [Int: @MainActor @Sendable () async -> Void] = [:]
    private var next = 0

    var delay: OrderRoaming.Delay {
        { [self] _, work in
            let id = MainActor.assumeIsolated {
                self.next += 1
                self.queue[self.next] = work
                return self.next
            }
            return { MainActor.assumeIsolated { self.queue[id] = nil } }
        }
    }

    func flush() async {
        let works = Array(queue.values)
        queue = [:]
        for work in works {
            await work()
        }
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
private func device(_ order: SessionOrder, account: String? = account, keys: any AccountKeyStore = MemoryAccountKeyStore(),
                    prefs: UserDefaults, timers: Timers, identity: NoiseKeyPair = NoiseKeyPair()) -> OrderRoaming
{
    _ = order.arrange(list)
    return OrderRoaming(order: order, account: account, device: identity, keys: keys, prefs: prefs, delay: timers.delay)
}

/// A device switched on and connected to its account's relay.
@MainActor
private func peer(_ relay: Relay) async -> (order: SessionOrder, roam: OrderRoaming, timers: Timers) {
    let order = SessionOrder()
    let timers = Timers()
    let roam = device(order, prefs: freshPrefs(), timers: timers)
    await roam.setEnabled(true)
    await roam.connected(records: relay, relayAccount: account)
    return (order, roam, timers)
}

@MainActor @Test func roamingIsOffUntilSwitchedOnSoConnectingReadsAndWritesNothing() async {
    let relay = Relay(), timers = Timers(), order = SessionOrder()
    let roam = device(order, prefs: freshPrefs(), timers: timers)
    #expect(!roam.enabled)
    await roam.connected(records: relay, relayAccount: account)
    #expect(order.place(key("c"), near: key("a")))
    await timers.flush()
    await roam.tick()
    #expect(timers.queue.isEmpty && roam.line == "" && !roam.release())
    #expect(await relay.traffic == 0)
}

@MainActor @Test func anEditIsPushedOnceAfterAPauseAndARoamedOneDrawsOnlyWhenTheListIsQuiet() async throws {
    let relay = Relay()
    let one = await peer(relay), two = await peer(relay)
    await one.roam.tick()
    await two.roam.tick()
    #expect(one.roam.state == .synced && two.roam.state == .synced)
    // c moves beside a before joining Builds: since #8268 a place joins the target's group, so the
    // PWA's group-then-place order would leave c ungrouped beside a.
    let id = try one.order.createGroup("Builds")
    #expect(one.order.place(key("c"), near: key("a")))
    try one.order.setGroup(key("c"), id)
    #expect(one.timers.queue.count == 1, "three edits, one push waiting")
    let before = await relay.orderVersion() ?? 0
    await one.timers.flush()
    #expect(await relay.orderVersion() == before + 1)

    var quiet = false
    var draws = 0
    two.roam.quiet = { quiet }
    two.roam.redraw = { draws += 1 }
    let held = view(two.order)
    await two.roam.tick()
    #expect(view(two.order) == held && draws == 0, "nothing moves under the pointer")
    quiet = true
    #expect(two.roam.release() && draws == 1)
    #expect(two.timers.queue.isEmpty, "a roamed record drawn is not pushed back as an edit")
    #expect(two.order.groups.map(\.name) == ["Builds"] && two.order.groupOf(key("c")) == id)
    #expect(view(two.order) == view(one.order))
    #expect(!two.roam.release(), "nothing staged, nothing drawn")
}

@MainActor @Test func withNoOtherDeviceHoldingTheKeyTheLineWaitsAndALaterPullStarts() async {
    let relay = Relay()
    let one = await peer(relay)
    let two = device(SessionOrder(), prefs: freshPrefs(), timers: Timers())
    var lines: [String] = []
    two.onStatus = { lines.append($0) }
    await two.setEnabled(true)
    await two.connected(records: relay, relayAccount: account)
    #expect(two.line == "Waiting for another of your devices")
    await one.roam.tick()
    await two.tick()
    #expect(two.line == "" && lines == ["Waiting for another of your devices", ""])
}

@MainActor @Test func aRelayThatNamesNoAccountOrAnotherIsNotFullySyncedNeverAGuess() async {
    let relay = Relay(), prefs = freshPrefs()
    prefs.set("on", forKey: OrderRoaming.switchKey(account))
    let roam = device(SessionOrder(), prefs: prefs, timers: Timers())
    #expect(roam.enabled)
    var lines: [String] = []
    roam.onStatus = { lines.append($0) }
    await roam.connected(records: relay, relayAccount: nil)
    await roam.tick()
    await roam.connected(records: relay, relayAccount: "54321")
    #expect(roam.state == .unavailable && lines == ["Not fully synced"])
    #expect(await relay.traffic == 0)
}

@MainActor @Test func turningItOffOrSigningOutForgetsThisAccountsKeyAndFloorsAndStopsPushing() async {
    let relay = Relay(), keys = MemoryAccountKeyStore(), prefs = freshPrefs(), timers = Timers(), order = SessionOrder()
    let roam = device(order, keys: keys, prefs: prefs, timers: timers)
    await roam.setEnabled(true)
    await roam.connected(records: relay, relayAccount: account)
    #expect(roam.state == .synced && prefs.string(forKey: "agent-bridge.order-roam:\"12345\"") == "on")
    let kept = await keys.values
    #expect(Set(kept.keys) == ["order-roam.keyring.12345", "order-roam.floors.12345"])
    let floors = kept["order-roam.floors.12345"].map { String(decoding: $0, as: UTF8.self) } ?? ""
    #expect(floors.contains("\"next\":\""), "the PWA's floors, counters as text")
    #expect(device(SessionOrder(), keys: keys, prefs: prefs, timers: Timers()).enabled, "kept for the next start")

    await roam.setEnabled(false)
    #expect(roam.state == .off && prefs.string(forKey: OrderRoaming.switchKey(account)) == "off")
    #expect(await keys.values.isEmpty)
    #expect(order.place(key("c"), near: key("a")))
    #expect(timers.queue.isEmpty)
    let before = await relay.traffic
    await roam.tick()
    #expect(await relay.traffic == before)

    await roam.setEnabled(true)
    #expect(roam.state == .synced, "switched back on while connected, it starts again")
    await roam.signedOut()
    #expect(await keys.values.isEmpty)
    #expect(order.place(key("a"), near: key("c")))
    #expect(timers.queue.isEmpty)
}

@MainActor @Test func eachAccountHasItsOwnOrderAndSwitchSoAnotherSigningInHereUploadsNoneOfTheFirst() async throws {
    let prefs = freshPrefs(), keys = MemoryAccountKeyStore(), relayA = Relay(), relayB = Relay()
    let aOrder = SessionOrder()
    let a = device(aOrder, keys: keys, prefs: prefs, timers: Timers())
    await a.setEnabled(true)
    await a.connected(records: relayA, relayAccount: account)
    try aOrder.setGroup(key("b"), aOrder.createGroup("Private"))
    await a.signedOut()
    let uploaded = await relayA.traffic

    let bOrder = SessionOrder(), bTimers = Timers()
    let b = device(bOrder, account: "67890", keys: keys, prefs: prefs, timers: bTimers)
    #expect(!b.enabled, "the first account's switch is its own")
    await b.setEnabled(true)
    await b.connected(records: relayA, relayAccount: account)
    #expect(await relayA.traffic == uploaded, "another account's relay never carries this order")
    await b.connected(records: relayB, relayAccount: "67890")
    _ = try bOrder.createGroup("Mine")
    await bTimers.flush()
    #expect(await relayB.orderVersion() == 2)
    let text = try bOrder.orderRecordText()
    #expect(text.contains("Mine") && !text.contains("Private"))
    #expect(device(SessionOrder(), keys: keys, prefs: prefs, timers: Timers()).enabled, "its own switch, still on")
}

@MainActor @Test func anOrderKeptUnderNoAccountNeverRoams() async {
    let relay = Relay()
    let roam = device(SessionOrder(), account: nil, prefs: freshPrefs(), timers: Timers())
    await roam.setEnabled(true)
    await roam.connected(records: relay, relayAccount: account)
    #expect(!roam.enabled && roam.state == .off)
    #expect(await relay.traffic == 0)
}

@MainActor @Test func aReadyDevicesPeriodicPullAlsoServesKeywrapsToDevicesThatAskedSince() async {
    let relay = Relay()
    let one = await peer(relay), two = await peer(relay)
    #expect(two.roam.state == .waiting)
    let wraps = await relay.count("keywrap")
    await one.roam.tick()
    #expect(await relay.count("keywrap") == wraps + 1)
}

@MainActor @Test func turnedOffDuringItsFirstManifestReadAStartPublishesNothingAndKeepsNoKey() async {
    let relay = Relay(), keys = MemoryAccountKeyStore(), prefs = freshPrefs()
    prefs.set("on", forKey: OrderRoaming.switchKey(account))
    let roam = device(SessionOrder(), keys: keys, prefs: prefs, timers: Timers())
    await relay.holdManifest()
    let started = Task { await roam.connected(records: relay, relayAccount: account) }
    while await !relay.isHolding() {
        await Task.yield()
    }
    await roam.setEnabled(false)
    await relay.answer()
    await started.value
    #expect(await relay.puts == 0)
    #expect(await keys.values.isEmpty)
}

@MainActor @Test func keptFloorsRefuseAReplayedOlderRecordAfterARestart() async throws {
    let relay = Relay()
    let one = await peer(relay)
    let keys = MemoryAccountKeyStore(), prefs = freshPrefs(), identity = NoiseKeyPair(), order = SessionOrder()
    let two = device(order, keys: keys, prefs: prefs, timers: Timers(), identity: identity)
    await two.setEnabled(true)
    await two.connected(records: relay, relayAccount: account)
    await one.roam.tick()
    await two.tick()
    let old = try #require(await relay.orderBody())
    #expect(one.order.place(key("c"), near: key("a")))
    await one.timers.flush()
    await two.tick()
    #expect(two.state == .synced)
    two.disconnected()

    let again = device(order, keys: keys, prefs: prefs, timers: Timers(), identity: identity)
    await relay.replace(old)
    await again.connected(records: relay, relayAccount: account)
    #expect(again.state == .notFullySynced, "the floors outlived the restart")
}

@MainActor @Test func aRelayAskingForDeviceApprovalWaitsWritesNothingKeepsTheSwitchOnAndTheNextTickAsksAgain() async {
    let relay = Relay(), keys = MemoryAccountKeyStore(), prefs = freshPrefs(), timers = Timers(), order = SessionOrder()
    await relay.refuse(gets: "needs-device-approval", puts: "needs-device-approval")
    let roam = device(order, keys: keys, prefs: prefs, timers: timers)
    await roam.setEnabled(true)
    await roam.connected(records: relay, relayAccount: account)
    #expect(roam.state == .waiting && roam.line == "Waiting for another of your devices")
    #expect(await relay.puts == 0, "never writes after the reply")
    #expect(await relay.stored() == 0)
    #expect(await keys.values.isEmpty)
    #expect(roam.enabled && prefs.string(forKey: OrderRoaming.switchKey(account)) == "on")

    let before = await relay.traffic
    await roam.tick()
    #expect(await relay.traffic > before, "the next pull asks again")
    #expect(roam.state == .waiting)
    await relay.refuse(gets: nil, puts: nil)
    await roam.tick()
    #expect(roam.state == .synced && roam.line == "")

    // Approval on the order record's put is waiting as well, and the record stays as it was.
    await relay.refuse(gets: nil, puts: "needs-device-approval")
    let version = await relay.orderVersion()
    #expect(order.place(key("c"), near: key("a")))
    await timers.flush()
    #expect(roam.state == .waiting && roam.enabled)
    #expect(await relay.orderVersion() == version)
}

@MainActor @Test func anUnavailableOrTimedOutRelayIsNotFullySyncedAndTheSwitchStaysOn() async {
    for timesOut in [false, true] {
        let relay = Relay(), keys = MemoryAccountKeyStore(), prefs = freshPrefs()
        if timesOut { await relay.timeOut() } else { await relay.refuse(gets: "unavailable", puts: "unavailable") }
        let roam = device(SessionOrder(), keys: keys, prefs: prefs, timers: Timers())
        await roam.setEnabled(true)
        await roam.connected(records: relay, relayAccount: account)
        #expect(roam.state == .unavailable && roam.line == "Not fully synced")
        #expect(roam.enabled && prefs.string(forKey: OrderRoaming.switchKey(account)) == "on")
        #expect(await keys.values.isEmpty)
        let before = await relay.traffic
        await roam.tick()
        #expect(await relay.traffic > before, "the next pull tries again")
    }
}
