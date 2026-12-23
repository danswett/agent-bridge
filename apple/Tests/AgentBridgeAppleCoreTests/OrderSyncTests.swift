@testable import AgentBridgeAppleCore
import Foundation
import Testing

// Case for case with pwa/test/unit/order-sync.test.mjs where Apple has the same rule.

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

    func jumpOrder(to version: Int64) {
        rows["order/p1"]?.version = version
    }
}

/// A relay whose first GET waits for release(), counting GETs in flight at once.
private actor GatedRelay: AccountRecords {
    let inner = Relay()
    private var hold = true
    private var held: CheckedContinuation<Void, Never>?
    private var watchers: [CheckedContinuation<Void, Never>] = []
    private var active = 0
    private(set) var most = 0

    func recordGet(kind: String, id: String) async -> AccountRecordResult {
        active += 1
        most = max(most, active)
        if hold {
            hold = false
            await withCheckedContinuation { (gate: CheckedContinuation<Void, Never>) in
                held = gate
                for watcher in watchers {
                    watcher.resume()
                }
                watchers = []
            }
        }
        let got = await inner.recordGet(kind: kind, id: id)
        active -= 1
        return got
    }

    func recordPut(kind: String, id: String, expectedVersion: Int64, body: Data) async -> AccountRecordResult {
        await inner.recordPut(kind: kind, id: id, expectedVersion: expectedVersion, body: body)
    }

    func untilHeld() async {
        if held != nil { return }
        await withCheckedContinuation { watchers.append($0) }
    }

    func release() {
        held?.resume()
        held = nil
    }
}

private let epoch = String(repeating: "ab", count: 16)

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

private func device() -> SessionOrder {
    let order = SessionOrder()
    _ = order.arrange(list)
    return order
}

/// A device's engine over `order`: its own writer, sealing with the account's epoch key.
@MainActor
private func sync(_ order: SessionOrder, _ relay: any AccountRecords, key epochKey: UInt8 = 1,
                  clock: @escaping () -> Double = { 1000 }) throws -> OrderSync
{
    let context = AccountKeyContext(account: "12345", generation: AccountKeyP1.generation, epoch: epoch)
    let sealer = try OrderSealer(epochKey: Data(repeating: epochKey, count: 32), context: context, kind: "order",
                                 id: OrderRecord.id, deviceID: NoiseKeyPair().deviceID, floors: OrderFloors(epoch: epoch))
    return OrderSync(records: relay, sealer: sealer, order: SessionOrderSyncStore(order), clock: clock)
}

@MainActor @Test func aMoveAndAPinRoamAndAreDrawnOnlyWhenReleased() async throws {
    let relay = Relay()
    let (oneOrder, twoOrder) = (device(), device())
    let (one, two) = try (sync(oneOrder, relay), sync(twoOrder, relay))
    #expect(oneOrder.place(key("c"), near: key("a")))
    oneOrder.setPinned(key("b"), true)
    #expect(await one.pull() == .synced)
    #expect(await relay.orderVersion() == 1)

    let before = view(twoOrder)
    #expect(await two.pull() == .synced)
    #expect(view(twoOrder) == before, "a roamed record is staged until released")
    #expect(try two.releaseBatch())
    #expect(try !two.releaseBatch(), "nothing left staged")
    #expect(view(twoOrder) == [["b"], ["c", "a"]] && view(twoOrder) == view(oneOrder))

    twoOrder.setPinned(key("b"), false)
    #expect(await two.pull() == .synced)
    #expect(await one.pull() == .synced)
    #expect(try one.releaseBatch())
    #expect(view(oneOrder)[0].isEmpty && view(oneOrder) == view(twoOrder))
}

@MainActor @Test func aConflictedPutReReadsAndRetriesAtMostThreeTimes() async throws {
    let relay = Relay()
    let order = device()
    order.setPinned(key("a"), true)
    let engine = try sync(order, relay)
    await relay.conflict(3)
    #expect(await engine.pull() == .notFullySynced("retry-limit"))
    #expect(await (relay.gets, relay.puts) == (3, 3))
    await relay.conflict(1)
    #expect(await engine.pull() == .synced)
    #expect(await (relay.gets, relay.puts) == (5, 5))
    #expect(await relay.orderVersion() == 1)
}

@MainActor @Test func aRecordAtTheLastVersionIsNeverPutOver() async throws {
    let relay = Relay()
    let order = device()
    let engine = try sync(order, relay)
    order.setPinned(key("a"), true)
    #expect(await engine.pull() == .synced)
    await relay.jumpOrder(to: Int64.max)
    order.setPinned(key("b"), true)
    #expect(await engine.pull() == .notFullySynced("remote-version"))
    #expect(await (relay.puts, relay.orderVersion()) == (1, Int64.max))
}

@MainActor @Test func aRecordUnderAnotherKeyOrAClockGoingBackNeverWrites() async throws {
    let relay = Relay()
    let order = device()
    order.setPinned(key("a"), true)
    #expect(try await sync(order, relay, key: 2).pull() == .synced)
    #expect(try await sync(device(), relay).pull() == .notFullySynced("sealer-open"))
    #expect(await relay.puts == 1)

    var now = 5000.0
    let fresh = Relay()
    let backwards = try sync(order, fresh) {
        now -= 1
        return now
    }
    #expect(await backwards.pull() == .notFullySynced("clock"))
    #expect(await fresh.puts == 0)
}

@MainActor @Test func theThirtyFirstPutInAMinuteIsRefusedUntilTheFirstIsAMinuteOld() async throws {
    let relay = Relay()
    let order = device()
    order.setPinned(key("a"), true)
    var now = 1000.0
    let engine = try sync(order, relay) { now }
    await relay.conflict(1000)
    for _ in 0 ..< 10 {
        #expect(await engine.pull() == .notFullySynced("retry-limit"))
    }
    #expect(await relay.puts == 30)
    now += 59999
    #expect(await engine.pull() == .notFullySynced("write-budget"))
    #expect(await relay.puts == 30)
    now += 1
    #expect(await engine.pull() == .notFullySynced("retry-limit"))
    #expect(await relay.puts == 33)
}

@MainActor @Test func overlappingPullsShareOneCycleAndRunExactlyOneFollowUp() async throws {
    let relay = GatedRelay()
    let order = device()
    order.setPinned(key("a"), true)
    let engine = try sync(order, relay)
    let first = Task { await engine.pull() }
    await relay.untilHeld()
    let later = (0 ..< 3).map { _ in Task { await engine.pull() } }
    for _ in 0 ..< 20 {
        await Task.yield()
    }
    await relay.release()
    #expect(await first.value == .synced)
    for pull in later {
        #expect(await pull.value == .synced)
    }
    #expect(await relay.most == 1, "cycles never overlap")
    #expect(await relay.inner.gets == 2, "one cycle, then one follow-up for all three")
    #expect(await relay.inner.puts == 1, "the follow-up finds the record current")
    #expect(await engine.pull() == .synced)
    #expect(await relay.inner.gets == 3, "the flight is cleared once its follow-up ends")
}
