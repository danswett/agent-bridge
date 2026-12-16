import AgentBridgeAppleCore
import Foundation

struct SessionReadState {
    private(set) var versions: [String: String]
    private var legacy: Bool
    private let key: String
    private let defaults: UserDefaults?

    init(defaults: UserDefaults? = nil, scope: String = "") {
        self.defaults = defaults
        key = scope + ".read.turns.v1"
        let turns = defaults?.dictionary(forKey: key) as? [String: String]
        legacy = turns == nil
        versions = turns ?? defaults?.dictionary(forKey: scope + ".read") as? [String: String] ?? [:]
    }

    static func turn(_ session: BridgeSession) -> String? {
        guard let id = session.activity?["responseTurn"]?.string, !id.isEmpty else { return nil }
        return id
    }

    private mutating func migrate() {
        // Timestamps cannot be compared with turn IDs. Seed each host from its first snapshot.
        if legacy {
            versions = [:]
            legacy = false
        }
    }

    mutating func register(_ sessions: [BridgeSession], machine: String, keeping ids: Set<String>) {
        migrate()
        var changed = false
        for session in sessions {
            let id = machine + ":" + session.id
            guard ids.contains(id), versions[id] == nil else { continue }
            // Empty means we have seen this row before its first known reply.
            versions[id] = Self.turn(session) ?? ""
            changed = true
        }
        if versions.keys.contains(where: { !ids.contains($0) }) {
            versions = versions.filter { ids.contains($0.key) }
            changed = true
        }
        if changed {
            defaults?.set(versions, forKey: key)
        }
    }

    func isUnread(_ session: BridgeSession, id: String) -> Bool {
        guard !legacy, let seen = versions[id], let current = Self.turn(session) else { return false }
        return seen != current
    }

    mutating func markRead(_ session: BridgeSession, id: String) {
        guard let turn = Self.turn(session) else { return }
        migrate()
        guard versions[id] != turn else { return }
        versions[id] = turn
        defaults?.set(versions, forKey: key)
    }
}

struct VisibleReply: Equatable {
    let scope: UUID
    let connection: UUID?
    let id: String
    let turn: String

    static func waitUntilRead(sleep: (Duration) async throws -> Void = { try await Task.sleep(for: $0) }) async -> Bool {
        do {
            try await sleep(.seconds(1))
            return !Task.isCancelled
        } catch {
            return false
        }
    }
}
