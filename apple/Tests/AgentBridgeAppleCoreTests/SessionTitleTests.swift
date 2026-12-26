@testable import AgentBridgeAppleCore
import Foundation
import Testing

@Test func sessionTitleTrimsOnlyAfterValidatingTheOriginalUTF16Length() throws {
    let limit = String(repeating: "🦊", count: 60)
    #expect(try SessionTitle.normalized(limit) == limit)
    #expect(try SessionTitle.normalized("  Café  東京  ") == "Café  東京")
    #expect(try SessionTitle.normalized(" \t\n\u{a0}") == "")
    #expect(try SessionTitle.normalized("") == "")
    for invalid in [limit + "x", " " + limit, "\nName", "Name\t"] {
        #expect(throws: BridgeOperationError.self) { try SessionTitle.normalized(invalid) }
    }
}

@Test func sessionTitleRejectsInvisibleScalarsOnWriteAndIgnoresThemOnRead() throws {
    for scalar in ["\u{0}", "\u{a0}", "\u{202e}", "\u{200b}", "\u{2800}", "\u{3164}", "\u{fe0f}",
                   "\u{301}", "\u{903}", "\u{20dd}", "\u{378}", "\u{e0100}"]
    {
        let title = "A" + scalar + "B"
        #expect(throws: BridgeOperationError.self) { try SessionTitle.normalized(title) }
        let session = try #require(BridgeSession(json: .object(["id": .string("id"), "title": .string("Original"), "displayTitle": .string(title)])))
        #expect(session.displayTitle == nil)
        #expect(session.title == "Original")
    }
}

@Test func sessionTitleFallsBackToTheOriginalDirectoryOrIDWhenAnOverrideIsMalformed() throws {
    let invalid: [JSONValue] = [.null, .number(42), .string(""), .string("  "), .string(String(repeating: "a", count: 121))]
    for value in invalid {
        let session = try #require(BridgeSession(json: .object(["id": .string("s"), "title": .string(""), "cwd": .string("project"), "displayTitle": value])))
        #expect(session.displayTitle == nil)
        #expect(session.originalTitle == "project")
        #expect(session.title == "project")
    }
    #expect(BridgeSession(json: .object(["id": .string("s")]))?.title == "s")
}

@Test func sessionTitleRequiresTheExactSessionAndSavedNameOrExplicitNullForReset() throws {
    let receipt = JSONValue.object(["id": .string("s"), "displayTitle": .string("Å")])
    let cleared = JSONValue.object(["id": .string("s"), "displayTitle": .null])
    try SessionTitle.validateReceipt(receipt, sessionID: "s", title: "Å")
    try SessionTitle.validateReceipt(cleared, sessionID: "s", title: "")
    #expect(throws: BridgeOperationError.self) { try SessionTitle.validateReceipt(receipt, sessionID: "other", title: "Å") }
    #expect(throws: BridgeOperationError.self) { try SessionTitle.validateReceipt(receipt, sessionID: "s", title: "Different") }
    // Swift compares the Angstrom sign and Å as equal. The protocol compares their exact spelling.
    #expect(throws: BridgeOperationError.self) { try SessionTitle.validateReceipt(receipt, sessionID: "s", title: "\u{212b}") }
    #expect(throws: BridgeOperationError.self) { try SessionTitle.validateReceipt(cleared, sessionID: "s", title: "A") }
    for invalid in [receipt, .object(["id": .string("s")]), .object(["id": .string("s"), "displayTitle": .string("")]),
                    .object(["id": .string("s"), "displayTitle": .bool(false)]), .object(["displayTitle": .null])]
    {
        #expect(throws: BridgeOperationError.self) { try SessionTitle.validateReceipt(invalid, sessionID: "s", title: "") }
    }
}

@Test func sessionTitleUpsertsApplyAndClearTheOverrideWithoutLosingTheOriginal() throws {
    func envelope(_ text: String) throws -> BridgeEnvelope {
        try JSONDecoder().decode(BridgeEnvelope.self, from: Data(text.utf8))
    }
    var store = SessionStore()
    store.expectSubscription(1)
    try store.receive(envelope(#"{"re":1,"ok":true}"#))
    try store.receive(envelope(#"{"ev":"session.upsert","seq":1,"data":{"id":"s","title":"Original"}}"#))
    try store.receive(envelope(#"{"ev":"sessions.synced","seq":2}"#))
    try store.receive(envelope(#"{"ev":"session.upsert","seq":3,"data":{"id":"s","title":"Original","displayTitle":"Custom"}}"#))
    #expect(store.sessions["s"]?.displayTitle == "Custom")
    #expect(store.sessions["s"]?.originalTitle == "Original")
    #expect(store.orderedSessions.map(\.title) == ["Custom"])
    try store.receive(envelope(#"{"ev":"session.upsert","seq":4,"data":{"id":"s","title":"Original","displayTitle":null}}"#))
    #expect(store.sessions["s"]?.displayTitle == nil)
    #expect(store.orderedSessions.map(\.title) == ["Original"])
}
