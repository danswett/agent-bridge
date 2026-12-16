import Foundation

@MainActor
enum SessionOrdering {
    /// SwiftUI's destination counts the source rows until they are removed.
    /// Write the permutation back only into slots that were visible at drag start.
    static func moving(_ offsets: IndexSet, to destination: Int, visible: [String],
                       in order: [String], pinned: Set<String>) -> [String]?
    {
        guard !offsets.isEmpty, let last = offsets.last, last < visible.count,
              destination >= 0, destination <= visible.count else { return nil }
        let ids = Set(visible)
        guard ids.count == visible.count, order.filter(ids.contains) == visible else { return nil }
        let moved = offsets.map { visible[$0] }
        var remaining = visible.enumerated().compactMap { offsets.contains($0.offset) ? nil : $0.element }
        remaining.insert(contentsOf: moved, at: destination - offsets.count(in: 0 ..< destination))
        guard remaining != visible, remaining.map(pinned.contains) == visible.map(pinned.contains) else { return nil }

        var result = order
        var cursor = 0
        for index in order.indices where ids.contains(order[index]) {
            result[index] = remaining[cursor]
            cursor += 1
        }
        return result
    }

    static func sorted(_ entries: [SessionEntry], pinned: Set<String>, manualOrder: [String], sortOrder: String) -> [SessionEntry] {
        // The comparator runs thousands of times for a large fleet. Index the
        // saved order once, preserving the first occurrence of duplicate IDs.
        var ranks: [String: Int] = [:]
        ranks.reserveCapacity(manualOrder.count)
        for (index, id) in manualOrder.enumerated() where ranks[id] == nil {
            ranks[id] = index
        }
        return entries.sorted { lhs, rhs in
            if pinned.contains(lhs.id) != pinned.contains(rhs.id) {
                return pinned.contains(lhs.id)
            }
            if sortOrder == "recent", lhs.session.updatedAt != rhs.session.updatedAt {
                return (lhs.session.updatedAt ?? "") > (rhs.session.updatedAt ?? "")
            }
            if sortOrder == "machine", lhs.machineName != rhs.machineName {
                return lhs.machineName.localizedStandardCompare(rhs.machineName) == .orderedAscending
            }
            let left = ranks[lhs.id] ?? Int.max
            let right = ranks[rhs.id] ?? Int.max
            return left == right ? lhs.id < rhs.id : left < right
        }
    }
}
