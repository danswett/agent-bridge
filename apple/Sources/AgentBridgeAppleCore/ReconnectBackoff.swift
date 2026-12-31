/// How long an Apple client waits before it tries again (#622), the policy the host, Windows app and
/// PWA use (#578, src/AgentBridge.Transport/ReconnectBackoff.cs). Full jitter: a uniform wait between
/// 0 and min(cap, 1 s * 2^attempt). Fixed 1, 2, 4... s marks had every client retry together after a
/// deploy closed them all at once. A restarting relay (1012) gets the same schedule, so its first
/// retry comes within a second.
public struct ReconnectBackoff: Sendable {
    public static let relayCap: Duration = .seconds(30)
    /// A host connection keeps its shorter limit: the host itself is the only thing it waits for.
    public static let hostCap: Duration = .seconds(15)

    private static let base: Int64 = 1_000_000_000

    public let cap: Duration
    private let random: @Sendable () -> Double
    /// Retries since the last successful connection.
    public private(set) var attempt = 0

    /// random: uniform in [0, 1); injectable so a test can pin the schedule.
    public init(cap: Duration = ReconnectBackoff.relayCap, random: @escaping @Sendable () -> Double = { Double.random(in: 0 ..< 1) }) {
        self.cap = cap
        self.random = random
    }

    /// Only after a successful connection, never after a failed try.
    public mutating func reset() {
        attempt = 0
    }

    /// The wait before the next try, whatever closed the last connection.
    public mutating func next() -> Duration {
        let ceiling = ceilingNanoseconds(attempt)
        if attempt < Int.max {
            attempt += 1
        }
        var r = random()
        // A source outside [0, 1) must not stretch the wait past its ceiling or make it negative.
        if !(r >= 0) || r >= 1 {
            r = 0
        }
        return .nanoseconds(Int64(Double(ceiling) * r))
    }

    /// min(cap, base * 2^attempt) in nanoseconds, without overflowing however many attempts there have been.
    private func ceilingNanoseconds(_ attempt: Int) -> Int64 {
        let (seconds, attoseconds) = cap.components
        let limit = seconds * Self.base + attoseconds / 1_000_000_000
        return attempt >= 32 ? limit : min(limit, Self.base << Int64(max(0, attempt)))
    }
}
