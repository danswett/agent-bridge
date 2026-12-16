import Foundation

/// A busy machine can take several network round trips to send its sessions.
/// Only a growing snapshot earns more time. An unrelated feed cannot keep it open.
struct SnapshotProgress {
    private let expected: Int?
    private(set) var deadline: ContinuousClock.Instant
    private(set) var count = 0

    init(start: ContinuousClock.Instant, expected: Int?) {
        deadline = start + .seconds(15)
        self.expected = expected
    }

    mutating func received(_ total: Int, at now: ContinuousClock.Instant) {
        guard total > count else { return }
        count = total
        deadline = now + .seconds(15)
    }

    var status: String {
        guard let expected, expected > 0, count <= expected else { return "Loading sessions…" }
        return "Loading sessions · \(count) of \(expected)"
    }
}
