import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import Testing

@Test func sessionCountsDistinguishQuestionsFromOngoingBackgroundWork() throws {
    let question = try #require(BridgeSession(json: .object([
        "id": .string("private"), "status": .string("working"),
        "question": .object(["id": .string("pending"), "message": .string("private")]),
    ])))
    let counts = SessionCounts(SampleSessions.sessions + [question])
    let now = Date.now
    let snapshot = counts.snapshot(at: now)
    #expect(snapshot.total == 4)
    #expect(snapshot.waiting == 2)
    #expect(snapshot.working == 2)
    #expect(snapshot.staleDate == now.addingTimeInterval(300))
    let encoded = try JSONEncoder().encode(snapshot)
    let payload = try #require(JSONSerialization.jsonObject(with: encoded) as? [String: NSNumber])
    #expect(Set(payload.keys) == ["total", "working", "waiting", "updatedAt"])
}

@Test func widgetLinksSelectOnlyTheTwoSessionLists() throws {
    for link in ["agentbridge://sessions/waiting?reply=yes", "agentbridge://sessions/launch", "https://sessions", "agentbridge://name@sessions"] {
        #expect(try SessionDestination(url: #require(URL(string: link))) == nil)
    }
    #expect(try SessionDestination(url: #require(URL(string: "agentbridge://sessions"))) == .all)
    #expect(try SessionDestination(url: #require(URL(string: "agentbridge://sessions/waiting"))) == .waiting)
}

@Test func reconnectDoesNotPublishZeroWhileAnotherHostIsStillSynchronizing() {
    let online: Set = ["a", "b"]
    #expect(SessionCounts.synchronized(expected: online, live: ["a"], sessions: []) == nil)
    #expect(SessionCounts.synchronized(expected: [], live: [], sessions: []) == nil)
    #expect(SessionCounts.synchronized(expected: online, live: online, sessions: [])?.total == 0)
}
