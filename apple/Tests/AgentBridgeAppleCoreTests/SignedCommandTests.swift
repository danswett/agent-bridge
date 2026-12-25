@testable import AgentBridgeAppleCore
import CryptoKit
import Foundation
import Testing

private func commandHex(_ string: String) -> Data {
    Data(stride(from: 0, to: string.count, by: 2).map { offset in
        let start = string.index(string.startIndex, offsetBy: offset)
        return UInt8(string[start ..< string.index(start, offsetBy: 2)], radix: 16)!
    })
}

/// docs/protocol/vectors/signed-command.json, read from the file: a key, or a "valid" case by name and field path.
private func commandVector(_ path: [String]) -> Any? {
    var url = URL(fileURLWithPath: #filePath)
    for _ in 0 ..< 4 {
        url.deleteLastPathComponent()
    }
    let data = (try? Data(contentsOf: url.appendingPathComponent("docs/protocol/vectors/signed-command.json"))) ?? Data()
    var node = try? JSONSerialization.jsonObject(with: data)
    for step in path {
        if let rows = node as? [[String: Any]] {
            node = rows.first { (row: [String: Any]) -> Bool in row["name"] as? String == step }
        } else {
            node = (node as? [String: Any])?[step]
        }
    }
    return node
}

private func commandText(_ path: String...) -> String {
    commandVector(path) as? String ?? ""
}

// Public, fixed interoperability fixtures shared with SignedCommandTests.cs and the PWA.
private let commandPhoneKey = commandHex(commandText("keys", "signer", "d"))
private let commandMachineKey = commandHex(commandText("keys", "machine", "d"))
private let commandRequest = UUID(uuidString: commandText("valid", "a-transfer", "body", "request")) ?? UUID()
private let commandNow = Date(timeIntervalSince1970: (commandVector(["valid", "a-transfer", "body", "issuedAt"]) as? Double) ?? 0)

@Test func signedTransferMatchesTheHostAndPWAByteForByte() throws {
    let machine = try P256.KeyAgreement.PrivateKey(rawRepresentation: commandMachineKey)
    let phone = try P256.KeyAgreement.PrivateKey(rawRepresentation: commandPhoneKey)
    let command = try BridgeSignedCommand.sign(action: .transfer, targetMachinePublicKey: machine.publicKey.x963Representation,
                                               targetSession: commandText("valid", "a-transfer", "body", "target", "session"), to: commandText("valid", "a-transfer", "body", "to"), signerPrivateKey: commandPhoneKey, requestID: commandRequest, now: commandNow)
    #expect(command.mac == commandText("valid", "a-transfer", "command", "mac"))
    let body = try #require(BridgeBase64URL.decode(command.body))
    let key = try BridgeSignedCommand.deriveKey(privateKey: commandMachineKey, peerPublicKey: phone.publicKey.x963Representation,
                                                signerID: BridgeSignedCommand.deviceID(phone.publicKey.x963Representation), machineID: BridgeSignedCommand.deviceID(machine.publicKey.x963Representation))
    #expect(try HMAC<SHA256>.isValidAuthenticationCode(#require(BridgeBase64URL.decode(command.mac)), authenticating: body, using: key))
    #expect(try !HMAC<SHA256>.isValidAuthenticationCode(#require(BridgeBase64URL.decode(command.mac)), authenticating: body + Data([32]), using: key))
    #expect(command.expiresAt.timeIntervalSince(commandNow) == 300)
}

@Test func folderTrustSignatureBindsTheChoiceAndDisplayedQuestion() throws {
    let machine = try P256.KeyAgreement.PrivateKey(rawRepresentation: commandMachineKey).publicKey.x963Representation
    let question = try #require(BridgeTrustQuestion(json: .object(["id": .string(commandText("valid", "a-folder-trust-answer", "body", "target", "session")), "folder": .string("/workspace/bridge"), "warning": .string("Trust this folder?"), "answerable": .bool(true)])))
    let trust = try question.answer(choice: .trust, currentQuestionID: question.id, machinePublicKey: machine, signerPrivateKey: commandPhoneKey,
                                    capabilities: ["launch.trust"], isLocal: false, requestID: commandRequest, now: commandNow)
    #expect(trust.data["command"]?["mac"]?.string == commandText("valid", "a-folder-trust-answer", "command", "mac"))
    let quit = try question.answer(choice: .quit, currentQuestionID: question.id, machinePublicKey: machine, signerPrivateKey: commandPhoneKey,
                                   capabilities: ["launch.trust"], isLocal: false, requestID: commandRequest, now: commandNow)
    #expect(quit.data["command"]?["mac"] != trust.data["command"]?["mac"])
    #expect(throws: BridgeOperationError.self) { try question.answer(choice: .trust, currentQuestionID: "changed", machinePublicKey: machine, signerPrivateKey: commandPhoneKey, capabilities: ["launch.trust"], isLocal: false) }
    #expect(throws: BridgeOperationError.self) { try question.answer(choice: .trust, currentQuestionID: question.id, machinePublicKey: machine, signerPrivateKey: commandPhoneKey, capabilities: ["launch.trust"], isLocal: true) }
    #expect(BridgeTrustResult(json: .object(["outcome": .string("future")])).outcome == .unconfirmed)
}

@Test func signedCommandsRejectMismatchedKeysAndInvalidDestinations() throws {
    let machine = try P256.KeyAgreement.PrivateKey(rawRepresentation: commandMachineKey).publicKey.x963Representation
    #expect(throws: BridgeOperationError.self) { try BridgeSignedCommand.deriveKey(privateKey: commandPhoneKey, peerPublicKey: machine, signerID: String(repeating: "a", count: 32), machineID: BridgeSignedCommand.deviceID(machine)) }
    #expect(throws: BridgeOperationError.self) { try BridgeSignedCommand.sign(action: .transfer, targetMachinePublicKey: machine, targetSession: "s", to: "bad", signerPrivateKey: commandPhoneKey) }
    #expect(throws: BridgeOperationError.self) { try BridgeSignedCommand.sign(action: .trust, targetMachinePublicKey: machine, targetSession: "q", to: String(repeating: "b", count: 32), signerPrivateKey: commandPhoneKey) }
    #expect(BridgeBase64URL.decode("AB") == nil)
    #expect(BridgeBase64URL.decode("AA=") == nil)
}

@Test func transferredLaunchBindsTheSourceAndTargetWithoutRequiringANewPrompt() throws {
    let sourceKey = try P256.KeyAgreement.PrivateKey(rawRepresentation: commandMachineKey).publicKey.x963Representation
    let session = try #require(BridgeResumableSession(json: .object(["id": .string("source-session"), "agent": .string("codex"), "launcher": .string("codex")])))
    let options = BridgeLaunchOptions(json: .object(["agents": .array([.object(["id": .string("codex"), "kind": .string("codex"), "needsPrompt": .bool(true)])]), "workspaces": .array([.object(["label": .string("Bridge"), "path": .string("/workspace/bridge")])])]))
    var draft = BridgeLaunchDraft()
    draft.agent = "codex"
    draft.workspace = "Bridge"
    let operation = try BridgeTransfer.launch(draft: draft, sourceSession: session, sourcePublicKey: sourceKey, targetMachineID: "00112233445566778899aabbccddeeff", signerPrivateKey: commandPhoneKey,
                                              options: options, capabilities: ["sessions.launch", "sessions.transfer"], sourceCapabilities: ["sessions.transfer.serve"], isLocal: false, requestID: commandRequest, now: commandNow)
    #expect(operation.data["prompt"] == nil)
    let encodedBody = try #require(operation.data["transfer"]?["command"]?["body"]?.string)
    let bodyBytes = try #require(BridgeBase64URL.decode(encodedBody))
    let body = try JSONDecoder().decode(JSONValue.self, from: bodyBytes)
    #expect(body["target"]?["machine"]?.string == BridgeSignedCommand.deviceID(sourceKey))
    #expect(body["target"]?["session"]?.string == "source-session")
    #expect(body["to"]?.string == "00112233445566778899aabbccddeeff")
    #expect(body["request"] == operation.data["request"])
    draft.workspace = nil
    #expect(throws: BridgeOperationError.self) { try BridgeTransfer.launch(draft: draft, sourceSession: session, sourcePublicKey: sourceKey, targetMachineID: "00112233445566778899aabbccddeeff", signerPrivateKey: commandPhoneKey, options: options, capabilities: ["sessions.launch", "sessions.transfer"], sourceCapabilities: ["sessions.transfer.serve"], isLocal: false) }
}
