import Foundation

/// The sessions list's sorts; Your order is the default (#164, ui.md §6.1).
public enum SessionSort: String, Codable, Sendable, CaseIterable {
    case yours
    case recent
    case machine
}

/// One live session as the list sees it: which machine it is on, by the machine's key.
public struct SessionOrderEntry: Sendable, Equatable {
    public let machine: String
    public let session: BridgeSession

    public init(machine: String, session: BridgeSession) {
        self.machine = machine
        self.session = session
    }

    public var key: String {
        SessionOrder.key(machine: machine, session: session.id)
    }
}

public struct SessionArrangement: Sendable, Equatable {
    public let pinned: [SessionOrderEntry]
    public let sessions: [SessionOrderEntry]
}

/// The order of the sessions list: the person's, not the host's. Rule for rule the same as
/// src/AgentBridge.App.Core/SessionOrder.cs and pwa/js/session-order.js.
///
///   * Your order: a session never placed before goes to the top of the unpinned rows once,
///     newest first when several arrive together, then stays where it is. Only a move moves it.
///   * Pinned rows sit above the rest. Most recent: meaningful activity. Machine: by machine
///     name, then your order. Each sorts within Pinned and within the rest.
///
/// Kept in memory for now. Saving it on this device (falling back to Most recent when storage
/// fails), groups (#767), roaming (#759), Ended and unread are later slices.
public final class SessionOrder {
    /// Rows remembered whose sessions aren't shown now, bounded so the record never grows without end.
    static let maxKeys = 300

    /// The record a later slice saves, in pwa/js/session-order.js's shape.
    private struct State: Codable {
        var sort: SessionSort = .yours
        var pinned: [String] = []
        var order: [String] = []
    }

    private var state = State()
    private var activity: [String: (session: BridgeSession, at: String)] = [:]
    /// What the last arrange showed: moves are among the rows on screen, not rows remembered.
    private var shownPinned: [String] = []
    private var shownSessions: [String] = []
    /// Rows shown whose machine hasn't sent its whole list: they have no place yet.
    private var pending: Set<String> = []

    public init() {}

    public static func key(machine: String, session: String) -> String {
        "\(machine)\n\(session)"
    }

    public var sort: SessionSort {
        get { state.sort }
        set { state.sort = newValue }
    }

    public func isPinned(_ key: String) -> Bool {
        state.pinned.contains(key)
    }

    /// The same events as pwa/js/sessions-store.js; a reconnect snapshot is a baseline, not activity.
    private func observe(_ entry: SessionOrderEntry, snapshot: Bool) {
        let next = entry.session
        var at = next.updatedAt ?? ""
        if let was = activity[entry.key] {
            let prev = was.session
            let mattered = prev.status != next.status || prev.question?["id"] != next.question?["id"]
                || prev.activity?["userMessage"] != next.activity?["userMessage"]
                || prev.activity?["turn"] != next.activity?["turn"]
                || prev.activity?["turnCount"] != next.activity?["turnCount"]
            if snapshot || !mattered || at < was.at {
                at = was.at
            }
        }
        activity[entry.key] = (next, at)
    }

    /// Ties by id, then machine, so the order is stable.
    private static func tie(_ lhs: SessionOrderEntry, _ rhs: SessionOrderEntry) -> Bool {
        lhs.session.id != rhs.session.id ? lhs.session.id < rhs.session.id : lhs.machine < rhs.machine
    }

    private static func newer(_ lhs: SessionOrderEntry, _ rhs: SessionOrderEntry) -> Bool {
        let (left, right) = (lhs.session.updatedAt ?? "", rhs.session.updatedAt ?? "")
        return left != right ? left > right : tie(lhs, rhs)
    }

    /// entries: every live session shown. nameOf(machine): a machine's name, for the Machine sort.
    /// settled(machine): whether a machine has sent its whole list. Its sessions are placed only
    /// then, all together, newest first; until then they show at the top, newest first.
    public func arrange(
        _ entries: [SessionOrderEntry],
        nameOf: (String) -> String? = { _ in nil },
        settled: (String) -> Bool = { _ in true }
    ) -> SessionArrangement {
        for entry in entries {
            observe(entry, snapshot: !settled(entry.machine))
        }
        placeNew(entries.filter { settled($0.machine) }, all: entries)
        let placed = Set(state.pinned + state.order)
        let unplaced = entries.filter { !placed.contains($0.key) }.sorted(by: Self.newer).map(\.key)
        pending = Set(unplaced)
        var rank: [String: Int] = [:]
        for key in unplaced + state.pinned + state.order where rank[key] == nil {
            rank[key] = rank.count
        }
        func yours(_ lhs: SessionOrderEntry, _ rhs: SessionOrderEntry) -> Bool {
            rank[lhs.key, default: 0] < rank[rhs.key, default: 0]
        }
        func precedes(_ lhs: SessionOrderEntry, _ rhs: SessionOrderEntry) -> Bool {
            switch sort {
            case .yours:
                return yours(lhs, rhs)
            case .recent:
                let (left, right) = (activity[lhs.key]?.at ?? "", activity[rhs.key]?.at ?? "")
                return left != right ? left > right : Self.tie(lhs, rhs)
            case .machine:
                let names = (nameOf(lhs.machine) ?? "").localizedCaseInsensitiveCompare(nameOf(rhs.machine) ?? "")
                if names != .orderedSame {
                    return names == .orderedAscending
                }
                return lhs.machine != rhs.machine ? lhs.machine < rhs.machine : yours(lhs, rhs)
            }
        }
        let pins = Set(state.pinned)
        let pinned = entries.filter { pins.contains($0.key) }.sorted(by: precedes)
        let rest = entries.filter { !pins.contains($0.key) }.sorted(by: precedes)
        shownPinned = pinned.map(\.key)
        shownSessions = rest.map(\.key)
        return SessionArrangement(pinned: pinned, sessions: rest)
    }

