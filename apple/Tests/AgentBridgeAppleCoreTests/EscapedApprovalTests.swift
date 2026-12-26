@testable import AgentBridgeAppleCore
import CryptoKit
import Foundation
import Testing

// #832: an approval the host escaped anything in (v1-sessions.md, "Escaped approvals") is approved
// only through the confirm sheet, with a signed session.approve:escaped; Deny goes as for any approval.

private func escapedHex(_ string: String) -> Data {
    Data(stride(from: 0, to: string.count, by: 2).map { offset in
        let start = string.index(string.startIndex, offsetBy: offset)
        return UInt8(string[start ..< string.index(start, offsetBy: 2)], radix: 16)!
    })
}

// The fixed keys of docs/protocol/vectors/signed-command.json.
private let escapedPhoneKey = escapedHex("905900d4260fa339e62fdd5e34ca9db632ff099271432b0b957d44c389d4576e")
private let escapedMachineKey = escapedHex("5f659de036a5d83c281f6c80a44633fc4cae31a37a140c73c21bff1d917b3597")
private let escapedRequest = UUID(uuidString: "7d0f3a2e-1c4b-4d5e-8f60-112233445566")!
private let escapedNow = Date(timeIntervalSince1970: 1_793_300_000)
private let shownDigest = "d16e586cad58a29cee250db84afe2175b277ac9f065e698859310d74ef598de7"

private func escapedQuestion(_ escaped: String, kind: String = "approval") throws -> BridgeQuestion {
    let source = #"{"id":"req-42#9b1c","kind":""# + kind + #"","message":"Allow shell?\n\nrm \\u202E -rf\\u200B x","escaped":"# + escaped
        + #","fields":[{"name":"decision","type":"choice","required":true,"options":[{"value":"approve","label":"Approve once"},{"value":"deny","label":"Deny"}]}]}"#
    return try #require(BridgeQuestion(json: JSONDecoder().decode(JSONValue.self, from: Data(source.utf8))))
}

private let confirmable = #"{"shown":"\#(shownDigest)","marks":[[17,6],[27,6]],"approve":"confirm"}"#

@Test func anEscapedApprovalConfirmationMatchesTheSharedVectorByteForByte() throws {
    let machine = try P256.KeyAgreement.PrivateKey(rawRepresentation: escapedMachineKey).publicKey.x963Representation
    let command = try BridgeSignedCommand.sign(action: .approveEscaped, targetMachinePublicKey: machine, targetSession: "0f3c4d5e-6a7b-4c8d-9e0f-a1b2c3d4e5f6",
                                               to: BridgeSignedCommand.deviceID(machine), signerPrivateKey: escapedPhoneKey, requestID: escapedRequest, now: escapedNow,
                                               question: "req-42#9b1c", shown: "ec302ba27c10097e70ea452e0f58956cff167d6f8b7079ddbbbce789595d1923")
    #expect(command.body == "eyJ2IjoxLCJhY3Rpb24iOiJzZXNzaW9uLmFwcHJvdmU6ZXNjYXBlZCIsInJlcXVlc3QiOiI3ZDBmM2EyZS0xYzRiLTRkNWUtOGY2MC0xMTIyMzM0NDU1NjYiLCJwcmluY2lwYWwiOnsia2luZCI6InVzZXIiLCJkZXZpY2UiOiI4ZjY1NDkwMzVjMDVhYmMwZDgzZDgzYmUwZWI5YmNlNiJ9LCJ0YXJnZXQiOnsibWFjaGluZSI6IjMxMDMxZWRmM2I2MDg1ZDAxZDFjNGJhM2IzNGMxMjc0Iiwic2Vzc2lvbiI6IjBmM2M0ZDVlLTZhN2ItNGM4ZC05ZTBmLWExYjJjM2Q0ZTVmNiIsInF1ZXN0aW9uIjoicmVxLTQyIzliMWMiLCJzaG93biI6ImVjMzAyYmEyN2MxMDA5N2U3MGVhNDUyZTBmNTg5NTZjZmYxNjdkNmY4YjcwNzlkZGJiYmNlNzg5NTk1ZDE5MjMifSwidG8iOiIzMTAzMWVkZjNiNjA4NWQwMWQxYzRiYTNiMzRjMTI3NCIsImlzc3VlZEF0IjoxNzkzMzAwMDAwLCJleHBpcmVzQXQiOjE3OTMzMDAzMDB9")
    #expect(command.mac == "sYGDrFXpM-GeTaua26Rz1qZGCEYxRkDL9scaBxC-PU4")
    // A confirmation names its question and what was read; nothing else carries them.
    #expect(throws: BridgeOperationError.self) {
        try BridgeSignedCommand.sign(action: .approveEscaped, targetMachinePublicKey: machine, targetSession: "s", to: BridgeSignedCommand.deviceID(machine),
                                     signerPrivateKey: escapedPhoneKey, question: "req-42#9b1c", shown: nil)
    }
    #expect(throws: BridgeOperationError.self) {
        try BridgeSignedCommand.sign(action: .trust, targetMachinePublicKey: machine, targetSession: "s", to: BridgeSignedCommand.deviceID(machine),
                                     signerPrivateKey: escapedPhoneKey, question: "q", shown: shownDigest)
    }
}

