import AgentBridgeAppleCore
import SwiftUI

/// GitHub opens outside the app. Keep a successful response in memory while
/// the device may be locked, then hand it to exactly one foreground transition.
struct DeferredRelaySignIn {
    private(set) var suspended = false
    var pending: (RelayAccount, String)?

    mutating func transition(to phase: ScenePhase) -> (RelayAccount, String)? {
        if phase == .background { suspended = true }
        guard phase == .active else { return nil }
        suspended = false
        defer { pending = nil }
        return pending
    }
}
