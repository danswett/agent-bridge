@testable import AgentBridgeClientState
import Foundation
import Testing

@MainActor
private final class PushCalls {
    var registers = 0
    var unregisters = 0

    func make() -> NativePushRegistration {
        NativePushRegistration(register: { [self] in registers += 1 }, unregister: { [self] in unregisters += 1 })
    }
}

private let deviceToken = Data([0xAB, 0xCD, 0xEF, 0x01, 0x23, 0x45, 0x67, 0x89])

@MainActor @Test func aNewRegistrationStartsOffAndNeverRegistersOnItsOwn() {
    let calls = PushCalls()
    let registration = calls.make()
    #expect(registration.state == .off)
    #expect(registration.token == nil)
    #expect(calls.registers == 0)
    #expect(calls.unregisters == 0)
}

@MainActor @Test func waitingForPermissionDoesNotRegister() {
    let calls = PushCalls()
    let registration = calls.make()
    registration.waitForPermission()
    #expect(registration.state == .waitingForPermission)
    #expect(calls.registers == 0)
}

@MainActor @Test func startRegistersAndKeepsTheTokenInMemory() {
    let calls = PushCalls()
    let registration = calls.make()
    registration.start()
    #expect(registration.state == .registering)
    #expect(calls.registers == 1)
    registration.didRegister(deviceToken: deviceToken)
    #expect(registration.state == .registered)
    #expect(registration.token == deviceToken)
}

@MainActor @Test func aLateTokenAfterStopIsDropped() {
    let calls = PushCalls()
    let registration = calls.make()
    registration.start()
    registration.stop()
    registration.didRegister(deviceToken: deviceToken)
    #expect(registration.state == .off)
    #expect(registration.token == nil)
    #expect(calls.unregisters == 1)
}

@MainActor @Test func aLateFailureAfterRegisteringDoesNotClearTheToken() {
    let calls = PushCalls()
    let registration = calls.make()
    registration.start()
    registration.didRegister(deviceToken: deviceToken)
    registration.didFailToRegister()
    #expect(registration.state == .registered)
    #expect(registration.token == deviceToken)
}

@MainActor @Test func aFailureIsGenericNotAvailable() {
    let calls = PushCalls()
    let registration = calls.make()
    registration.start()
    registration.didFailToRegister()
    #expect(registration.state == .notAvailable)
    #expect(registration.token == nil)
    #expect(registration.state.statusText == "Not available on this device")
}

@MainActor @Test func anEmptyTokenFailsClosed() {
    let calls = PushCalls()
    let registration = calls.make()
    registration.start()
    registration.didRegister(deviceToken: Data())
    #expect(registration.state == .notAvailable)
    #expect(registration.token == nil)
}

@MainActor @Test func aRestartRequestsAFreshTokenAndNeverReusesTheOldOne() {
    let calls = PushCalls()
    let registration = calls.make()
    registration.start()
    registration.didRegister(deviceToken: deviceToken)
    registration.stop()
    registration.start()
    #expect(registration.state == .registering)
    #expect(registration.token == nil)
    #expect(calls.registers == 2)
}

@MainActor @Test func aRevokedPermissionClearsTheTokenAndUnregisters() {
    let calls = PushCalls()
    let registration = calls.make()
    registration.start()
    registration.didRegister(deviceToken: deviceToken)
    registration.permissionDenied()
    #expect(registration.state == .denied)
    #expect(registration.token == nil)
    #expect(calls.unregisters == 1)
    registration.didRegister(deviceToken: deviceToken)
    #expect(registration.token == nil)
}

@MainActor @Test func stoppingWhenNothingWasRequestedDoesNotUnregister() {
    let calls = PushCalls()
    let registration = calls.make()
    registration.stop()
    registration.waitForPermission()
    registration.stop()
    registration.permissionDenied()
    #expect(calls.unregisters == 0)
    #expect(calls.registers == 0)
}

@MainActor @Test func repeatedStartWhileRegisteringAsksOnce() {
    let calls = PushCalls()
    let registration = calls.make()
    registration.start()
    registration.start()
    #expect(calls.registers == 1)
}

@MainActor @Test func noStatusOrDescriptionEverShowsTheToken() {
    let calls = PushCalls()
    let registration = calls.make()
    registration.start()
    registration.didRegister(deviceToken: deviceToken)
    let hex = deviceToken.map { String(format: "%02x", $0) }.joined()
    let texts = [registration.state.statusText, String(describing: registration), String(reflecting: registration)]
        + NativePushRegistrationState.allCases.map(\.statusText)
    for text in texts {
        #expect(!text.lowercased().contains(hex))
        #expect(!text.contains(deviceToken.base64EncodedString()))
    }
    #expect(Set(NativePushRegistrationState.allCases.map(\.statusText)).count == NativePushRegistrationState.allCases.count)
}
