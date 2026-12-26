@testable import AgentBridgeAppleCore
import CryptoKit
import Foundation
import Testing

// #865: Clear and send (#804). A reply refused for a full Copilot box shows the box (`input`); a person may
// confirm clearing exactly that box, signed as session.reply:clear on the same signer as #832, and sent again.

private func clearHex(_ string: String) -> Data {
    Data(stride(from: 0, to: string.count, by: 2).map { offset in
        let start = string.index(string.startIndex, offsetBy: offset)
        return UInt8(string[start ..< string.index(start, offsetBy: 2)], radix: 16)!
    })
}

// The fixed keys of docs/protocol/vectors/signed-command.json.
private let clearPhoneKey = clearHex("905900d4260fa339e62fdd5e34ca9db632ff099271432b0b957d44c389d4576e")
private let clearMachineKey = clearHex("5f659de036a5d83c281f6c80a44633fc4cae31a37a140c73c21bff1d917b3597")
private let clearRequest = UUID(uuidString: "7d0f3a2e-1c4b-4d5e-8f60-112233445566")!
private let clearNow = Date(timeIntervalSince1970: 1_793_300_000)
private let boxText = #"rm \u202E x"#
private let caps: Set = ["sessions.reply", "sessions.replyClear"]

private func refused(text: String = boxText, marks: [[Double]] = [[3, 6]], truncated: Bool = false, mode: String = "text",
                     digest: String? = nil, clearable: Bool = true) -> JSONValue
{
    .object(["outcome": .string("refused"), "reason": .string("The input box holds words."), "input": .object([
        "text": .string(text), "marks": .array(marks.map { .array($0.map(JSONValue.number)) }), "truncated": .bool(truncated),
        "mode": .string(mode), "digest": .string(digest ?? BridgeEscaped.digest(text)), "clearable": .bool(clearable),
    ])])
}

private func clearAndSend(_ box: BridgeReplyBox, capabilities: Set<String> = caps) throws -> BridgeOperation {
    let machine = try P256.KeyAgreement.PrivateKey(rawRepresentation: clearMachineKey).publicKey.x963Representation
    return try box.clearAndSend(sessionID: "s1", text: "go on", capabilities: capabilities, machinePublicKey: machine,
                                signerPrivateKey: clearPhoneKey, requestID: clearRequest, now: clearNow)
}

@Test func aRefusedReplysBoxIsReadAsTheHostSentIt() throws {
    let box = try #require(BridgeReplyBox.input(refused()))
    #expect(box.text == boxText && box.marks == [BridgeEscaped.Mark(start: 3, length: 6)] && !box.truncated && box.clearable)
    // Shown either way, but never offered for clearing when anything about it is not as the host writes it.
    #expect(BridgeReplyBox.input(refused(marks: [[2, 6]]))?.clearable == false)
    #expect(BridgeReplyBox.input(refused(mode: "shell"))?.clearable == false)
    #expect(BridgeReplyBox.input(refused(digest: "XYZ"))?.clearable == false)
    #expect(BridgeReplyBox.input(refused(clearable: false))?.clearable == false)
    #expect(BridgeReplyBox.input(.object(["outcome": .string("refused")])) == nil)
    #expect(BridgeReplyBox.input(.object(["input": .object(["marks": .array([])])])) == nil)
    let marks: JSONValue = .array([.array([.number(3), .number(6)])])
    let reply: JSONValue = .object(["cleared": .object(["text": .string(boxText), "marks": marks, "truncated": .bool(false)])])
    let cleared = try #require(BridgeReplyBox.cleared(reply))
    #expect(cleared.text == boxText && cleared.marks.count == 1 && !cleared.clearable)
}

