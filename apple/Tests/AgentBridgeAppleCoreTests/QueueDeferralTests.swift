import AgentBridgeAppleCore
import Testing

@Test func queueDeferralKeepsAnIdleSessionsStatusAndReportsTheHostQueue() throws {
    let session = try #require(BridgeSession(json: .object([
        "id": .string("s1"), "agent": .string("copilot"), "status": .string("idle"),
        "queueDeferral": .object([
            "reason": .string("composerNotEmpty"), "pendingCount": .number(2),
            "oldestAgeSeconds": .number(120), "draftBlocked": .bool(true),
        ]),
    ])))
    let deferral = try #require(session.queueDeferral)
    #expect(session.status == "idle")
    #expect(session.statusText == "Idle")
    #expect(deferral.reason == .composerNotEmpty)
    #expect(deferral.pendingCount == 2)
    #expect(deferral.oldestAgeSeconds == 120)
    #expect(deferral.advice.contains("Save any existing draft"))
}

@Test(arguments: ["composer-unverified", "foreign-draft"])
func queueDeferralPrioritizesDraftSafetyOverABusyReading(_ code: String) throws {
    let deferral = try #require(BridgeQueueDeferral(json: .object([
        "reason": .string("busy"), "laneError": .string(code),
    ])))
    #expect(deferral.reason == .busy)
    #expect(deferral.advice.lowercased().contains("save any existing draft"))
    #expect(!deferral.advice.contains(code))
}

@Test func queueDeferralRecognizesParkedMailboxEvenWhenTheInputCannotBeVerified() throws {
    let deferral = try #require(BridgeQueueDeferral(json: .object([
        "reason": .string("doorbell-parked"), "laneError": .string("composer-unverified"),
        "blocker": .string("untrusted details"), "oldestAgeSeconds": .number(0),
    ])))
    #expect(deferral.advice.contains("mailbox"))
    #expect(!deferral.advice.contains("untrusted details"))
    #expect(deferral.pendingCount == nil)
    #expect(deferral.oldestAgeSeconds == 0)
}

@Test func queueDeferralUsesLocalAdviceForBusyUnreadableAndUnknownReasons() throws {
    let busy = try #require(BridgeQueueDeferral(json: .object(["reason": .string("busy")])))
    let other = try #require(BridgeQueueDeferral(json: .object(["reason": .string("other")])))
    let unknown = try #require(BridgeQueueDeferral(json: .object([
        "reason": .string("untrusted text"), "laneError": .string("untrusted text"),
    ])))
    #expect(busy.advice.contains("busy"))
    #expect(other.advice.contains("agent window"))
    #expect(unknown.reason == .unknown)
    #expect(!unknown.advice.contains("untrusted"))
}

@Test func queueDeferralRejectsMalformedValuesAndInvalidCounts() {
    #expect(BridgeQueueDeferral(json: nil) == nil)
    #expect(BridgeQueueDeferral(json: .null) == nil)
    #expect(BridgeQueueDeferral(json: .string("busy")) == nil)
    for invalid in [JSONValue.number(-1), .number(1.5), .number(.infinity), .number(.nan), .number(1e30), .string("2")] {
        let deferral = BridgeQueueDeferral(json: .object(["pendingCount": invalid, "oldestAgeSeconds": invalid]))
        #expect(deferral?.pendingCount == nil)
        #expect(deferral?.oldestAgeSeconds == nil)
    }
}
