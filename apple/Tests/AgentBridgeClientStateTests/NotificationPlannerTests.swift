import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import Testing
import UserNotifications

private func noticeSession(id: String = "s", status: String = "waiting", question: String? = "q", message: String = "Secret prompt", background: Int = 0, version: String = "v1") throws -> BridgeSession {
    var json: [String: JSONValue] = ["id": .string(id), "title": .string("/private/workspace"), "agent": .string("codex"), "status": .string(status), "updatedAt": .string(version), "activity": .object(["response": .string("A completed turn."), "background": .object(["agents": .number(Double(background))])])]
    if let question {
        json["question"] = .object(["id": .string(question), "message": .string(message)])
    }
    return try #require(BridgeSession(json: .object(json)))
}

@Test func notificationPreviewsHideSessionAndPromptTextByDefault() throws {
    let session = try noticeSession()
    let plan = BridgeNotificationPlanner.plan(machineID: "machine", machineName: "Private Mac", before: [], after: [session])
    let notice = try #require(plan.notices.first)
    #expect(notice.title == "Slipgates")
    #expect(!notice.body.contains(session.title))
    #expect(!notice.body.contains("Secret"))
    #expect(!notice.body.contains("Private Mac"))
    #expect(!notice.id.contains("machine"))
    #expect(plan.waitingCount == 1)
}

@Test func unchangedQuestionsDoNotRepeatAndResolvedQuestionsAreRemoved() throws {
    let old = try noticeSession()
    let initial = BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: [], after: [old])
    let updated = try noticeSession(message: "A longer explanation", version: "v2")
    #expect(BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: [old], after: [updated]).notices.isEmpty)
    let resolved = try noticeSession(status: "working", question: nil)
    let cleared = BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: [updated], after: [resolved])
    #expect(cleared.removeIDs == initial.notices.map(\.id))
    #expect(cleared.waitingCount == 0)
    let ended = BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: [old], after: [])
    #expect(ended.removeIDs == initial.notices.map(\.id))
}

@Test func replacementQuestionsRemoveTheOldNoticeAndBindTheNewQuestion() throws {
    let old = try noticeSession()
    let next = try noticeSession(question: "new")
    let first = BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: [], after: [old])
    let replaced = BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: [old], after: [next])
    #expect(replaced.removeIDs == first.notices.map(\.id))
    let newNotice = try #require(replaced.notices.first)
    #expect(newNotice.questionID == "new")
    #expect(!BridgeNotificationPlanner.isCurrent(newNotice, session: old))
    #expect(BridgeNotificationPlanner.isCurrent(newNotice, session: next))
}

@Test func initialSnapshotsNotifyPendingQuestionsButDoNotAnnounceOldFinishedTurns() throws {
    let plan = try BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: [], after: [noticeSession()], initialSnapshot: true)
    #expect(plan.notices.count == 1)
    #expect(plan.notices.first?.kind == .question)
    #expect(plan.waitingCount == 1)
    let oldFinish = try noticeSession(status: "idle", question: nil)
    #expect(BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: [], after: [oldFinish], initialSnapshot: true).notices.isEmpty)
}

@Test func delegatedAndEndingSessionsDoNotPretendTheTurnHasFinished() throws {
    let working = try noticeSession(status: "working", question: nil)
    let delegated = try noticeSession(status: "idle", question: nil, background: 2)
    #expect(BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: [working], after: [delegated]).notices.isEmpty)
    let ending = try noticeSession(status: "ending")
    let endingPlan = BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: [], after: [ending])
    #expect(endingPlan.notices.isEmpty)
    #expect(endingPlan.waitingCount == 0)
    let done = try noticeSession(status: "idle", question: nil)
    #expect(BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: [working], after: [done]).notices.first?.kind == .finished)
}