@Test func clearAndSendSignsTheBoxItShowsOnTheSameRequestAsTheReply() throws {
    let operation = try clearAndSend(#require(BridgeReplyBox.input(refused())))
    #expect(operation.op == "session.reply" && operation.requestID == clearRequest)
    #expect(operation.data["request"]?.string == clearRequest.uuidString.lowercased() && operation.data["text"]?.string == "go on")
    #expect(operation.data["attachments"] == nil)
    let clear = try #require(operation.data["clear"])
    let encoded = try #require(clear["body"]?.string)
    let bytes = try #require(BridgeBase64URL.decode(encoded))
    let body = try JSONDecoder().decode(JSONValue.self, from: bytes)
    #expect(body["action"]?.string == "session.reply:clear")
    #expect(body["request"]?.string == clearRequest.uuidString.lowercased())
    #expect(body["target"]?["session"]?.string == "s1" && body["target"]?["shown"]?.string == BridgeEscaped.digest(boxText))
    #expect(body["target"]?["question"] == nil)
    // The machine verifies it with its own half of the key agreement.
    let machine = try P256.KeyAgreement.PrivateKey(rawRepresentation: clearMachineKey)
    let phone = try P256.KeyAgreement.PrivateKey(rawRepresentation: clearPhoneKey).publicKey.x963Representation
    let key = try BridgeSignedCommand.deriveKey(privateKey: clearMachineKey, peerPublicKey: phone, signerID: BridgeSignedCommand.deviceID(phone),
                                                machineID: BridgeSignedCommand.deviceID(machine.publicKey.x963Representation))
    #expect(BridgeBase64URL.encode(Data(HMAC<SHA256>.authenticationCode(for: bytes, using: key))) == clear["mac"]?.string)
}

@Test func aDigestMismatchRefusesToSign() {
    // The box shown must be the box named: a digest that is not the shown text's is never signed.
    #expect(throws: BridgeOperationError.self) {
        try clearAndSend(#require(BridgeReplyBox.input(refused(digest: BridgeEscaped.digest("something else")))))
    }
    #expect(throws: BridgeOperationError.self) { try clearAndSend(#require(BridgeReplyBox.input(refused(truncated: true)))) }
    #expect(throws: BridgeOperationError.self) { try clearAndSend(#require(BridgeReplyBox.input(refused(clearable: false)))) }
    #expect(throws: BridgeOperationError.self) {
        try clearAndSend(#require(BridgeReplyBox.input(refused())), capabilities: ["sessions.reply"])
    }
}

@Test func onlyAClearNamesShownWithoutAQuestion() throws {
    let machine = try P256.KeyAgreement.PrivateKey(rawRepresentation: clearMachineKey).publicKey.x963Representation
    let to = BridgeSignedCommand.deviceID(machine)
    #expect(throws: BridgeOperationError.self) {
        try BridgeSignedCommand.sign(action: .replyClear, targetMachinePublicKey: machine, targetSession: "s1", to: to, signerPrivateKey: clearPhoneKey)
    }
    #expect(throws: BridgeOperationError.self) {
        try BridgeSignedCommand.sign(action: .replyClear, targetMachinePublicKey: machine, targetSession: "s1", to: to, signerPrivateKey: clearPhoneKey,
                                     question: "q", shown: BridgeEscaped.digest(boxText))
    }
    #expect(throws: BridgeOperationError.self) {
        try BridgeSignedCommand.sign(action: .trust, targetMachinePublicKey: machine, targetSession: "s1", to: to, signerPrivateKey: clearPhoneKey,
                                     shown: BridgeEscaped.digest(boxText))
    }
    // A clear goes only with words: never on the attachments path, and only on its own signed request.
    let command = try BridgeSignedCommand.sign(action: .replyClear, targetMachinePublicKey: machine, targetSession: "s1", to: to,
                                               signerPrivateKey: clearPhoneKey, requestID: clearRequest, shown: BridgeEscaped.digest(boxText))
    #expect(throws: BridgeOperationError.self) {
        try BridgeSessionOperations.reply(sessionID: "s1", text: "go on", attachments: [UUID()], hasQuestion: false,
                                          capabilities: caps.union(["sessions.attach"]), requestID: clearRequest, clear: command)
    }
    #expect(throws: BridgeOperationError.self) {
        try BridgeSessionOperations.reply(sessionID: "s1", text: "go on", hasQuestion: false, capabilities: caps, requestID: UUID(), clear: command)
    }
}

@Test func aClearIsRetriedOnlyInsideItsSignature() throws {
    let operation = try clearAndSend(#require(BridgeReplyBox.input(refused())))
    let encoded = try #require(operation.data["clear"]?["body"]?.string)
    let decoded = try #require(BridgeBase64URL.decode(encoded))
    let body = try JSONDecoder().decode(JSONValue.self, from: decoded)
    let expiresAt = try #require(body["expiresAt"]?.number)
    let issuedAt = try #require(body["issuedAt"]?.number)
    let signed = expiresAt - issuedAt
    let limit = BridgeMutationRetry.limit(op: operation.op, data: operation.data)
    #expect(limit < .seconds(signed) && limit <= .seconds(4 * 60))
    #expect(BridgeMutationRetry.limit(op: "session.reply", data: ["text": .string("go on")]) == .seconds(9 * 60))
    #expect(BridgeMutationRetry.limit(op: "launch.trust.answer", data: [:]) == .seconds(4 * 60))
    #expect(BridgeMutationRetry.limit(op: "session.reply", data: ["transfer": .string("t")]) == .seconds(20 * 60))
}

@Test func aRefusedRetryOfAClearStaysUncertain() throws {
    let operation = try clearAndSend(#require(BridgeReplyBox.input(refused())))
    let refusal: JSONValue = .object(["outcome": .string("refused")])
    #expect(!BridgeMutationRetry.settles(op: operation.op, data: operation.data, result: refusal, isRetry: true))
    #expect(BridgeMutationRetry.settles(op: operation.op, data: operation.data, result: refusal, isRetry: false))
    #expect(BridgeMutationRetry.settles(op: operation.op, data: operation.data, result: .object(["outcome": .string("delivered")]), isRetry: true))
    #expect(BridgeMutationRetry.settles(op: "session.reply", data: ["text": .string("go on")], result: refusal, isRetry: true))
}

/// A replayed receipt that says what the clear deleted is the host's own record, so it settles and the deleted text is shown.
@Test func aRefusedRetryThatSaysWhatWasClearedSettles() throws {
    let operation = try clearAndSend(#require(BridgeReplyBox.input(refused())))
    let receipt: JSONValue = .object(["outcome": .string("refused"), "cleared": .object(["text": .string(boxText)])])
    #expect(BridgeMutationRetry.settles(op: operation.op, data: operation.data, result: receipt, isRetry: true))
    #expect(BridgeReplyBox.cleared(receipt)?.text == boxText)
    let unreadable: JSONValue = .object(["outcome": .string("refused"), "cleared": .object(["marks": .array([])])])
    #expect(!BridgeMutationRetry.settles(op: operation.op, data: operation.data, result: unreadable, isRetry: true))
}
