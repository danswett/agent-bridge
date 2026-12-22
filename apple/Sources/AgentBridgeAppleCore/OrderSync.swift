import Foundation

/// The order a roam reads and writes, as syncStore in pwa/js/session-order.js: read() is the record to
/// write, write(text) stages a merged record without drawing it, and applyBatch(text) alone redraws.
@MainActor
public protocol OrderSyncStore: AnyObject {
    func read() throws -> String
    func write(_ text: String) throws
    func applyBatch(_ text: String) throws
}

/// How the order record stands on this device (session-order-roaming.md §6). The reason is the phase
/// that stopped it, as pwa/js/order-sync.js names it.
public enum OrderSyncResult: Sendable, Equatable {
    case waiting(String?)
    case synced
    case notFullySynced(String)
}

/// pwa/js/order-sync.js (OrderSync.cs) over the relay's order record (pwa/js/order-roam.js orderTransport):
/// pull merges the remote record into a staged one, seals and puts the merge with the version it read, and
/// retries a conflict up to three times. One cycle runs at a time; a pull asked for meanwhile runs again after.
@MainActor
public final class OrderSync {
    static let kind = "order"
    private static let bodySizes = RecordSeal.overhead ... RecordSeal.maximumSize

    private let records: any AccountRecords
    private var sealer: OrderSealer
    private let order: any OrderSyncStore
    private let clock: () -> Double
    private var version: Int64 = 0
    private var remoteText: String?
    private var staged = false
    private var writes: [Double] = []
    private var lastTime = -Double.infinity
    private var flight: Task<OrderSyncResult, Never>?
    private var again = false
    private var stopped = false
    public private(set) var result = OrderSyncResult.waiting(nil)
    /// Keeps the sealer's floors, as pwa/js/order-roam.js puts them: before an object is sealed, and when an
    /// opened one raises a writer's counter. A throw stops the cycle before the seal.
    public var keepFloors: @MainActor (OrderFloors) async throws -> Void = { _ in }

    /// clock: monotonic milliseconds, for the write budget of 30 puts a minute.
    public init(records: any AccountRecords, sealer: OrderSealer, order: any OrderSyncStore,
                clock: @escaping () -> Double = { ProcessInfo.processInfo.systemUptime * 1000 })
    {
        self.records = records
        self.sealer = sealer
        self.order = order
        self.clock = clock
    }

    /// The sealer's floors, so a later start for the same epoch keeps refusing older objects.
    public var floors: OrderFloors {
        sealer.floors
    }

    @discardableResult
    public func pull() async -> OrderSyncResult {
        guard !stopped else { return .notFullySynced("stopped") }
        again = true
        if let flight {
            return await flight.value
        }
        // Weak, so a stopped or dropped engine is not kept alive by its own cycle between passes.
        let task = Task { [weak self] () -> OrderSyncResult in
            var last = OrderSyncResult.notFullySynced("stopped")
            while let engine = self, engine.again, !engine.stopped {
                engine.again = false
                last = await engine.cycle()
                if !engine.stopped { engine.result = last }
            }
            self?.flight = nil
            return last
        }
        flight = task
        return await task.value
    }

    /// Ends this engine for good, as an account switch, turning sync off or End does: the cycle in flight
    /// stops at its next step, and nothing more is put, kept, staged or drawn.
    public func stop() {
        stopped = true
        again = false
        flight?.cancel()
        flight = nil
    }

    /// Draws a staged roamed record as one batch; false when nothing was staged.
    public func releaseBatch() throws -> Bool {
        guard staged, !stopped else { return false }
        let text = try order.read()
        _ = try OrderRecord.parse(text)
        try order.applyBatch(text)
        staged = false
        return true
    }

    static func mergeText(_ local: String, _ remote: String) throws -> String {
        let merged = try OrderRecord.merge(OrderRecord.parse(local), OrderRecord.parse(remote))
        let text = OrderRecord.encode(merged, nowDay: 0)
        _ = try OrderRecord.parse(text)
        return text
    }

