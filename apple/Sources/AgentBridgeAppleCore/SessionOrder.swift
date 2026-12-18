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

public enum SessionOrderGroup: Sendable, Equatable {
    case pinned
    case sessions
}

/// Where a row on screen stands in its group, 1-based, for what a grab says.
public struct SessionOrderPosition: Sendable, Equatable {
    public let group: SessionOrderGroup
    public let at: Int
    public let of: Int
}

public enum SessionOrderFailure: Sendable, Equatable {
    case none
    case loadFailed
    case saveFailed
}

/// Where this device keeps the order: the record as JSON text under one key, as
/// pwa/js/session-order.js keeps it in localStorage. A throw is storage that can't be read or written.
public protocol SessionOrderStorage {
    func load(_ key: String) throws -> String?
    func save(_ value: String, forKey key: String) throws
}

public struct UserDefaultsSessionOrderStorage: SessionOrderStorage {
    private let defaults: UserDefaults

    public init(_ defaults: UserDefaults = .standard) {
        self.defaults = defaults
    }

    public func load(_ key: String) -> String? {
        defaults.string(forKey: key)
    }

    public func save(_ value: String, forKey key: String) {
        defaults.set(value, forKey: key)
    }
}

/// The order of the sessions list: the person's, not the host's. Rule for rule the same as
/// src/AgentBridge.App.Core/SessionOrder.cs and pwa/js/session-order.js.
///
///   * Your order: a session never placed before goes to the top of the unpinned rows once,
///     newest first when several arrive together, then stays where it is. Only a move moves it.
///   * Pinned rows sit above the rest. Most recent: meaningful activity. Machine: by machine
///     name, then your order. Each sorts within Pinned and within the rest.
///
/// Kept on this device, saved on each change. Storage that can't be read or written falls back
/// to Most recent: an order that can't be kept would be lost at the next start. Groups (#767)
/// are src/AgentBridge.App.Core/SessionGroups.cs's; roaming (#759), Ended and unread are later slices.
/// A row whose session holds a role seat is kept by the role (#4977 R9b, pwa/js/session-order.js), so
/// a successor seated in the same role takes its place, pin and group.
public final class SessionOrder {
    /// Rows remembered whose sessions aren't shown now, bounded so the record never grows without end.
    static let maxKeys = 300
    public static let storageKey = "agent-bridge.app.order"
    static let maxGroups = 32
    static let day: TimeInterval = 86400

    /// The record kept, in pwa/js/session-order.js's shape. groupRecords ({groups, membership})
    /// is written beside it from the register maps, which keep the groups' order.
    private struct State: Codable {
        var sort: SessionSort = .yours
        var pinned: [String] = []
        var order: [String] = []
        /// When each grouped row was last listed, in ms since 1970, to forget it 30 days on.
        var groupListed: [String: Int64] = [:]
        /// This device's tag on its register writes, made at the first.
        var groupDeviceTag: String?
        /// This device's collapsed groups (session-order-roaming.md §3): never in groupRecords.
        var collapsedGroups: [String] = []
        /// Row registers from the order record (session-order-roaming.md §4), kept as a rows-only record
        /// until rows are projected here, so a write of ours never drops them.
        var orderRows: String?
    }

    private let storage: (any SessionOrderStorage)?
    private let now: () -> Date
    public private(set) var failure = SessionOrderFailure.none
    private var state = State()
    private var groupRegisters = RegisterMap()
    private var memberRegisters = RegisterMap()
    /// Listing times changed since the last save; they are saved at most daily on their own.
    private var listingDirty = false
    private var listingSavedAt: Date
    private var activity: [String: (session: BridgeSession, at: String)] = [:]
    /// What the last arrange showed: moves are among the rows on screen, not rows remembered.
    private var shownPinned: [String] = []
    private var shownSessions: [String] = []
    /// Rows shown whose machine hasn't sent its whole list: they have no place yet.
    private var pending: Set<String> = []
    /// Role continuity (#4977 R9, RoleSeats): which session (lower case) holds which role now. A held
    /// role's row is the role's, so its successor inherits its place, pin and group. Every public
    /// method takes a row's own key (machine, line feed, session).
    private var holders: [String: String] = [:]
    /// Each held role shown at the last arrange, to the own key of the row showing it.
    private var holding: [String: String] = [:]
    /// Told of each of this device's own changes, never a roamed record's (onChange in pwa/js/session-order.js).
    public var onChange: (() -> Void)?
    private var applyingRecord = false
    /// The highest register counter of a roamed record staged but not drawn yet: this device's next write goes above it.
    private var stagedCounter: Int64 = 0

