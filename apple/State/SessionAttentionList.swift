import AgentBridgeAppleCore
import Foundation

/// Input is the canonical list. A cached offline session can be browsed but cannot be answered.
@MainActor
struct SessionAttentionList {
    let waiting: [SessionEntry]
    let scoped: [SessionEntry]
    let elsewhere: Int
    private let eligible: Set<String>

    init(_ entries: [SessionEntry], samples: Bool = false,
         isLive: (HostStore) -> Bool = { $0.isLive }, includes: (SessionEntry) -> Bool = { _ in true })
    {
        let live = entries.filter { entry in
            !entry.ended && entry.session.status != "ending" && entry.session.attention != .signInNeeded &&
                (entry.host.map(isLive) ?? samples)
        }
        eligible = Set(live.map(\.id))
        waiting = live.filter { BridgeNotificationPlanner.pendingQuestion($0.session) != nil }
        scoped = waiting.filter(includes)
        elsewhere = waiting.count - scoped.count
    }

    var menuEntries: [SessionEntry] {
        Array(oldestFirst(waiting).prefix(8))
    }

    func nextWaitingID(after id: String?) -> String? {
        let ordered = oldestFirst(scoped)
        guard let index = ordered.firstIndex(where: { $0.id == id }),
              index + 1 < ordered.count else { return ordered.first?.id }
        return ordered[index + 1].id
    }

    private func oldestFirst(_ entries: [SessionEntry]) -> [SessionEntry] {
        entries.map { entry in
            (entry, SessionPresentation.date(entry.session.question?["askedAt"]?.string))
        }.sorted { lhs, rhs in
            switch (lhs.1, rhs.1) {
            case let (left?, right?) where left != right: left < right
            case (_?, nil): true
            case (nil, _?): false
            default: lhs.0.id < rhs.0.id
            }
        }.map(\.0)
    }

    func retainedIDs(visible: [SessionEntry], previous: [String]) -> [String] {
        let ids = visible.map(\.id)
        let displayed = Set(ids)
        return ids + previous.filter { eligible.contains($0) && !displayed.contains($0) }
    }

    /// Retain identities, never the earlier question or its answer permissions.
    func rows(in ordered: [SessionEntry], retaining previous: [String]) -> [SessionEntry] {
        let pending = Set(scoped.map(\.id))
        var result = ordered.filter { pending.contains($0.id) }
        guard !previous.isEmpty else { return result }
        let resolved = Dictionary(ordered.compactMap { entry -> (String, SessionEntry)? in
            guard eligible.contains(entry.id), entry.session.question == nil else { return nil }
            return (entry.id, entry)
        }, uniquingKeysWith: { first, _ in first })
        for (index, id) in previous.filter({ pending.contains($0) || resolved[$0] != nil }).enumerated() {
            if let entry = resolved[id] {
                result.insert(entry, at: min(index, result.count))
            }
        }
        return result
    }
}
