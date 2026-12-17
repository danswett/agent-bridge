import SwiftUI

/// A permission prompt can make the app inactive without suspending any work.
struct MobileConnectionLifecycle {
    enum Action { case none, suspend, resume }
    private var suspended = false

    mutating func transition(to phase: ScenePhase, started: Bool, preview: Bool) -> Action {
        guard started, !preview else {
            suspended = false
            return .none
        }
        switch phase {
        case .background where !suspended:
            suspended = true
            return .suspend
        case .active where suspended:
            suspended = false
            return .resume
        default:
            return .none
        }
    }
}