    /// storage: where the order is kept, or nil to keep it only while the app runs. now: the clock
    /// a deletion's tombstone and a row's listing time read.
    public init(storage: (any SessionOrderStorage)? = nil, now: @escaping () -> Date = Date.init) {
        self.storage = storage
        self.now = now
        listingSavedAt = now()
        do {
            (state, groupRegisters, memberRegisters) = try Self.read(storage?.load(Self.storageKey))
        } catch {
            failure = .loadFailed
            state.sort = .recent
        }
    }

    /// A stored record, sanitised as pwa/js/session-order.js's read() does: what isn't readable
    /// is left out, fields it doesn't know are dropped, and a sort it doesn't know is Your order.
    /// Registers are cleaned as SessionGroups.cs's constructor cleans them.
    private static func read(_ raw: String?) -> (State, RegisterMap, RegisterMap) {
        let data = Data((raw ?? "").utf8)
        let record = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] ?? [:]
        func strings(_ field: String) -> [String] {
            var seen = Set<String>()
            let list = (record[field] as? [Any] ?? []).compactMap { $0 as? String }
            return list.filter { seen.insert($0).inserted }
        }
        let pinned = strings("pinned")
        let pins = Set(pinned)
        let sort = (record["sort"] as? String).flatMap(SessionSort.init(rawValue:)) ?? .yours
        var state = State(sort: sort, pinned: pinned, order: strings("order").filter { !pins.contains($0) })
        let records = (try? JSONDecoder().decode(JSONValue.self, from: data))?["groupRecords"]
        var reader = JSONReader(units: Array((raw ?? "").utf16))
        let stored = (try? reader.document())?["groupRecords"]?["groups"]?.pairs?.map(\.0) ?? []
        var groups = RegisterMap(records?["groups"], order: stored)
        // A live group needs a usable name, as the PWA reads it.
        for key in groups.keys where groups[key]?.tombstone == false && !Self.usable(groups[key]?.value) {
            groups[key] = nil
        }
        let live = Set(groups.keys.filter { groups[$0]?.tombstone == false })
        for (key, value) in record["groupListed"] as? [String: Any] ?? [:] {
            if let ms = value as? Double, ms.isFinite, ms.rounded() == ms, abs(ms) < 9e15 {
                state.groupListed[key] = Int64(ms)
            }
        }
        let tag = record["groupDeviceTag"] as? String ?? ""
        state.groupDeviceTag = tag.count == 32 && tag.allSatisfy { "0123456789abcdef".contains($0) } ? tag : nil
        state.collapsedGroups = strings("collapsedGroups").filter(live.contains)
        state.orderRows = record["orderRows"] as? String
        return (state, groups, RegisterMap(records?["membership"]))
    }

    private func save() {
        // As SessionGroups.Saved(): the daily listing clock restarts whether or not the write lands.
        (listingDirty, listingSavedAt) = (false, now())
        if !applyingRecord { onChange?() }
        // A failed read left fallback state, not the person's saved order. Never overwrite it.
        guard failure != .loadFailed, let storage else { return }
        let live = Set(groups.map(\.id))
        state.collapsedGroups.removeAll { !live.contains($0) }
        do {
            let text = try String(decoding: JSONEncoder().encode(state), as: UTF8.self)
            let records = #"{"groups":\#(groupRegisters.json),"membership":\#(memberRegisters.json)}"#
            try storage.save(#"{"groupRecords":\#(records),"# + text.dropFirst(), forKey: Self.storageKey)
            failure = .none
        } catch {
            // The list says Most recent rather than pretend. Recovery enables Your order
            // without selecting it.
            state.sort = .recent
            failure = .saveFailed
        }
    }

    public static func key(machine: String, session: String) -> String {
        "\(machine)\n\(session)"
    }

    /// Whether the order can be kept. When it can't, the list is Most recent.
    public var usable: Bool {
        failure == .none
    }

    public var sort: SessionSort {
        get { usable ? state.sort : .recent }
        set {
            guard state.sort != newValue else { return }
            state.sort = newValue
            save()
        }
    }

    public func isPinned(_ key: String) -> Bool {
        state.pinned.contains(kept(key))
    }

    /// The pinned rows' own keys, as pwa/js/session-order.js pinnedKeys: a role's pin is told as its
    /// holder's row while one is shown, and not at all while none is.
    public var pinnedKeys: [String] {
        state.pinned.flatMap { (key: String) -> [String] in
            key.hasPrefix(RoleSeats.roleHost + "\n") ? holding[key].map { [$0] } ?? [] : [key]
        }
    }

    /// holders: session id to role id, from RoleSeats.holders. Takes effect at the next arrange;
    /// whether they changed.
    @discardableResult
    public func setHolders(_ holders: [String: String]) -> Bool {
        guard holders != self.holders else { return false }
        self.holders = holders
        return true
    }

    /// A row's key as kept: its role's, if its session holds one.
    func kept(_ key: String) -> String {
        guard let cut = key.firstIndex(of: "\n"), cut > key.startIndex,
              key[..<cut] != RoleSeats.roleHost,
              let role = holders[key[key.index(after: cut)...].lowercased()] else { return key }
        return RoleSeats.roleKey(role)
    }

    /// A session seen holding a role: the row it had becomes the role's, once, if the role has none
    /// (its first holder seen here). A role that has a row keeps it, and the session's own goes.
    private func adopt(_ own: String, as role: String) -> Bool {
        let had = state.pinned.contains(role) || state.order.contains(role)
        var changed = false
        let pin = state.pinned.firstIndex(of: own), row = state.order.firstIndex(of: own)
        if pin != nil || row != nil {
            if had {
                drop(own)
            } else {
                if let pin { state.pinned[pin] = role } else if let row { state.order[row] = role }
                // Its row register goes with it, so the record carries the role's inherited pin and rank.
                var rows = rowRegisters
                if let r = rows[own], !r.tombstone {
                    rows[role] = GroupRegister(value: r.value, counter: nextCounter(rows),
                                               deviceTag: state.groupDeviceTag ?? "", pinned: r.pinned)
                    rows[own] = nil
                    try? storeRows(rows)
                }
            }
            changed = true
        }
        if let group = rawGroup(own) {
            if !had, rawGroup(role) == nil {
                write(member: true, role, group)
                state.groupListed[role] = state.groupListed[own] ?? nowMs
            }
            write(member: true, own, nil)
            state.groupListed[own] = nil
            changed = true
        }
        return changed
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
    /// then, all together, newest first; until then they show at the top, newest first. knownLive:
    /// every live row before any filter, for the 30-day group retention; entries when nil.
    public func arrange(
        _ entries: [SessionOrderEntry],
        nameOf: (String) -> String? = { _ in nil },
        settled: (String) -> Bool = { _ in true },
        knownLive: [SessionOrderEntry]? = nil
    ) -> SessionArrangement {
        for entry in entries {
            observe(entry, snapshot: !settled(entry.machine))
        }
        if activity.count > Self.maxKeys {
            // Sessions that vanished without a complete list from their machine are forgotten here.
            let live = Set((knownLive ?? entries).map(\.key))
            activity = activity.filter { live.contains($0.key) }
        }
        var adopted = false
        for entry in entries where settled(entry.machine) && kept(entry.key) != entry.key {
            adopted = adopt(entry.key, as: kept(entry.key)) || adopted
        }
        let changed = remember(knownLive ?? entries, settled: settled) || adopted
        placeNew(entries.filter { settled($0.machine) }, all: entries, changed: changed)
        let placed = Set(state.pinned + state.order)
        let unplaced = entries.filter { !placed.contains(kept($0.key)) }.sorted(by: Self.newer)
        pending = Set(unplaced.map(\.key))
        var rank: [String: Int] = [:]
        for key in unplaced.map({ kept($0.key) }) + state.pinned + state.order where rank[key] == nil {
            rank[key] = rank.count
        }
        func yours(_ lhs: SessionOrderEntry, _ rhs: SessionOrderEntry) -> Bool {
            rank[kept(lhs.key), default: 0] < rank[kept(rhs.key), default: 0]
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
        let pinned = entries.filter { pins.contains(kept($0.key)) }.sorted(by: precedes)
        let rest = entries.filter { !pins.contains(kept($0.key)) }.sorted(by: precedes)
        shownPinned = pinned.map(\.key)
        shownSessions = rest.map(\.key)
        let held = entries.map { (entry: SessionOrderEntry) -> (String, String) in (kept(entry.key), entry.key) }
        holding = Dictionary(held.filter { $0.0 != $0.1 }, uniquingKeysWith: { (_: String, last: String) in last })
        return SessionArrangement(pinned: pinned, sessions: rest)
    }

    /// Sessions never placed go to the top of the unpinned rows, once. all: every session shown,
    /// which the trim never forgets. changed: group retention asks for a save anyway.
    private func placeNew(_ entries: [SessionOrderEntry], all: [SessionOrderEntry], changed: Bool) {
        let placed = Set(state.pinned + state.order)
        var seen = Set<String>()
        let fresh = entries.filter { !placed.contains(kept($0.key)) }.sorted(by: Self.newer).map { kept($0.key) }
            .filter { seen.insert($0).inserted }
        guard changed || !fresh.isEmpty else { return }
        state.order.insert(contentsOf: fresh, at: 0)
        let live = Set(all.map { kept($0.key) })
        for index in state.order.indices.reversed() where state.order.count + state.pinned.count > Self.maxKeys && !live.contains(state.order[index]) {
            state.order.remove(at: index)
        }
        save()
    }

    /// The shown rows a row moves among: Pinned, or the rows of its own group.
    private func shownGroup(_ key: String) -> [String]? {
        if shownPinned.contains(key) {
            return shownPinned
        }
        let id = groupOf(key)
        return shownSessions.contains(key) ? shownSessions.filter { groupOf($0) == id } : nil
    }

    /// Whether a row on screen can move by one (-1 up, 1 down): within its group, or across its
    /// group's edge; not a row its machine hasn't finished sending, nor past one.
    public func canMove(_ key: String, by delta: Int) -> Bool {
        guard sort == .yours, !pending.contains(key), let group = shownGroup(key),
              let index = group.firstIndex(of: key) else { return false }
        if group.indices.contains(index + delta) {
            return !pending.contains(group[index + delta])
        }
        return crossing(key, by: delta) != nil
    }

    /// Whether a row has a place in the order (as kept); a row forgotten as ended has none. Changes nothing.
    public func isPlaced(_ key: String) -> Bool {
        let key = kept(key)
        return state.pinned.contains(key) || state.order.contains(key)
    }

    public func isPending(_ key: String) -> Bool {
        pending.contains(key)
    }

    /// Where a row on screen stands in its group; nil if it isn't shown.
    public func position(_ key: String) -> SessionOrderPosition? {
        guard let group = shownGroup(key), let index = group.firstIndex(of: key) else { return nil }
        let name: SessionOrderGroup = shownPinned.contains(key) ? .pinned : .sessions
        return SessionOrderPosition(group: name, at: index + 1, of: group.count)
    }

    /// The rows either side of a shown one in its group, so a cancelled move can put it back.
    public func neighbours(_ key: String) -> (previous: String?, next: String?)? {
        guard let group = shownGroup(key), let index = group.firstIndex(of: key) else { return nil }
        let previous = index > 0 ? group[index - 1] : nil
        return (previous, group.indices.contains(index + 1) ? group[index + 1] : nil)
    }

    /// Moves a row past its neighbour on screen, or across its group's edge. Rows remembered for
    /// sessions not shown keep their places relative to each other.
    @discardableResult
    public func move(_ key: String, by delta: Int) -> Bool {
        guard canMove(key, by: delta), let group = shownGroup(key), let index = group.firstIndex(of: key) else {
            return false
        }
        if group.indices.contains(index + delta) {
            insert(kept(key), near: kept(group[index + delta]), after: delta > 0)
        } else if let cross = crossing(key, by: delta) {
            try? setGroup(key, cross.group)
            if let anchor = cross.anchor {
                insert(kept(key), near: kept(anchor), after: cross.after)
            }
        }
        return true
    }

    /// Where an unpinned row goes past its group's edge: the sections run each group in turn, then
    /// Sessions (nil), never Pinned. Down lands at the top of the next open section, up at the foot
    /// of the previous one; a collapsed group is passed over. Nil at the first and last places, for
    /// a pinned row, or when the row it would land beside is pending.
    private func crossing(_ key: String, by delta: Int) -> (group: String?, anchor: String?, after: Bool)? {
        guard !isPinned(key) else { return nil }
        let sections: [String?] = groups.map(\.id) + [nil]
        guard let from = sections.firstIndex(of: groupOf(key)) else { return nil }
        for index in stride(from: from + delta, to: delta > 0 ? sections.count : -1, by: delta) {
            let section = sections[index]
            if let section, isGroupCollapsed(section) {
                continue
            }
            let members = shownSessions.filter { groupOf($0) == section }
            guard let anchor = delta > 0 ? members.first : members.last else { return (section, nil, false) }
            return pending.contains(anchor) ? nil : (section, anchor, delta < 0)
        }
        return nil
    }

    /// A drag: the row goes before (or after) the target row. Beside a pinned row it is pinned and
    /// keeps its group; beside an unpinned one it joins that row's group, or leaves its own for
    /// Sessions, as Alt+Up/Down does at a group's edge (PWA #8268). join: false puts a cancelled
    /// grab back without changing its group.
    @discardableResult
    public func place(_ key: String, near target: String, after: Bool = false, join: Bool = true) -> Bool {
        guard sort == .yours, key != target, shownGroup(key) != nil, shownGroup(target) != nil,
              !pending.contains(key), !pending.contains(target) else { return false }
        if join, !isPinned(target) {
            self.join(kept(key), groupOf(target))
        }
        insert(kept(key), near: kept(target), after: after)
        return true
    }

    /// Rows on screen rearranged among the slots they already hold, as welshofer's visible-row moves
    /// (#7921, on #7871) write them: `to` is `from` reordered, each row shown and placed, none crossing
    /// Pinned's edge. Rows not shown keep their slots.
    @discardableResult
    public func permute(_ from: [String], to: [String]) -> Bool {
        let (old, new) = (from.map { kept($0) }, to.map { kept($0) })
        guard sort == .yours, from != to, Set(old).count == old.count, Set(old) == Set(new),
              from.allSatisfy({ shownGroup($0) != nil && !pending.contains($0) }),
              from.map({ isPinned($0) }) == to.map({ isPinned($0) }) else { return false }
        let moving = Set(old)
        func fill(_ list: inout [String]) {
            let members = Set(list)
            var next = new.filter { members.contains($0) }.makeIterator()
            for index in list.indices where moving.contains(list[index]) {
                list[index] = next.next() ?? list[index]
            }
        }
        fill(&state.pinned)
        fill(&state.order)
        for (was, row) in zip(old, new) where was != row {
            project(row)
        }
        save()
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
        project(key)
        save()
    }

    private func drop(_ key: String) {
        state.pinned.removeAll { $0 == key }
        state.order.removeAll { $0 == key }
    }

    /// A pinned row goes to the foot of the pinned ones; an unpinned one to the top of the rest.
    public func setPinned(_ key: String, _ pinned: Bool) {
        guard isPinned(key) != pinned else { return }
        let key = kept(key)
        drop(key)
        if pinned {
            state.pinned.append(key)
        } else {
            state.order.insert(key, at: 0)
        }
        project(key)
        save()
    }

    /// A machine's complete list: rows remembered for its sessions that aren't in it ended while
    /// the app wasn't looking, and are forgotten.
    public func synced(machine: String, liveIDs: Set<String>) {
        let prefix = Self.key(machine: machine, session: "")
        func gone(_ key: String) -> Bool {
            key.hasPrefix(prefix) && !liveIDs.contains(String(key.dropFirst(prefix.count)))
        }
        activity = activity.filter { !gone($0.key) }
        let before = state.order.count + state.pinned.count
        state.order.removeAll(where: gone)
        state.pinned.removeAll(where: gone)
        if state.order.count + state.pinned.count != before {
            save()
        }
    }
}

// MARK: - Groups (#767), rule for rule src/AgentBridge.App.Core/SessionGroups.cs

public extension SessionOrder {
    /// The groups, in the order they were made.
    var groups: [SessionGroup] {
        groupRegisters.keys.compactMap { id in
            guard let group = groupRegisters[id], !group.tombstone, Self.usable(group.value),
                  let name = group.value else { return nil }
            return SessionGroup(id: id, name: name)
        }
    }

    /// A row's group; nil (Sessions) when it has none, or its group was deleted.
    func groupOf(_ key: String) -> String? {
        rawGroup(kept(key))
    }

    /// The group of a key as kept (a role's, or a session's that holds none).
    private func rawGroup(_ key: String) -> String? {
        guard let member = memberRegisters[key], !member.tombstone, let id = member.value,
              let group = groupRegisters[id], !group.tombstone, Self.usable(group.value) else { return nil }
        return id
    }

    /// How many of the rows the last arrange showed unpinned are in each group.
    func groupCounts() -> [String: Int] {
        var counts = Dictionary(uniqueKeysWithValues: groups.map { ($0.id, 0) })
        for key in shownSessions {
            if let id = groupOf(key) {
                counts[id, default: 0] += 1
            }
        }
        return counts
    }

    internal static func usable(_ name: String?) -> Bool {
        guard let name else { return false }
        return !name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && name.unicodeScalars.count <= 40
    }

    /// A name trimmed and checked: 1 to 40 characters, not a section's, and not another group's
    /// ignoring case. except: the group being renamed.
    @discardableResult
    func validateGroupName(_ name: String, except: String? = nil) throws -> String {
        let clean = name.trimmingCharacters(in: OrderRecord.space)
        guard !clean.isEmpty, clean.unicodeScalars.count <= 40 else { throw SessionGroupError.nameLength }
        // order-records.md §3: a name the record would refuse is never written.
        guard !OrderRecord.badText(clean) else { throw SessionGroupError.nameCharacters }
        let taken = ["Pinned", "Sessions", "Ended"] + groups.filter { $0.id != except }.map(\.name)
        if taken.contains(where: { $0.caseInsensitiveCompare(clean) == .orderedSame }) {
            throw SessionGroupError.nameTaken
        }
        return clean
    }

    /// A new group, listed after the others. Returns its id.
    @discardableResult
    func createGroup(_ name: String) throws -> String {
        let clean = try validateGroupName(name)
        guard groups.count < Self.maxGroups else { throw SessionGroupError.tooManyGroups }
        let id = UUID().uuidString.lowercased()
        write(member: false, id, clean)
        save()
        return id
    }

    func renameGroup(_ id: String, to name: String) throws {
        try requireGroup(id)
        try write(member: false, id, validateGroupName(name, except: id))
        save()
    }

    /// Puts a row in a group, or in none (nil). A row that changes group goes to the top of the
    /// unpinned rows, as a new one does.
    func setGroup(_ key: String, _ id: String?) throws {
        guard !key.isEmpty else { throw SessionGroupError.emptyKey }
        if let id {
            try requireGroup(id)
        }
        let key = kept(key)
        guard rawGroup(key) != id else { return }
        join(key, id)
        if !state.pinned.contains(key) {
            state.order.removeAll { $0 == key }
            state.order.insert(key, at: 0)
            project(key)
        }
        save()
    }

    /// Its unpinned members return together to the top of the rest, in their order.
    func deleteGroup(_ id: String) throws {
        try requireGroup(id)
        let members = memberRegisters.keys.filter { rawGroup($0) == id }
        let lifted = Set(members)
        state.order = state.order.filter(lifted.contains) + state.order.filter { !lifted.contains($0) }
        // Projecting one lifted row leaves its whole list's row registers in this order, so the record keeps the lift.
        if let first = state.order.first(where: { lifted.contains($0) && !$0.hasPrefix("\n") }) {
            project(first)
        }
        for key in members {
            write(member: true, key, nil)
            state.groupListed[key] = nil
        }
        write(member: false, id, nil, tombstone: true)
        save()
    }

    /// Collapse is this device's (session-order-roaming.md §3), never in the group registers.
    func isGroupCollapsed(_ id: String) -> Bool {
        state.collapsedGroups.contains(id) && groups.contains { $0.id == id }
    }

    func setGroupCollapsed(_ id: String, _ collapsed: Bool) throws {
        try requireGroup(id)
        state.collapsedGroups.removeAll { $0 == id }
        if collapsed {
            state.collapsedGroups.append(id)
        }
        save()
    }

    /// Saves listing times not saved yet, as the app goes away.
    func flush() {
        if listingDirty {
            save()
        }
    }

    /// Writes a kept row's membership without moving it, as the PWA's #join does.
    private func join(_ key: String, _ id: String?) {
        guard rawGroup(key) != id else { return }
        write(member: true, key, id)
        state.groupListed[key] = id == nil ? nil : nowMs
    }

    private func requireGroup(_ id: String) throws {
        guard groups.contains(where: { $0.id == id }) else { throw SessionGroupError.noSuchGroup }
    }

    private var nowMs: Int64 {
        Int64((now().timeIntervalSince1970 * 1000).rounded(.down))
    }

    /// A register written by this device, with a counter above every one it has seen.
    private func write(member: Bool, _ key: String, _ value: String?, tombstone: Bool = false) {
        let counter = nextCounter(rowRegisters)
        let day = tombstone ? today : nil
        let register = GroupRegister(value: value, counter: counter, deviceTag: state.groupDeviceTag ?? "",
                                     tombstone: tombstone, day: day)
        if member {
            memberRegisters[key] = register
        } else {
            groupRegisters[key] = register
        }
    }

    /// The counter of this device's next write, above every register it holds; makes its device tag at the first.
    private func nextCounter(_ rows: [String: GroupRegister]) -> Int64 {
        let counters = (groupRegisters.registers + memberRegisters.registers + rows.values).map(\.counter)
        if state.groupDeviceTag == nil {
            state.groupDeviceTag = UUID().uuidString.lowercased().replacingOccurrences(of: "-", with: "")
        }
        return max(counters.max() ?? 0, stagedCounter) + 1
    }

    /// A person's move or pin is a row register, so it can roam (§5), as #project in pwa/js/session-order.js. The
    /// moved row, and any row in its list without one yet, get fractional keys between their neighbours; a list whose
    /// keys disagree with its order, or have no room left, is re-keyed whole.
    private func project(_ key: String) {
        let pinned = state.pinned.contains(key)
        let list = (pinned ? state.pinned : state.order).filter { !$0.hasPrefix("\n") }
        guard list.contains(key) else { return }
        var rows = rowRegisters
        let keys = list.map { (row: String) -> String? in
            guard row != key, let r = rows[row], !r.tombstone, r.pinned == pinned else { return nil }
            return r.value ?? ""
        }
        var (fresh, lo) = ([(String, String)](), "")
        for (i, known) in keys.enumerated() {
            if let known {
                guard OrderRecord.ordinal(lo, known) else {
                    fresh = []
                    break
                }
                lo = known
                continue
            }
            let next = keys.dropFirst(i + 1).compactMap(\.self).first
            guard let f = OrderRows.keyBetween(lo, next) else {
                fresh = []
                break
            }
            fresh.append((list[i], f))
            lo = f
        }
        if fresh.isEmpty { fresh = Array(zip(list, OrderRows.spread(list.count))) }
        var counter = nextCounter(rows)
        for (row, f) in fresh {
            rows[row] = GroupRegister(value: f, counter: counter, deviceTag: state.groupDeviceTag ?? "",
                                      pinned: pinned)
            counter += 1
        }
        try? storeRows(rows)
    }

    /// Keeps exact listing times in memory and forgets a membership 30 days after its row was
    /// last listed, unless its machine hasn't sent its whole list. Whether to save: on a change,
    /// or when listing times have waited a day.
    private func remember(_ entries: [SessionOrderEntry], settled: (String) -> Bool) -> Bool {
        let live = Set(entries.map { kept($0.key) })
        let stamp = nowMs
        var changed = false
        for key in memberRegisters.keys where rawGroup(key) != nil {
            let last = state.groupListed[key]
            if live.contains(key) || last == nil {
                listingDirty = listingDirty || last != stamp
                state.groupListed[key] = stamp
                changed = changed || last == nil
            } else if let last, stamp - last > 30 * 86_400_000,
                      key.hasPrefix(RoleSeats.roleHost + "\n") || settled(String(key.prefix { $0 != "\n" }))
            {
                // A role has no machine to settle: pwa/js/session-order.js #rememberGroups forgets it by age alone.
                write(member: true, key, nil)
                state.groupListed[key] = nil
                changed = true
            }
        }
        return changed || (listingDirty && now().timeIntervalSince(listingSavedAt) >= Self.day)
    }
}

// MARK: The order record, as SyncStore in SessionOrder.cs

extension SessionOrder {
    private var today: Int64 { Int64((now().timeIntervalSince1970 / Self.day).rounded(.down)) }

    private var rowRegisters: [String: GroupRegister] {
        state.orderRows.flatMap { try? OrderRecord.parse($0, limits: false) }?.rows ?? [:]
    }

    /// Refuses rows the store couldn't read back (over 64 devices or hosts), keeping the last it could, so they never
    /// read as none.
    private func storeRows(_ rows: [String: GroupRegister]) throws {
        let text = rows.isEmpty ? nil : OrderRecord.encode(OrderState(rows: rows), nowDay: today)
        if let text { _ = try OrderRecord.parse(text, limits: false) }
        state.orderRows = text
    }

    private var orderState: OrderState {
        let all = { (map: RegisterMap) -> [String: GroupRegister] in
            Dictionary(uniqueKeysWithValues: map.keys.compactMap { key in map[key].map { (key, $0) } })
        }
        return OrderState(rows: rowRegisters, membership: all(memberRegisters), groups: all(groupRegisters))
    }

    /// The record to write, never which groups are collapsed; as syncStore.read in pwa/js/session-order.js, rows of no
    /// machine are left out, and the rest fitted as fitOrder fits it.
    func orderRecordText() throws -> String {
        var local = orderState
        (local.rows, local.membership) = (local.rows.filter { !$0.key.hasPrefix("\n") },
                                          local.membership.filter { !$0.key.hasPrefix("\n") })
        return try OrderRows.fit(local, nowDay: today).text
    }

    /// Raises this device's next register counter above every one in a record staged but not drawn yet.
    func observeCounters(_ text: String) throws {
        let staged = try OrderRecord.parse(text)
        for registers in [staged.rows, staged.membership, staged.groups] {
            for register in registers.values { stagedCounter = max(stagedCounter, register.counter) }
        }
    }

    /// Merges a record from the hub into this device's registers, draws its rows into the lists and saves them.
    func applyOrderRecord(_ text: String) throws {
        let merged = try OrderRecord.merge(orderState, OrderRecord.parse(text))
        try storeRows(merged.rows)
        for key in merged.groups.keys.sorted(by: OrderRecord.ordinal) { groupRegisters[key] = merged.groups[key] }
        for key in merged.membership.keys.sorted(by: OrderRecord.ordinal) {
            memberRegisters[key] = merged.membership[key]
        }
        (state.pinned, state.order) = OrderRows.arrangeRows(merged.rows, pinned: state.pinned, order: state.order)
        applyingRecord = true
        defer { applyingRecord = false }
        save()
    }
}
