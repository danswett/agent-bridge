@testable import AgentBridgeAppleCore
import Foundation
import Testing

// When the role seats are read: Fleet.ReadSeatsSoon (#8190) and readSeats in pwa/js/main.js (#8188).

@MainActor
private final class SeatRelay {
    var reads = 0
    var applied: [[String: String]] = []
    var answer: () throws -> [String: String]? = { ["a": "r"] }
    var pause: Duration = .zero
    private(set) var reader: RoleSeatReads!

    init() {
        reader = RoleSeatReads(
            delay: .milliseconds(20),
            read: { [unowned self] () async throws -> [String: String]? in
                self.reads += 1
                if self.pause > .zero {
                    try await Task.sleep(for: self.pause)
                }
                return try self.answer()
            },
            apply: { [unowned self] (holders: [String: String]) in applied.append(holders) }
        )
    }

    func settle() async throws {
        try await Task.sleep(for: .milliseconds(600))
    }

    func reading() async throws {
        while reads == 0 {
            try await Task.sleep(for: .milliseconds(5))
        }
    }
}

private struct ReadFailed: Error {}

@MainActor @Test func aBurstOfTriggersIsOneReadAndItsHoldersAreApplied() async throws {
    let relay = SeatRelay()
    for _ in 0 ..< 5 {
        relay.reader.soon()
    }
    try await relay.settle()
    #expect(relay.reads == 1)
    #expect(relay.applied == [["a": "r"]])
}

@MainActor @Test func aTriggerWhileAReadRunsReadsOnceMore() async throws {
    let relay = SeatRelay()
    relay.pause = .milliseconds(200)
    relay.reader.soon()
    try await relay.reading()
    relay.reader.soon()
    try await relay.settle()
    #expect(relay.reads == 2)
    #expect(relay.applied.count == 2)
}

@MainActor @Test func aFailedOrUnofferedReadKeepsTheHoldersAsTheyWere() async throws {
    let relay = SeatRelay()
    relay.answer = { throw ReadFailed() }
    relay.reader.soon()
    try await relay.settle()
    relay.answer = { nil }
    relay.reader.soon()
    try await relay.settle()
    #expect(relay.reads == 2)
    #expect(relay.applied.isEmpty)
}

@MainActor @Test func aReadCancelledAsItsConnectionEndsIsNeverApplied() async throws {
    let relay = SeatRelay()
    relay.reader.soon()
    relay.reader.cancel()
    relay.pause = .milliseconds(200)
    try await relay.settle()
    #expect(relay.reads == 0)
    relay.reader.soon()
    try await relay.reading()
    relay.reader.cancel()
    try await relay.settle()
    #expect(relay.reads == 1)
    #expect(relay.applied.isEmpty)
}
