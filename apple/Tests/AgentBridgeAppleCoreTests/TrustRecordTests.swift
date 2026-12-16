@testable import AgentBridgeAppleCore
import Foundation
import Testing

@Test func strictTrustRecordsRejectUnreadableRepositoryDisclosuresBeforeSigning() throws {
    let vectors = try ProtocolVectors("launch")
    let valid = try vectors.cases("TrustQuestion", "valid")
    let full = try #require(valid["full"])
    guard case let .object(fields) = full else {
        Issue.record("Expected a complete TrustQuestion fixture.")
        return
    }
    let original = try #require(BridgeTrustQuestion(json: full))
    try #require(original.answerable)
    #expect(original.root == fields["root"]?.string)
    #expect(original.rootNote == fields["rootNote"]?.string)
    #expect(original.warning == fields["warning"]?.string)
    for key in ["id", "agent", "kind", "folder", "root", "rootNote", "warning"] {
        for unreadable in [JSONValue.bool(true), .number(1), .array([]), .object([:])] {
            var row = fields
            row[key] = unreadable
            #expect(BridgeTrustQuestion(json: .object(row)) == nil, "\(key)")
        }
    }
    for unreadable in [JSONValue.string("true"), .number(1), .null, .array([]), .object([:])] {
        var row = fields
        row["answerable"] = unreadable
        #expect(BridgeTrustQuestion(json: .object(row)) == nil)
    }
    for key in ["id", "agent", "kind", "folder"] {
        for missing in [JSONValue.null, .string("")] {
            var row = fields
            row[key] = missing
            #expect(BridgeTrustQuestion(json: .object(row)) == nil, "\(key)")
        }
    }
}

@Test func strictTrustRecordsRetainTheAgentKindDuringRevalidation() throws {
    let vectors = try ProtocolVectors("launch")
    for (name, raw) in try vectors.cases("TrustQuestion", "refused") {
        #expect(BridgeTrustQuestion(json: raw) == nil, "\(name)")
    }
    let valid = try vectors.cases("TrustQuestion", "valid")
    for (name, raw) in valid {
        let question = try #require(BridgeTrustQuestion(json: raw), "\(name)")
        #expect(question.agent == raw["agent"]?.string)
        #expect(question.answerable == raw["answerable"]?.bool)
        #expect(question.label == (raw["label"]?.string ?? question.agent))
    }
    guard case var .object(row) = valid["full"] else {
        Issue.record("Expected a complete TrustQuestion fixture.")
        return
    }
    row["root"] = .null
    row["rootNote"] = .null
    let singleFolder = try #require(BridgeTrustQuestion(json: .object(row)))
    #expect(singleFolder.root == nil && singleFolder.rootNote == nil)
    // A future enum string remains readable. The refreshed record must
    // still compare differently if the launcher reports a different kind.
    row["kind"] = .string("future")
    let changed = try #require(BridgeTrustQuestion(json: .object(row)))
    #expect(singleFolder != changed)
    row["answerable"] = .bool(false)
    row["warning"] = .null
    let atMachine = try #require(BridgeTrustQuestion(json: .object(row)))
    #expect(!atMachine.answerable && atMachine.warning == nil)
}
