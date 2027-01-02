import AgentBridgeAppleCore
import Foundation

/// Bind the menu action to the row that opened it. The selection, active
/// account and connection can all change while the editor is open.
@MainActor
struct SessionRename {
    let host: HostStore
    private let connection: UUID
    private let instance: String
    private let sessionID: String
    private let previous: String?

    init?(_ entry: SessionEntry) {
        guard let host = entry.host, !entry.ended, host.can("sessions.read"),
              host.readOnlyReason == nil, entry.session.status != "ending" else { return nil }
        self.host = host
        connection = host.connectionID
        instance = host.instance
        sessionID = entry.session.id
        previous = entry.session.displayTitle
    }

    func save(_ input: String, on currentHosts: [HostStore]) async throws {
        let title = try SessionTitle.normalized(input)
        guard currentHosts.contains(where: { $0 === host }), host.can("sessions.read"),
              host.connectionID == connection, host.instance == instance, host.readOnlyReason == nil,
              let current = host.sessions.first(where: { $0.id.utf8.elementsEqual(sessionID.utf8) }), current.status != "ending"
        else { throw BridgeOperationError("The session or connection changed. Reopen Rename to try again.") }
        guard current.displayTitle == previous else {
            throw BridgeOperationError("The name changed on another device. Reopen Rename to see it.")
        }
        if title == (previous ?? "") { return }

        // session.rename changes a fleet name on the local pipe. session.title
        // is the host's display title and comes back through normal upserts.
        do {
            let result = try await host.call("session.title", data: ["id": .string(sessionID), "title": .string(title)],
                                             onlyOn: connection, onlyTo: instance)
            try SessionTitle.validateReceipt(result, sessionID: sessionID, title: title)
        } catch RelayError.hostRefused {
            throw BridgeOperationError("The machine refused the rename. Check that this device can rename sessions there.")
        } catch {
            throw BridgeOperationError("Couldn’t confirm the rename. Check the session name before trying again.")
        }
    }
}
