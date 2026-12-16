@testable import AgentBridgeAppleCore
import Foundation
import Testing

private func sessionRecord(_ key: String, _ value: JSONValue) throws -> BridgeSession {
    try #require(BridgeSession(json: .object(["id": .string("s"), key: value])))
}

@Test func strictSessionRecordsRejectAnUnreadableOptionWithoutDroppingJustOneChoice() throws {
    let vectors = try ProtocolVectors("sessions")
    for (_, option) in try vectors.cases("Option", "valid") {
        #expect(BridgeQuestionOption(json: option) != nil)
    }
    for (_, field) in try vectors.cases("Field", "valid") {
        #expect(BridgeQuestionField(json: field) != nil)
    }
    for (_, field) in try vectors.cases("Field", "refused") {
        #expect(BridgeQuestionField(json: field) == nil)
    }
    var row: [String: JSONValue] = ["name": .string("choice"), "type": .string("choice")]
    let valid = JSONValue.object(["value": .string("a"), "label": .null])
    let invalid = try vectors.cases("Option", "refused").values
    for option in Array(invalid) + [.null, .object(["value": .string("b"), "label": .bool(false)])] {
        #expect(BridgeQuestionOption(json: option) == nil)
        row["options"] = .array([valid, option])
        #expect(BridgeQuestionField(json: .object(row)) == nil)
    }
    row["options"] = .array([valid])
    #expect(BridgeQuestionField(json: .object(row))?.options.first?.label == "a")
    for key in ["title", "description", "type", "options", "allowOther"] {
        var changed = row
        changed[key] = .number(1)
        #expect(BridgeQuestionField(json: .object(changed)) == nil)
    }
}

@Test func strictSessionRecordsDropAnUnreadableQuestionAndRetainTheSession() throws {
    let vectors = try ProtocolVectors("sessions")
    for (name, question) in try vectors.cases("Question", "valid") {
        #expect(BridgeQuestion(json: question) != nil, "\(name)")
        #expect(try sessionRecord("question", question).question == question)
    }
    for (name, question) in try vectors.cases("Question", "refused") {
        #expect(BridgeQuestion(json: question) == nil, "\(name)")
        #expect(try sessionRecord("question", question).question == nil)
    }
    let plain: [String: JSONValue] = ["id": .string("q"), "kind": .string("form"), "message": .string("Continue?")]
    let bad: [String: JSONValue] = ["truncated": .string("false"), "answerAtMachine": .number(1),
                                    "message": .number(42), "kind": .bool(true), "fields": .object([:]), "agent": .array([])]
    for (key, value) in bad {
        var changed = plain
        changed[key] = value
        #expect(BridgeQuestion(json: .object(changed)) == nil, "\(key)")
        #expect(try sessionRecord("question", .object(changed)).question == nil)
    }
    var legacy = plain
    for key in ["fields", "answerAtMachine", "agent", "truncated", "escaped"] {
        legacy[key] = .null
    }
    #expect(BridgeQuestion(json: .object(legacy))?.fields.isEmpty == true)
    for verdict in ["valid", "refused"] {
        for (_, escaped) in try vectors.cases("EscapedText", verdict) {
            var row = plain
            row["escaped"] = escaped
            #expect((BridgeQuestion(json: .object(row)) != nil) == (verdict == "valid"))
        }
    }
}

@Test func strictSessionRecordsNeverAttributeAnUnidentifiedDelegateToTheMainAgent() throws {
    let vectors = try ProtocolVectors("sessions")
    for (_, activity) in try vectors.cases("Activity", "refused") {
        #expect(try sessionRecord("activity", activity).activity == nil)
    }
    for (_, activity) in try vectors.cases("Activity", "valid") {
        #expect(try sessionRecord("activity", activity).activity == activity)
    }
    let invalid = try vectors.cases("ActivitySource", "refused").values
    for source in Array(invalid) + [.string("delegate"), .object(["reasoning": .bool(false)])] {
        let session = try sessionRecord("activity", .object(["source": source, "response": .string("answer"), "reasoning": .string("notes")]))
        #expect(session.activity == nil)
        #expect(session.response == nil)
        #expect(session.reasoning == nil)
    }
    for (_, source) in try vectors.cases("ActivitySource", "valid") {
        let session = try sessionRecord("activity", .object(["source": source, "response": .string("answer"), "reasoning": .string("notes"),
                                                             "own": .object(["response": .string("main reply"), "reasoning": .string("main reasoning")])]))
        #expect(session.response == (source["response"] == nil ? "answer" : "main reply"))
        #expect(session.reasoning == "main reasoning")
    }
}
