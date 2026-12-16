import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import Testing

@Test func relayRetriesPossibleHandshakeTimeoutsTwiceButNeverRetriesRejectedCredentials() {
    var handshake = RelayHandshakeRetries()
    for refusal in [RelayCloseError.authFailed, .proofFailed, .replaced, .removed, .tooLarge, .tooManyDevices] {
        let allowed = handshake.allowsRetry(after: refusal)
        #expect(!allowed)
    }
    let retries = (0 ..< 3).map { _ in handshake.allowsRetry(after: .protocolError) }
    #expect(retries == [true, true, false])
}

@Test func connectionStateSeparatesAccountApprovalFromMachineAvailability() {
    #expect(RelayState.pendingApproval.title == "Approval required")
    #expect(RelayState.roster(known: 0, online: 0).title == "No machines found")
    #expect(RelayState.roster(known: 2, online: 0).title == "Machines offline")
    #expect(RelayState.roster(known: 2, online: 1).status == "Relay connected · 1 machine online")
    #expect(RelayState.retrying("Connection lost.").guidance == "Connection lost.")
}