@Test func escapedTextIsReadAsTheHostSentItAndAnythingElseHoldsApproveAtTheMachine() throws {
    let question = try escapedQuestion(confirmable)
    #expect(question.escaped?.marks == [BridgeEscaped.Mark(start: 17, length: 6), BridgeEscaped.Mark(start: 27, length: 6)])
    #expect(question.escapedApprove(capabilities: ["sessions.approveEscaped"]) == .confirm)
    #expect(question.escapedApprove(capabilities: []) == .device)
    #expect(try escapedQuestion(#"{"shown":"\#(shownDigest)","marks":[[17,6]],"approve":"tooMany"}"#).escapedApprove(capabilities: ["sessions.approveEscaped"]) == .many)
    #expect(try escapedQuestion(#"{"shown":"\#(shownDigest)","marks":[[17,6]],"approve":"machine"}"#).escapedApprove(capabilities: ["sessions.approveEscaped"]) == .machine)
    let malformed = [
        #""yes""#,
        #"{"shown":"ABC","marks":[[17,6]],"approve":"confirm"}"#,
        #"{"shown":"\#(shownDigest)","marks":[[17,6]],"approve":"always"}"#,
        #"{"shown":"\#(shownDigest)","marks":[[17,6.5]],"approve":"confirm"}"#,
        #"{"shown":"\#(shownDigest)","marks":[[17,10]],"approve":"confirm"}"#, // the escape and " -rf"
        #"{"shown":"\#(shownDigest)","marks":[[27,6],[17,6]],"approve":"confirm"}"#,
        #"{"shown":"\#(shownDigest)","marks":[[17,6],[20,6]],"approve":"confirm"}"#,
        #"{"shown":"\#(shownDigest)","marks":[[30,6]],"approve":"confirm"}"#,
        #"{"shown":"\#(shownDigest)","marks":[[0,5]],"approve":"confirm"}"#,
    ]
    for escaped in malformed {
        let held = try escapedQuestion(escaped)
        #expect(held.escapedApprove(capabilities: ["sessions.approveEscaped"]) == .machine, "\(escaped)")
        #expect(held.escaped?.marks.isEmpty == true)
    }
    #expect(try escapedQuestion(confirmable, kind: "form").escaped == nil)
}

@Test func theWarningSaysOnlyWhatTheMarksStandFor() throws {
    #expect(try escapedQuestion(confirmable).escapedWarnings == [
        #"Boxed codes like \u000D are characters that run but aren't drawn."#,
        #"Boxed codes like \u202E and right-to-left letters can reorder what you see."#,
        "Approving runs everything below, boxed characters included.",
    ])
    #expect(try escapedQuestion(#"{"shown":"\#(shownDigest)","marks":[[27,6]],"approve":"confirm"}"#).escapedWarnings == [
        #"Boxed codes like \u000D are characters that run but aren't drawn."#,
        "Approving runs everything below, boxed characters included.",
    ])
    #expect(BridgeEscaped.digest("Allow shell?\n\nrm \\u202E -rf\\u200B x") == shownDigest)
    // A combining mark the host escaped for want of a visible base (a space before it) is hidden too.
    let mark = #"{"id":"q","kind":"approval","message":"rm \\u0307 x","escaped":{"shown":""# + shownDigest
        + #"","marks":[[3,6]],"approve":"confirm"},"fields":[]}"#
    #expect(try #require(BridgeQuestion(json: JSONDecoder().decode(JSONValue.self, from: Data(mark.utf8)))).escapedWarnings == [
        #"Boxed codes like \u000D are characters that run but aren't drawn."#,
        "Approving runs everything below, boxed characters included.",
    ])
}