    /// Sessions never placed go to the top of the unpinned rows, once. all: every session shown,
    /// which the trim never forgets.
    private func placeNew(_ entries: [SessionOrderEntry], all: [SessionOrderEntry]) {
        let placed = Set(state.pinned + state.order)
        var seen = Set<String>()
        let fresh = entries.filter { !placed.contains($0.key) }.sorted(by: Self.newer).map(\.key)
            .filter { seen.insert($0).inserted }
        guard !fresh.isEmpty else { return }
        state.order.insert(contentsOf: fresh, at: 0)
        let live = Set(all.map(\.key))
        for index in state.order.indices.reversed() where state.order.count + state.pinned.count > Self.maxKeys && !live.contains(state.order[index]) {
            state.order.remove(at: index)
        }
    }

    /// The shown rows a row moves among. Groups (#767) will narrow Sessions to the row's own group.
    private func shownGroup(_ key: String) -> [String]? {
        shownPinned.contains(key) ? shownPinned : shownSessions.contains(key) ? shownSessions : nil
    }

    /// Whether a row on screen can move by one (-1 up, 1 down) within its group: not a row its
    /// machine hasn't finished sending, nor past one.
    public func canMove(_ key: String, by delta: Int) -> Bool {
        guard sort == .yours, !pending.contains(key), let group = shownGroup(key),
              let index = group.firstIndex(of: key) else { return false }
        return group.indices.contains(index + delta) && !pending.contains(group[index + delta])
    }

    /// Moves a row past its neighbour on screen. Rows remembered for sessions not shown keep
    /// their places relative to each other.
    @discardableResult
    public func move(_ key: String, by delta: Int) -> Bool {
        guard canMove(key, by: delta), let group = shownGroup(key), let index = group.firstIndex(of: key) else {
            return false
        }
        insert(key, near: group[index + delta], after: delta > 0)
        return true
    }

    /// A drag: the row goes before (or after) the target row, and into the target's group, so a
    /// row dragged among the pinned ones is pinned.
    @discardableResult
    public func place(_ key: String, near target: String, after: Bool = false) -> Bool {
        guard sort == .yours, key != target, shownGroup(key) != nil, shownGroup(target) != nil,
              !pending.contains(key), !pending.contains(target) else { return false }
        insert(key, near: target, after: after)
        return true
    }

    private func insert(_ key: String, near target: String, after: Bool) {
        drop(key)
        func put(_ list: inout [String]) {
            let at = list.firstIndex(of: target).map { after ? $0 + 1 : $0 } ?? list.count
            list.insert(key, at: at)
        }
        if state.pinned.contains(target) {
            put(&state.pinned)
        } else {
            put(&state.order)
        }
    }

    private func drop(_ key: String) {
        state.pinned.removeAll { $0 == key }
        state.order.removeAll { $0 == key }
    }

    /// A pinned row goes to the foot of the pinned ones; an unpinned one to the top of the rest.
    public func setPinned(_ key: String, _ pinned: Bool) {
        guard isPinned(key) != pinned else { return }
        drop(key)
        if pinned {
            state.pinned.append(key)
        } else {
            state.order.insert(key, at: 0)
        }
    }

    /// A machine's complete list: rows remembered for its sessions that aren't in it ended while
    /// the app wasn't looking, and are forgotten.
    public func synced(machine: String, liveIDs: Set<String>) {
        let prefix = Self.key(machine: machine, session: "")
        func gone(_ key: String) -> Bool {
            key.hasPrefix(prefix) && !liveIDs.contains(String(key.dropFirst(prefix.count)))
        }
        activity = activity.filter { !gone($0.key) }
        state.order.removeAll(where: gone)
        state.pinned.removeAll(where: gone)
    }
}
