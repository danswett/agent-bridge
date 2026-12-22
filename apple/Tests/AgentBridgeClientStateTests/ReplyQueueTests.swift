import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import Testing

private func page(_ ids: [UUID], total: Int? = nil, next: String? = nil, durable: Bool = true) -> JSONValue {
    let rows: [JSONValue] = ids.map { id in
        .object(["request": .string(id.uuidString.lowercased()), "preview": .string("Hello"),
                 "queuedAt": .string("2026-12-15T16:00:00-08:00")])
    }
    var queue: [String: JSONValue] = ["available": .bool(true), "durable": .bool(durable),
                                      "count": .number(Double(total ?? ids.count)), "truncated": .bool(next != nil), "messages": .array(rows)]
    if let next { queue["next"] = .string(next) }
    return .object(["id": .string("room"), "queue": .object(queue),
                    "queueDeferral": .object(["reason": .string("busy")])])
}

@Test func aQueueReopensWithHostPreviewsAndKeepsTheFullLocalMessagesByRequest() throws {
    var queue = ReplyQueue()
    let first = UUID(), second = UUID(), remote = UUID()
    queue.accept(id: first, text: "Hello\nworld", inbox: false)
    queue.accept(id: second, text: "Hello", inbox: false)
    queue.accept(id: second, text: "Hello", inbox: false)
    var snapshot = ReplyQueue.Snapshot()
    try snapshot.append(page([first], total: 3, next: "two"), sessionID: "room")
    #expect(!snapshot.complete)
    try snapshot.append(page([remote, second], total: 3), sessionID: "room")
    #expect(snapshot.complete)
    queue.refresh(snapshot)
    #expect(queue.messages.map(\.id) == [first, second, remote])
    #expect(queue.messages.map(\.text) == ["Hello\nworld", "Hello", "Hello"])
    #expect(queue.messages.map(\.preview) == [false, false, true])
    #expect(queue.deferral?.reason == .busy)
    queue.dismiss(first)
    #expect(queue.messages.count == 3)
    var reopened = ReplyQueue()
    reopened.refresh(snapshot)
    #expect(reopened.messages.allSatisfy { $0.preview })
    #expect(reopened.messages.map(\.id) == [first, remote, second])
}

@Test func queueExpansionRequiresFullTextForTheRequestedSessionAndMessage() throws {
    let id = UUID()
    var queue = ReplyQueue(), snapshot = ReplyQueue.Snapshot()
    try snapshot.append(page([id]), sessionID: "room")
    queue.refresh(snapshot)
    let full: JSONValue = .object(["id": .string("room"), "queue": .object([
        "available": .bool(true), "truncated": .bool(false), "count": .number(2),
        "messages": .array([.object(["request": .string(id.uuidString), "text": .string("Hello world")])]),
    ])])
    #expect(throws: RelayError.self) { try queue.expand(page([id]), session: "room", request: id) }
    #expect(throws: RelayError.self) { try queue.expand(full, session: "other", request: id) }
    #expect(throws: RelayError.self) { try queue.expand(full, session: "room", request: UUID()) }
    #expect(queue.messages.first?.text == "Hello")
    try queue.expand(full, session: "room", request: id)
    queue.refresh(snapshot)
    #expect(queue.messages.first?.text == "Hello world")
    #expect(queue.messages.first?.preview == false)
}

@Test func queueAbsenceIsNeverAReceiptAndAnInboxIsIndependent() throws {
    let id = UUID()
    var queue = ReplyQueue()
    queue.accept(id: id, text: "Saved", inbox: false)
    queue.accept(id: UUID(), text: "Inbox", inbox: true)
    queue.refresh(nil)
    #expect(queue.messages.map(\.state) == [.unknown, .inbox])
    for raw in [page([], durable: false), page([], total: 2)] {
        var snapshot = ReplyQueue.Snapshot()
        try snapshot.append(raw, sessionID: "room")
        queue.refresh(snapshot)
        #expect(queue.messages.map(\.state) == [.unknown, .inbox])
        #expect(queue.note != nil)
    }
    var empty = ReplyQueue.Snapshot()
    try empty.append(page([]), sessionID: "room")
    queue.refresh(empty)
    #expect(queue.messages.map(\.state) == [.left, .inbox])
    #expect(!queue.needsRefresh)
    queue.dismiss(id)
    #expect(queue.messages.map(\.text) == ["Inbox"])
}

@Test func queueRejectsStaleRepeatedOrCrossSessionPages() throws {
    let first = UUID()
    for invalid in [page([first], total: 3), page([UUID()], total: 3, next: "next"), page([], total: 1),
                    .object(["id": .string("room")])]
    {
        var snapshot = ReplyQueue.Snapshot()
        try snapshot.append(page([first], total: 3, next: "next"), sessionID: "room")
        #expect(throws: RelayError.self) { try snapshot.append(invalid, sessionID: "room") }
    }
    var wrong = ReplyQueue.Snapshot()
    #expect(throws: RelayError.self) { try wrong.append(page([]), sessionID: "different") }
}

@Test func queueSuppressesOnlyAnExactOwnerCopyInTheTranscript() throws {
    let id = UUID(), second = UUID()
    var queue = ReplyQueue()
    queue.accept(id: id, text: "Hello\nworld", inbox: false)
    queue.accept(id: second, text: "Hello\nworld", inbox: false)
    var empty = ReplyQueue.Snapshot()
    try empty.append(page([]), sessionID: "room")
    queue.refresh(empty)
    let header = "[ab:from=owner:test|id=\(id.uuidString)|seq=u1|at=2026-12-15T16:01:00-08:00|pri=urgent|n=11] "
    queue.matchPrompt("Hello world")
    queue.matchPrompt(header + "Hello there")
    #expect(queue.messages.count == 2)
    queue.matchPrompt(header + "Hello world")
    #expect(queue.messages.map(\.id) == [second])
}
