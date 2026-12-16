import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import Testing

@Test func aDeferredSignInWaitsForTheForegroundAndCompletesOnlyOnce() {
    var flow = DeferredRelaySignIn()
    let account = RelayAccount(token: UUID().uuidString, accountId: "one", login: "fixture")
    _ = flow.transition(to: .background)
    flow.pending = (account, "https://one.example")
    #expect(flow.transition(to: .inactive) == nil)
    #expect(flow.suspended)
    let completed = flow.transition(to: .active)
    #expect(!flow.suspended)
    #expect(completed?.0.accountId == account.accountId)
    #expect(completed?.1 == "https://one.example")
    #expect(flow.transition(to: .active) == nil)
}

@Test func cancelledSignInCannotCompleteWhenTheAppReopens() {
    var flow = DeferredRelaySignIn()
    _ = flow.transition(to: .background)
    flow.pending = (RelayAccount(token: UUID().uuidString, accountId: "one", login: "fixture"), "https://one.example")
    flow.pending = nil
    #expect(flow.transition(to: .active) == nil)
    #expect(!flow.suspended)
}
