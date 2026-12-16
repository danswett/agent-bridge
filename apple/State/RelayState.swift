import AgentBridgeAppleCore
import Foundation

struct RelayHandshakeRetries {
    /// The relay uses 4000 for both a handshake timeout and an invalid hello.
    /// Give a slow link two more tries without looping on a permanent refusal.
    private var remaining = 2

    mutating func allowsRetry(after close: RelayCloseError) -> Bool {
        guard close == .protocolError, remaining > 0 else { return false }
        remaining -= 1
        return true
    }
}

/// GitHub authorization, relay admission and a live host are separate steps.
/// Even a successful relay login does not grant permission to send commands.
enum RelayState: Equatable {
    case inactive(String)
    case opening
    case retrying(String)
    case discovering
    case pendingApproval
    case roster(known: Int, online: Int)

    var status: String {
        switch self {
        case let .inactive(message), let .retrying(message): message
        case .opening: "Connecting to the Slipgates relay…"
        case .discovering: "Relay connected · Finding machines…"
        case .pendingApproval: "This device needs approval from a trusted device on your account."
        case .roster(0, _): "Relay connected · No machines found"
        case .roster(_, 0): "Relay connected · All machines offline"
        case let .roster(_, count): "Relay connected · \(count) \(count == 1 ? "machine" : "machines") online"
        }
    }

    var title: String {
        switch self {
        case .inactive: "Relay disconnected"
        case .opening: "Connecting to Slipgates"
        case .retrying: "Reconnecting to Slipgates"
        case .discovering: "Finding machines"
        case .pendingApproval: "Approval required"
        case .roster(0, _): "No machines found"
        case .roster(_, 0): "Machines offline"
        case .roster: "Connecting to machines"
        }
    }

    var guidance: String {
        switch self {
        case .roster(0, _): "Check that a host is running with the same GitHub account."
        case .roster(_, 0): "Your machines will appear here when they come online."
        case .roster: "Waiting for your machines to send their sessions."
        case .opening, .discovering: "Your GitHub account is signed in."
        default: status
        }
    }
}
