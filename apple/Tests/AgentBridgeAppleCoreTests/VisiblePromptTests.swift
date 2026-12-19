@testable import AgentBridgeAppleCore
import Foundation
import Testing

private func reply(_ text: String, attachments: [UUID] = []) throws -> BridgeOperation {
    try BridgeSessionOperations.reply(sessionID: "s", text: text, attachments: attachments, hasQuestion: false,
                                      capabilities: ["sessions.reply", "sessions.attach"])
}

@Test func visiblePromptChecksTheFirstBaseScalarOfEachReply() throws {
    let vectors = try ProtocolVectors("sessions")
    let refused = try vectors.cases("ReplyRequest", "refused")
    try #require(refused["only-invisible-characters"] != nil)
    try #require(refused["a-shell-command-after-an-invisible-operator"] != nil)
    for (name, row) in refused where row["attachments"] == nil && row["id"]?.string != nil && row["request"] != nil {
        let text = try #require(row["text"]?.string)
        #expect(throws: BridgeOperationError.self, "\(name)") { try reply(text) }
    }
    for (_, row) in try vectors.cases("ReplyRequest", "valid") where row["attachments"] == nil {
        let text = try #require(row["text"]?.string)
        #expect(try reply(text).data["text"] == .string(text))
    }
    #expect(try reply("", attachments: [UUID()]).data["attachments"] != nil)
    #expect(throws: BridgeOperationError.self) { try reply("\u{2800}/clear", attachments: [UUID()]) }
}

@Test func visiblePromptRefusesHiddenLaunchCommandsAndInvisibleRequiredPrompts() throws {
    let vectors = try ProtocolVectors("launch")
    let options = BridgeLaunchOptions(json: .object([
        "defaults": .object(["agent": .string("codex"), "workspace": .string("Sample"), "permissions": .string("ask")]),
        "agents": .array([.object(["id": .string("codex"), "needsPrompt": .bool(true)])]),
        "workspaces": .array([.object(["label": .string("Sample"), "path": .string("/workspace")])]),
    ]))
    let refused = try vectors.cases("LaunchRequest", "refused")
    try #require(refused["a-prompt-led-by-an-invisible-operator"] != nil)
    var draft = BridgeLaunchDraft()
    for prompt in refused.values.compactMap({ $0["prompt"]?.string }) + ["\u{3164}", "\u{0903}!", "\u{20DD}/"] {
        draft.prompt = prompt
        #expect(throws: BridgeOperationError.self) { try draft.operation(options: options, capabilities: ["sessions.launch"]) }
    }
    draft.prompt = "続けて / !"
    #expect(try draft.operation(options: options, capabilities: ["sessions.launch"]).data["prompt"] == .string(draft.prompt))
}

@Test func visiblePromptRequiresTextInPlainAndOtherAnswers() throws {
    let refused = try ProtocolVectors("sessions").cases("AnswerRequest", "refused")
    let question = try #require(BridgeQuestion(json: .object(["id": .string("q"), "kind": .string("form"), "message": .string("Continue?")])))
    let other = try #require(BridgeQuestionField(json: .object(["type": .string("choice"), "name": .string("a"), "allowOther": .bool(true)])))
    let required = try #require(BridgeQuestionField(json: .object(["type": .string("text"), "name": .string("b"), "required": .bool(true)])))
    for (name, row) in refused where name.hasPrefix("only-") {
        let text = try #require(row["text"]?.string)
        #expect(throws: BridgeOperationError.self) {
            try question.answer(sessionID: "s", currentQuestionID: "q", text: text, capabilities: ["sessions.answer"], sessionAgent: "copilot")
        }
        #expect(throws: BridgeOperationError.self) { try other.validate(.object(["other": .string(text)])) }
        #expect(throws: BridgeOperationError.self) { try required.validate(.string(text)) }
    }
    for text in ["answer", "مُرَحَّبًا", "👩‍💻", "한글", "e\u{301}"] {
        try other.validate(.object(["other": .string(text)]))
        try required.validate(.string(text))
        #expect(try question.answer(sessionID: "s", currentQuestionID: "q", text: text, capabilities: ["sessions.answer"], sessionAgent: "copilot").data["text"] == .string(text))
    }
}
