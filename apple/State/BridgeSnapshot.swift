import Foundation
#if os(iOS)
    import ActivityKit

    struct BridgeActivityAttributes: ActivityAttributes {
        typealias ContentState = BridgeSnapshot
    }
#endif

/// The extension has no access to the protocol, credentials, session names or message text.
struct BridgeSnapshot: Codable, Hashable, Sendable {
    let total: Int
    let waiting: Int
    let working: Int
    let updatedAt: Date
    var demo: Bool?

    var staleDate: Date { updatedAt.addingTimeInterval(5 * 60) }

    #if os(iOS)
        private static var file: URL? {
            FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: "group.dev.agentbridge.mobile")?
                .appendingPathComponent("sessions.json")
        }

        static func read() -> Self? {
            guard let file, let data = try? Data(contentsOf: file) else { return nil }
            return try? JSONDecoder().decode(Self.self, from: data)
        }

        static func save(_ value: Self?) throws {
            guard let file else { throw CocoaError(.fileWriteNoPermission) }
            if let value {
                try JSONEncoder().encode(value).write(to: file, options: [.atomic, .completeFileProtectionUntilFirstUserAuthentication])
            } else if FileManager.default.fileExists(atPath: file.path) {
                try FileManager.default.removeItem(at: file)
            }
        }
    #endif
}

extension BridgeSnapshot {
    /// Counts are mutually exclusive. Treat an inconsistent or future-dated
    /// reading like an expired one, including after the system clock moves.
    func current(at date: Date) -> Self? {
        guard date >= updatedAt, date < staleDate, total >= 0,
              waiting >= 0, working >= 0, waiting <= total, working <= total - waiting
        else { return nil }
        return self
    }

    static let allSessionsURL = URL(string: "agentbridge://sessions")

    func waitingURL(at date: Date) -> URL? {
        guard let value = current(at: date), value.waiting > 0 else { return nil }
        return URL(string: "agentbridge://sessions/waiting")
    }
}

extension BridgeSnapshot {
    struct ActivitySummary: Equatable {
        let count: Int
        let label: String
        var compact: String { count > 99 ? "99+" : String(count) }
    }

    func activitySummary(at date: Date) -> ActivitySummary? {
        guard current(at: date) != nil else { return nil }
        if waiting > 0 { return ActivitySummary(count: waiting, label: "\(waiting) waiting") }
        if working > 0 { return ActivitySummary(count: working, label: "\(working) working") }
        return ActivitySummary(count: total, label: total == 1 ? "1 idle session" : "\(total) idle sessions")
    }
}
