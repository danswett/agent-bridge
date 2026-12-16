import AgentBridgeAppleCore
import Foundation

struct SessionCounts: Equatable {
    let total: Int
    let waiting: Int
    let working: Int

    /// During reconnect an empty host may synchronize before a busy one.
    static func synchronized(expected: Set<String>, live: Set<String>, sessions: @autoclosure () -> [BridgeSession]) -> Self? {
        guard !expected.isEmpty, expected == live else { return nil }
        return Self(sessions())
    }

    init(_ sessions: [BridgeSession]) {
        total = sessions.count
        var waiting = 0
        var working = 0
        for session in sessions {
            if BridgeNotificationPlanner.pendingQuestion(session) != nil {
                waiting += 1
            } else if session.status == "working" || session.backgroundAgents > 0 || session.backgroundShells > 0 {
                working += 1
            }
        }
        self.waiting = waiting
        self.working = working
    }

    func snapshot(at date: Date) -> BridgeSnapshot {
        BridgeSnapshot(total: total, waiting: waiting, working: working, updatedAt: date)
    }
}

enum SessionDestination {
    case all, waiting

    init?(url: URL) {
        switch url.absoluteString {
        case "agentbridge://sessions": self = .all
        case "agentbridge://sessions/waiting": self = .waiting
        default: return nil
        }
    }
}
