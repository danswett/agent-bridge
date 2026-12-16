import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import Testing

private func launchResponse(_ mode: JSONValue?, workspace: String, root: String = "/project") -> JSONValue {
    var defaults: [String: JSONValue] = ["agent": .string("codex"), "workspace": .string(workspace)]
    defaults["permissions"] = mode
    return .object([
        "defaults": .object(defaults),
        "agents": .array([.object(["id": .string("codex"), "kind": .string("codex")])]),
        "workspaces": .array([.object(["label": .string(workspace), "path": .string(root)])]),
        "trust": .array([.object([
            "id": .string("q"), "agent": .string("codex"), "kind": .string("codex"),
            "folder": .string("/project/docs"), "root": .string(root), "warning": .string("Trust this folder?"),
            "answerable": .bool(true),
        ])]),
    ])
}

@Test func relayLaunchOffersNeverSubstituteValidLocalSettingsForAnUnreadableRelayResponse() throws {
    let local = launchResponse(.string("ask"), workspace: "Local")
    var offers = try #require(LaunchOffers(response: local))
    let connection = UUID()
    for mode in [nil, JSONValue.null, .number(1), .string("future")] {
        let invalid = launchResponse(mode, workspace: "Relay", root: "/changed")
        #expect(LaunchOffers(response: invalid) == nil)
        offers.receiveRelay(invalid, on: connection)
        #expect(offers.transfer == nil)
        #expect(offers.transferOptions(on: connection) == nil)
        #expect(offers.direct.workspaces.map(\.label) == ["Local"])
        #expect(offers.trustQuestions.first?.root == "/project")
    }
}

@Test func relayLaunchOffersUseOnlyTheTransferDestinationsCurrentConnectionAndChoices() throws {
    let local = launchResponse(.string("ask"), workspace: "Local")
    let remote = launchResponse(.string("allowAll"), workspace: "Relay")
    var offers = try #require(LaunchOffers(response: local))
    let connection = UUID()
    offers.receiveRelay(remote, on: connection)
    let target = try #require(offers.transferOptions(on: connection))
    #expect(target.defaults?["permissions"] == .string("allowAll"))
    #expect(target.workspaces.map(\.label) == ["Relay"])
    #expect(offers.direct.workspaces.map(\.label) == ["Local"])
    #expect(offers.transferOptions(on: UUID()) == nil)

    var draft = BridgeLaunchDraft()
    draft.workspace = "Local"
    #expect(throws: BridgeOperationError.self) { try draft.operation(options: target, capabilities: ["sessions.launch"]) }
    draft.workspace = "Relay"
    #expect(try draft.operation(options: target, capabilities: ["sessions.launch"]).data["workspace"] == .string("Relay"))
    offers.receiveRelay(launchResponse(.bool(false), workspace: "Relay"), on: connection)
    #expect(offers.transferOptions(on: connection) == nil)
}

@Test func relayLaunchOffersRejectAnUnchangedTrustQuestionInsideMalformedRefreshedOptions() throws {
    let valid = launchResponse(.string("ask"), workspace: "A")
    let question = try #require(LaunchOffers(response: valid)?.trustQuestions.first)
    #expect(LaunchOffers.refreshedTrust(question, in: valid) == question)
    for mode in [nil, JSONValue.null, .bool(true)] {
        let unreadable = launchResponse(mode, workspace: "A")
        #expect(LaunchOffers.refreshedTrust(question, in: unreadable) == nil)
    }
    let changed = launchResponse(.string("ask"), workspace: "A", root: "/changed")
    #expect(LaunchOffers.refreshedTrust(question, in: changed) == nil)
}
