import AgentBridgeAppleCore
import Foundation

/// Keeps one preference scope's SessionOrder record in UserDefaults, beside that scope's other prefs.
struct ScopedOrderStorage: SessionOrderStorage {
    let defaults: UserDefaults
    let scope: String

    func load(_ key: String) -> String? {
        defaults.string(forKey: scope + "." + key)
    }

    func save(_ value: String, forKey key: String) {
        defaults.set(value, forKey: scope + "." + key)
    }
}

@MainActor
enum SessionOrdering {
    /// A pre-SessionOrder row id, "machine:session", as SessionOrder's key. Session ids hold no colon;
    /// a machine id may ("local:<profile>" before a host's hello).
    static func orderKey(_ id: String) -> String {
        guard let cut = id.lastIndex(of: ":") else { return id }
        return SessionOrder.key(machine: String(id[..<cut]), session: String(id[id.index(after: cut)...]))
    }

    /// Copies a scope's old pins, manual order and sort into its SessionOrder record, once. The old
    /// keys are left as they were, so an older build still reads them.
    static func migrate(_ defaults: UserDefaults, scope: String) {
        let done = scope + ".orderMigrated"
        guard !defaults.bool(forKey: done) else { return }
        defer { defaults.set(true, forKey: done) }
        let recordKey = scope + "." + SessionOrder.storageKey
        guard defaults.string(forKey: recordKey) == nil else { return }
        let order = (defaults.stringArray(forKey: scope + ".order") ?? []).map(orderKey)
        let rank = Dictionary(order.enumerated().map { ($0.element, $0.offset) }) { first, _ in first }
        let pins = (defaults.stringArray(forKey: scope + ".pins") ?? []).map(orderKey)
            .sorted { (rank[$0] ?? .max, $0) < (rank[$1] ?? .max, $1) }
        let sorts = ["manual": SessionSort.yours, "recent": .recent, "machine": .machine]
        let sort = sorts[defaults.string(forKey: "bridgeSort") ?? "manual"] ?? .yours
        let record: [String: Any] = ["sort": sort.rawValue, "pinned": pins, "order": order]
        if let data = try? JSONSerialization.data(withJSONObject: record) {
            defaults.set(String(decoding: data, as: UTF8.self), forKey: recordKey)
        }
    }

    /// A drag or a one-step move among the rows on screen, ported from welshofer's #7921 (on #7871).
    /// SwiftUI's destination counts the moved rows until they are removed. Nil for a bad offset, a
    /// no-op, or a row crossing Pinned's edge; else the rows in their new order.
    static func moving(_ offsets: IndexSet, to destination: Int, visible: [String], pinned: Set<String>) -> [String]? {
        guard !offsets.isEmpty, let last = offsets.last, last < visible.count,
              destination >= 0, destination <= visible.count, Set(visible).count == visible.count else { return nil }
        let moved = offsets.map { visible[$0] }
        var remaining = visible.enumerated().compactMap { offsets.contains($0.offset) ? nil : $0.element }
        remaining.insert(contentsOf: moved, at: destination - offsets.count(in: 0 ..< destination))
        guard remaining != visible, remaining.map(pinned.contains) == visible.map(pinned.contains) else { return nil }
        return remaining
    }
}
