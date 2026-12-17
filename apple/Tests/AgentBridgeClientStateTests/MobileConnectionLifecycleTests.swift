import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import SwiftUI
import Testing

private actor MobilePeer {
    let events = AsyncThrowingStream<BridgeEnvelope, any Error>.makeStream()
    private(set) var replies: [BridgeRequest] = []
    private(set) var opens = 0

    func open() -> HostTransport {
        opens += 1
        return HostTransport(messages: events.stream, send: { request, _ in try await self.send(request) },
                             close: { self.events.continuation.finish() }, peerKey: nil)
    }

    private func send(_ request: BridgeRequest) throws -> BridgeEnvelope {
        if request.op == "session.reply" {
            replies.append(request)
        }
        let result: JSONValue = request.op == "hello" ?
            .object(["protocol": .number(1), "machine": .object(["id": .string("fixture"), "instance": .string("run")]),
                     "capabilities": .array(["sessions.read", "sessions.reply", "sessions.attach"].map(JSONValue.string))]) :
            .object(["outcome": .string("delivered")])
        let data = try JSONEncoder().encode(JSONValue.object(["re": .number(Double(request.id)), "ok": .bool(true), "result": result]))
        let response = try JSONDecoder().decode(BridgeEnvelope.self, from: data)
        events.continuation.yield(response)
        if request.op == "sessions.subscribe" {
            try events.continuation.yield(JSONDecoder().decode(BridgeEnvelope.self, from: Data(#"{"ev":"sessions.synced","seq":1,"data":{}}"#.utf8)))
        }
        return response
    }
}

@MainActor @Test func mobileInterruptionsKeepTheStagedReplyUntilTheUserSendsIt() async throws {
    var lifecycle = MobileConnectionLifecycle()
    let peer = MobilePeer()
    let host = HostStore(id: "fixture", name: "Fixture", isLocal: false) { await peer.open() }
    host.start()
    defer { host.stop() }
    for _ in 0 ..< 400 {
        if host.isLive {
            break
        }
        try await Task.sleep(for: .milliseconds(5))
    }
    try #require(host.isLive)
    let connection = host.connectionID
    let file = UUID()
    host.attachmentDrafts["s"] = [(file, "fixture.txt")]
    host.replyDrafts["s"] = "Review"
    for phase: ScenePhase in [.active, .inactive, .active, .inactive, .active] {
        switch lifecycle.transition(to: phase, started: true, preview: false) {
        case .suspend: host.stop()
        case .resume: host.start()
        case .none: break
        }
    }
    #expect(host.connectionID == connection)
    #expect(await peer.opens == 1)
    #expect(await peer.replies.isEmpty)
    let files = host.attachmentDrafts["s"]?.map(\.0) ?? []
    let reply = try BridgeSessionOperations.reply(sessionID: "s", text: host.replyDrafts["s"] ?? "", attachments: files,
                                                  hasQuestion: false, capabilities: host.capabilities)
    await host.perform(reply, slot: "session:s", consumesReplyDraft: true)
    let replies = await peer.replies
    #expect(replies.count == 1)
    #expect(replies.first?.data["attachments"]?.array?.first?["id"]?.string == file.uuidString.lowercased())
}

@Test func mobileOnlyResumesOncePerRealBackgroundTransition() {
    var lifecycle = MobileConnectionLifecycle()
    let phases: [ScenePhase] = [.background, .background, .inactive, .active, .active, .inactive, .active, .background, .active]
    let actions = phases.map { lifecycle.transition(to: $0, started: true, preview: false) }
    #expect(actions == [.suspend, .none, .none, .resume, .none, .none, .none, .suspend, .resume])
}

@Test func mobileStartupPreviewsAndAnExplicitConnectionChangeNeverTriggerStaleResume() {
    var lifecycle = MobileConnectionLifecycle()
    #expect(lifecycle.transition(to: .background, started: false, preview: false) == .none)
    #expect(lifecycle.transition(to: .active, started: true, preview: false) == .none)
    #expect(lifecycle.transition(to: .background, started: true, preview: true) == .none)
    #expect(lifecycle.transition(to: .active, started: true, preview: true) == .none)
    #expect(lifecycle.transition(to: .background, started: true, preview: false) == .suspend)
    lifecycle = MobileConnectionLifecycle()
    #expect(lifecycle.transition(to: .active, started: true, preview: false) == .none)
}
