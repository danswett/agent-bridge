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
