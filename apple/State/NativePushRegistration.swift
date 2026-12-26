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

    public var statusText: String {
        switch self {
        case .off: "Off"
        case .waitingForPermission: "Waiting for permission"
        case .registering: "Registering"
        case .registered: "Registered"
        case .notAvailable: "Not available on this device"
        case .denied: "Not allowed in Settings"
        }
    }
}

/// The notification permission as the push model sees it.
public enum NativePushPermission: Sendable {
    case allowed
    case denied
    case notDetermined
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

    /// Enabled, but permission is not yet granted: never registers.
    public func waitForPermission() {
        end(as: .waitingForPermission)
    }

    /// Enabled with permission: ask the system for a fresh token, never reusing an old one.
    public func start() {
        guard state != .registering, state != .registered else { return }
        token = nil
        state = .registering
        register()
    }

    /// Applies the user's toggle and the system permission (#2443 A6b). Runs on
    /// launch, on every toggle change and on every authorization refresh.
    public func sync(enabled: Bool, permission: NativePushPermission) {
        guard enabled else {
            stop()
            return
        }
        switch permission {
        case .allowed: start()
        case .denied: permissionDenied()
        case .notDetermined: waitForPermission()
        }
    }

    public func stop() {
        end(as: .off)
    }

    public func permissionDenied() {
        end(as: .denied)
    }

    /// Callbacks only count while a request is outstanding, so late ones are dropped.
    public func didRegister(deviceToken: Data) {
        guard state == .registering else { return }
        guard !deviceToken.isEmpty else {
            state = .notAvailable
            return
        }
        token = deviceToken
        state = .registered
    }

    public func didFailToRegister() {
        guard state == .registering else { return }
        state = .notAvailable
    }

    private func end(as next: NativePushRegistrationState) {
        let requested = state == .registering || state == .registered
        token = nil
        state = next
        if requested {
            unregister()
        }
    }
}