    private func cycle() async -> OrderSyncResult {
        var phase = "transport-get"
        do {
            // Always re-read, including after an uncertain put. Never replay an unacknowledged effect.
            for _ in 0 ..< 3 {
                phase = "transport-get"
                try live()
                let got = try? await records.recordGet(kind: Self.kind, id: OrderRecord.id)
                try live()
                guard let got else { return .notFullySynced(phase) }
                if got.error == "needs-device-approval" { return .waiting("transport-waiting") }
                let absent = got.error == "not-found"
                let gotVersion = absent ? 0 : got.version
                let body = absent ? nil : got.body
                guard absent || got.error == nil, gotVersion >= version else { return .notFullySynced(phase) }

                var opened: String?
                if let body {
                    guard Self.bodySizes.contains(body.count), gotVersion != 0 else { return .notFullySynced("remote-body") }
                    phase = "sealer-open"
                    let held = sealer.floors
                    let text = try sealer.open(body)
                    if sealer.floors != held { try await keepFloors(sealer.floors) }
                    try live()
                    phase = "remote-record"
                    _ = try OrderRecord.parse(text)
                    opened = text
                } else if gotVersion != 0 {
                    return .notFullySynced("remote-body")
                }

                phase = "local-record"
                let local = try order.read()
                _ = try OrderRecord.parse(local)
                phase = "merge-record"
                let merged = try opened.map { try Self.mergeText(local, $0) } ?? local
                if merged != local {
                    phase = "order-write"
                    try order.write(merged)
                    staged = true
                }
                (version, remoteText) = (gotVersion, opened)
                if merged == remoteText { return .synced }

                if let refusal = spendBudget(reserve: false) { return .notFullySynced(refusal) }
                phase = "sealer-seal"
                // The counter is kept before anything is encrypted under it (account-key.md §3.1), so no two
                // objects share one, and a seal whose counter was not kept never exists.
                let counter = sealer.reserve()
                try await keepFloors(sealer.floors)
                try live()
                let sealed = try sealer.seal(merged, counter: counter)
                guard Self.bodySizes.contains(sealed.count) else { return .notFullySynced("sealed-body") }
                // Reserve before the put, so conflicts, failures and lost replies all count.
                if let refusal = spendBudget(reserve: true) { return .notFullySynced(refusal) }

                phase = "transport-put"
                let put = try? await records.recordPut(kind: Self.kind, id: OrderRecord.id, expectedVersion: version,
                                                       body: sealed)
                try live()
                if put?.error == "conflict" { continue }
                // session-list-sync.md: approval on any records put is waiting too; orderTransport maps only the get.
                if put?.error == "needs-device-approval" { return .waiting("transport-waiting") }
                guard let put, put.error == nil, put.version == version + 1 else { return .notFullySynced(phase) }
                (version, remoteText) = (put.version, merged)
                phase = "local-record"
                if try order.read() == merged { return .synced }
            }
            return .notFullySynced("retry-limit")
        } catch {
            return .notFullySynced(stopped || Task.isCancelled ? "stopped" : phase)
        }
    }

    /// Throws once stopped, so a stopped cycle takes no further step.
    private func live() throws {
        if stopped || Task.isCancelled { throw CancellationError() }
    }

    /// The clock check and the write budget: at most 30 puts in any 60 s, by a clock that never goes back.
    private func spendBudget(reserve: Bool) -> String? {
        let now = clock()
        guard now.isFinite, now >= lastTime else { return "clock" }
        lastTime = now
        writes.removeAll { now - $0 >= 60000 }
        guard writes.count < 30 else { return "write-budget" }
        if reserve { writes.append(now) }
        return nil
    }
}

/// SessionOrder as an OrderSyncStore. A roamed record is staged here, in memory, until the list is quiet;
/// pwa/js/session-order.js keeps it in storage, so a PWA reload still draws it.
@MainActor
final class SessionOrderSyncStore: OrderSyncStore {
    let order: SessionOrder
    private var staged: String?

    init(_ order: SessionOrder) {
        self.order = order
    }

    func read() throws -> String {
        let local = try order.orderRecordText()
        return try staged.map { try OrderSync.mergeText(local, $0) } ?? local
    }

    func write(_ text: String) throws {
        let next = try staged.map { try OrderSync.mergeText($0, text) } ?? text
        // This device's next edit must outrank what is staged, or the merge at release would drop it.
        try order.observeCounters(next)
        staged = next
    }

    func applyBatch(_ text: String) throws {
        try order.applyOrderRecord(text)
        staged = nil
    }
}