@Test func approveGoesOnlyAsASignedConfirmationOfWhatWasReadAndDenyGoesAsAlways() throws {
    let machine = try P256.KeyAgreement.PrivateKey(rawRepresentation: escapedMachineKey).publicKey.x963Representation
    let question = try escapedQuestion(confirmable)
    let caps: Set = ["sessions.answer", "sessions.approve", "sessions.approveEscaped"]
    #expect(throws: BridgeOperationError.self) {
        try question.answer(sessionID: "s1", currentQuestionID: question.id, values: ["decision": .string("approve")], capabilities: caps, sessionAgent: "copilot")
    }
    let deny = try question.answer(sessionID: "s1", currentQuestionID: question.id, values: ["decision": .string("deny")], capabilities: caps, sessionAgent: "copilot")
    #expect(deny.data["confirm"] == nil)

    let approve = try question.confirmApproval(sessionID: "s1", current: question, currentQuestionID: question.id, capabilities: caps, sessionAgent: "copilot",
                                               machinePublicKey: machine, signerPrivateKey: escapedPhoneKey, requestID: escapedRequest, now: escapedNow)
    #expect(approve.op == "session.answer")
    #expect(approve.data["fields"] == .object(["decision": .string("approve")]))
    #expect(approve.data["request"]?.string == escapedRequest.uuidString.lowercased())
    let encoded = try #require(approve.data["confirm"]?["body"]?.string)
    let body = try #require(BridgeBase64URL.decode(encoded))
    let signed = try JSONDecoder().decode(JSONValue.self, from: body)
    #expect(signed["action"]?.string == "session.approve:escaped")
    #expect(signed["request"]?.string == escapedRequest.uuidString.lowercased())
    #expect(signed["target"]?["session"]?.string == "s1")
    #expect(signed["target"]?["question"]?.string == "req-42#9b1c")
    #expect(signed["target"]?["shown"]?.string == shownDigest)

    // Not this device's to approve, or text other than what the host hashed: nothing is signed.
    #expect(throws: BridgeOperationError.self) {
        try question.confirmApproval(sessionID: "s1", current: question, currentQuestionID: question.id, capabilities: ["sessions.answer", "sessions.approve"], sessionAgent: "copilot",
                                     machinePublicKey: machine, signerPrivateKey: escapedPhoneKey)
    }
    let changed = try escapedQuestion(#"{"shown":"\#(String(repeating: "0", count: 64))","marks":[[17,6],[27,6]],"approve":"confirm"}"#)
    #expect(throws: BridgeOperationError.self) {
        try changed.confirmApproval(sessionID: "s1", current: changed, currentQuestionID: changed.id, capabilities: caps, sessionAgent: "copilot",
                                    machinePublicKey: machine, signerPrivateKey: escapedPhoneKey)
    }
    #expect(throws: BridgeOperationError.self) {
        try question.confirmApproval(sessionID: "s1", current: question, currentQuestionID: "another", capabilities: caps, sessionAgent: "copilot",
                                     machinePublicKey: machine, signerPrivateKey: escapedPhoneKey)
    }
}

/// #9607 review: the sheet signs only the question it showed. If the feed moved on while it was open (another
/// question under the same id, a new one, or none), the press signs nothing and the person reviews again.
@Test func aConfirmationSignsNothingOnceTheFeedHasMovedOffTheQuestionShown() throws {
    let machine = try P256.KeyAgreement.PrivateKey(rawRepresentation: escapedMachineKey).publicKey.x963Representation
    let shown = try escapedQuestion(confirmable)
    let caps: Set = ["sessions.answer", "sessions.approve", "sessions.approveEscaped"]
    let sameID = try escapedQuestion(#"{"shown":"\#(shownDigest)","marks":[[17,6]],"approve":"confirm"}"#)
    #expect(sameID.id == shown.id && sameID != shown)
    for current in [sameID, nil] as [BridgeQuestion?] {
        #expect(throws: BridgeOperationError.self) {
            try shown.confirmApproval(sessionID: "s1", current: current, currentQuestionID: shown.id, capabilities: caps, sessionAgent: "copilot",
                                      machinePublicKey: machine, signerPrivateKey: escapedPhoneKey)
        }
    }
}
