@testable import AgentBridgeClientState
import Foundation
import Testing

@MainActor
private final class WiringCalls {
    var registers = 0
    var unregisters = 0

    func make() -> NativePushRegistration {
        NativePushRegistration(register: { [self] in registers += 1 }, unregister: { [self] in unregisters += 1 })
    }
}

private let wiringToken = Data([0x10, 0x20, 0x30, 0x40])

@MainActor @Test func anEligibleLaunchRequestsAFreshToken() {
    let calls = WiringCalls()
    let registration = calls.make()
    registration.sync(enabled: true, permission: .allowed)
    #expect(registration.state == .registering)
    #expect(calls.registers == 1)
}

@MainActor @Test func anIneligibleLaunchNeverRegisters() {
    for permission in [NativePushPermission.allowed, .denied, .notDetermined] {
        let calls = WiringCalls()
        let registration = calls.make()
        registration.sync(enabled: false, permission: permission)
        #expect(registration.state == .off)
        #expect(calls.registers == 0)
        #expect(calls.unregisters == 0)
    }
}

@MainActor @Test func enablingWithoutAnAnswerWaitsAndNeverRegisters() {
    let calls = WiringCalls()
    let registration = calls.make()
    registration.sync(enabled: true, permission: .notDetermined)
    #expect(registration.state == .waitingForPermission)
    #expect(calls.registers == 0)
}

@MainActor @Test func enablingWithPermissionDeniedFailsClosed() {
    let calls = WiringCalls()
    let registration = calls.make()
    registration.sync(enabled: true, permission: .denied)
    #expect(registration.state == .denied)
    #expect(registration.token == nil)
    #expect(calls.registers == 0)
}

@MainActor @Test func aRepeatedRefreshWhileRegisteredDoesNotAskAgain() {
    let calls = WiringCalls()
    let registration = calls.make()
    registration.sync(enabled: true, permission: .allowed)
    registration.didRegister(deviceToken: wiringToken)
    registration.sync(enabled: true, permission: .allowed)
    #expect(registration.state == .registered)
    #expect(registration.token == wiringToken)
    #expect(calls.registers == 1)
}

@MainActor @Test func disablingUnregistersAndClearsTheToken() {
    let calls = WiringCalls()
    let registration = calls.make()
    registration.sync(enabled: true, permission: .allowed)
    registration.didRegister(deviceToken: wiringToken)
    registration.sync(enabled: false, permission: .allowed)
    #expect(registration.state == .off)
    #expect(registration.token == nil)
    #expect(calls.unregisters == 1)
}

@MainActor @Test func aRefreshAfterRevokeReturnsToOff() {
    let calls = WiringCalls()
    let registration = calls.make()
    registration.sync(enabled: true, permission: .allowed)
    registration.didRegister(deviceToken: wiringToken)
    registration.sync(enabled: false, permission: .denied)
    #expect(registration.state == .off)
    #expect(registration.token == nil)
    #expect(calls.unregisters == 1)
}

@MainActor @Test func aNewInstanceNeverRestoresAToken() {
    let calls = WiringCalls()
    let first = calls.make()
    first.sync(enabled: true, permission: .allowed)
    first.didRegister(deviceToken: wiringToken)
    let second = calls.make()
    #expect(second.state == .off)
    #expect(second.token == nil)
    #expect(calls.registers == 1)
}
