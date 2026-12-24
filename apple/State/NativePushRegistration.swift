import Foundation
import Observation

/// Where native push registration stands. Status text is generic and never
/// carries the token, an error domain or a code.
public enum NativePushRegistrationState: CaseIterable, Sendable {
    case off
    case waitingForPermission
    case registering
    case registered
    case notAvailable
    case denied

    public var statusText: String { "" }
}

/// Platform-neutral push registration model (#2443 A6a). The app layer owns the
/// system calls; this owns the state and keeps the token in memory only.
@MainActor @Observable
public final class NativePushRegistration {
    public private(set) var state: NativePushRegistrationState = .off
    public private(set) var token: Data?

    @ObservationIgnored private let register: @MainActor () -> Void
    @ObservationIgnored private let unregister: @MainActor () -> Void

    public init(register: @escaping @MainActor () -> Void, unregister: @escaping @MainActor () -> Void) {
        self.register = register
        self.unregister = unregister
    }

    public func waitForPermission() {}
    public func start() {}
    public func stop() {}
    public func permissionDenied() {}
    public func didRegister(deviceToken: Data) {}
    public func didFailToRegister() {}
}