@Test func finishedNoticesRespectAttentionAndTierAtPlanningAndDelivery() throws {
    let working = try noticeSession(status: "working", question: nil)
    func snapshot(_ tier: String?, attention: String? = nil, status: String = "idle") throws -> BridgeSession {
        var fields: [String: JSONValue] = ["id": .string("s"), "status": .string(status),
                                           "activity": .object(["response": .string("Earlier reply")])]
        fields["class"] = tier.map(JSONValue.string)
        fields["attention"] = attention.map { .object(["kind": .string($0)]) }
        return try #require(BridgeSession(json: .object(fields)))
    }
    func plan(_ session: BridgeSession) -> [BridgeSessionNotice] {
        BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: [working], after: [session]).notices
    }
    let done = try snapshot("done")
    let notice = try #require(plan(done).first)
    for eligible in try [done, snapshot(nil), snapshot("future")] {
        #expect(plan(eligible).first?.kind == .finished)
        #expect(BridgeNotificationPlanner.isCurrent(notice, session: eligible))
    }
    for blocked in try [snapshot("needsYou"), snapshot("fyi"), snapshot("done", attention: "signInNeeded"),
                        snapshot(nil, attention: "unknown"), snapshot(nil, attention: "error"), snapshot(nil, status: "errored")]
    {
        #expect(plan(blocked).isEmpty)
        #expect(!BridgeNotificationPlanner.isCurrent(notice, session: blocked))
    }
}

@Test func finishedNotificationsAreSilentWhileQuestionsKeepTheirSound() {
    #expect(BridgeSessionNotice.Kind.finished.sound == nil)
    #expect(!BridgeSessionNotice.Kind.finished.foregroundOptions.contains(.sound))
    #expect(BridgeSessionNotice.Kind.finished.foregroundOptions.contains(.list))
    #expect(BridgeSessionNotice.Kind.question.sound != nil)
    #expect(BridgeSessionNotice.Kind.question.foregroundOptions.contains(.sound))
}

@Test func optedInNotificationPreviewsAreShortAndContainNoControlCharacters() throws {
    let session = try noticeSession(message: String(repeating: "🦋\n\t", count: 300))
    let plan = BridgeNotificationPlanner.plan(machineID: "m", machineName: "Mac", before: [], after: [session], showPreviews: true)
    let notice = try #require(plan.notices.first)
    #expect(notice.body.count <= 200)
    #expect(!notice.body.contains("\n"))
    #expect(notice.title == "/private/workspace")
}

@Test func notificationReconnectSuppressesOnlyPostedQuestionsOnTheirOwnMachineAndSession() throws {
    var history = BridgeNotificationPlanner.History()
    let sessions = try [noticeSession(id: "first"), noticeSession(id: "second")]
    let initial = history.plan(machineID: "m", machineName: "Mac", after: sessions, initialSnapshot: true)
    let posted = try #require(initial.notices.first { $0.sessionID == "first" })
    history.didPost(posted)
    history.disconnect(machineID: "m")
    #expect(history.sessions["m"] == nil)

    let other = history.plan(machineID: "other", machineName: "Mac", after: sessions, initialSnapshot: true)
    #expect(other.notices.count == 2)
    let restored = history.plan(machineID: "m", machineName: "Mac", after: sessions, initialSnapshot: true)
    #expect(restored.waitingCount == 2)
    #expect(restored.notices.map(\.sessionID) == ["second"])
    history.disconnect(machineID: "m")
    let changed = try noticeSession(id: "first", question: "next")
    let replacement = history.plan(machineID: "m", machineName: "Mac", after: [changed], initialSnapshot: true)
    #expect(replacement.notices.map(\.questionID) == ["next"])
}

@Test func notificationQuestionsCanAlertAgainAfterResolutionRemovalOrAccountChange() throws {
    let session = try noticeSession()
    for reset in ["resolved", "removed", "forgotten", "roster", "account"] {
        var history = BridgeNotificationPlanner.History()
        let initial = history.plan(machineID: "m", machineName: "Mac", after: [session])
        try history.didPost(#require(initial.notices.first))
        history.disconnect(machineID: "m")
        switch reset {
        case "resolved":
            let resolved = try noticeSession(status: "working", question: nil)
            _ = history.plan(machineID: "m", machineName: "Mac", after: [resolved], initialSnapshot: true)
        case "removed": _ = history.plan(machineID: "m", machineName: "Mac", after: [], initialSnapshot: true)
        case "forgotten": history.clear(machineID: "m")
        case "roster": history.retainMachines(["another"])
        default: history = BridgeNotificationPlanner.History()
        }
        let restored = history.plan(machineID: "m", machineName: "Mac", after: [session], initialSnapshot: true)
        #expect(restored.notices.count == 1)
    }
}
