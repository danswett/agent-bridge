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

    func orderBody() -> Data? {
        rows["order/p1"]?.body
    }
}

/// The counters a test's keepFloors was handed, in order.
@MainActor
private final class Kept {
    var counters: [UInt64] = []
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
private func sync(_ order: SessionOrder, _ relay: Relay, key epochKey: UInt8 = 1,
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

@MainActor @Test func aStoppedEngineTakesNoFurtherStep() async throws {
    let relay = Relay()
    let order = device()
    order.setPinned(key("a"), true)
    let engine = try sync(order, relay)
    // An account switch or End arrives while the cycle is in flight.
    engine.keepFloors = { [weak engine] _ in engine?.stop() }
    #expect(await engine.pull() == .notFullySynced("stopped"))
    #expect(await relay.puts == 0, "stopped before the seal, so nothing is put")
    #expect(await engine.pull() == .notFullySynced("stopped"))
    #expect(await relay.gets == 1, "a stopped engine never reads again")
    #expect(try !engine.releaseBatch())
}

@MainActor @Test func anEditBeforeReleaseOutranksTheStagedRecord() async throws {
    let relay = Relay()
    let (oneOrder, twoOrder) = (device(), device())
    let (one, two) = try (sync(oneOrder, relay), sync(twoOrder, relay))
    // One's row a ends unpinned at a high counter.
    for _ in 0 ..< 5 {
        oneOrder.setPinned(key("a"), true)
        oneOrder.setPinned(key("a"), false)
    }
    #expect(await one.pull() == .synced)
    #expect(await two.pull() == .synced)
    #expect(view(twoOrder)[0].isEmpty)

    // Two pins a while one's record is still staged: the pin must outrank it.
    twoOrder.setPinned(key("a"), true)
    #expect(await two.pull() == .synced)
    #expect(try two.releaseBatch())
    #expect(view(twoOrder)[0] == ["a"], "the pin made before release is kept")
    #expect(await one.pull() == .synced)
    #expect(try one.releaseBatch())
    #expect(view(oneOrder)[0] == ["a"])
}

@MainActor @Test func aCounterIsKeptBeforeAnythingIsSealedUnderIt() async throws {
    let relay = Relay()
    let order = device()
    order.setPinned(key("a"), true)
    let engine = try sync(order, relay)
    let kept = Kept()
    engine.keepFloors = { floors in
        kept.counters.append(floors.next - 1)
        if kept.counters.count == 1 { throw CancellationError() }
    }
    #expect(await engine.pull() == .notFullySynced("sealer-seal"))
    #expect(await relay.puts == 0)
    #expect(await engine.pull() == .synced)

    let body = try #require(await relay.orderBody())
    let context = AccountKeyContext(account: "12345", generation: AccountKeyP1.generation, epoch: epoch)
    let recordKey = try AccountRecordKey.derive(epochKey: Data(repeating: 1, count: 32), context: context,
                                                kind: "order", id: OrderRecord.id)
    let opened = try RecordSeal.open(key: recordKey, context: RecordSeal.Context(account: "12345", kind: "order",
                                                                                 id: OrderRecord.id), sealed: body)
    #expect(kept.counters.count == 2 && kept.counters[1] > kept.counters[0])
    #expect(opened.counter == kept.counters.last)
    #expect(opened.predecessor == Data(count: 32), "the refused attempt was never sealed, so nothing chains to it")
}
