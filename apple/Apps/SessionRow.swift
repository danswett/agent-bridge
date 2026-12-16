import AgentBridgeAppleCore
import SwiftUI

struct SessionRow: View {
    let entry: SessionEntry
    let pinned: Bool
    let unread: Bool

    private var session: BridgeSession { entry.session }

    var body: some View {
        #if os(macOS)
            HStack(spacing: 10) {
                Image(systemName: symbol)
                    .foregroundStyle(entry.needsYou ? .orange : session.status == "working" ? .blue : .secondary)
                    .accessibilityLabel(session.statusText)
                VStack(alignment: .leading, spacing: 3) {
                    Text(session.title)
                        .font(.system(size: 14, weight: unread ? .semibold : .regular))
                        .lineLimit(1)
                    HStack(spacing: 4) {
                        Text("\(entry.machineName) · \(session.agent.capitalized)")
                        if entry.ended { Text("· Ended") }
                        else if entry.host?.isLive == false { Text("· Offline") }
                        else { queueBadge }
                    }.font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
                Spacer(minLength: 0)
                if session.driver == "agent" {
                    Image(systemName: "diamond.fill").font(.caption).accessibilityLabel("Driven by an agent")
                }
                if unread {
                    Circle().fill(.tint).frame(width: 6, height: 6).accessibilityLabel("Unread")
                }
            }
            .padding(.vertical, 3)
            .help("\(session.title) · \(session.statusText)")
            .accessibilityElement(children: .combine)
        #else
            HStack(alignment: .top, spacing: 10) {
                Image(systemName: symbol)
                    .foregroundStyle(entry.needsYou ? .orange : session.status == "working" ? .blue : .secondary)
                    .frame(width: 18)
                    .accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 4) {
                    HStack(alignment: .firstTextBaseline, spacing: 6) {
                        Text(session.title).font(.headline).lineLimit(2)
                        Spacer(minLength: 0)
                        if pinned {
                            Image(systemName: "pin.fill").font(.caption).accessibilityLabel("Pinned")
                        }
                        if unread {
                            Circle().fill(.tint).frame(width: 7, height: 7).accessibilityLabel("Unread")
                        }
                    }
                    Text("\(session.agent.capitalized) · \(session.statusText)")
                        .font(.subheadline)
                    HStack(spacing: 6) {
                        Text(entry.machineName)
                        if entry.ended {
                            Text("Ended")
                        } else if entry.host?.isLive == false {
                            Text("Offline")
                        } else {
                            queueBadge
                        }
                    }.font(.caption).foregroundStyle(.secondary)
                    if session.driver == "agent" {
                        Label("Driven by an agent", systemImage: "diamond.fill")
                            .font(.caption).foregroundStyle(.purple)
                    }
                }
            }
            .padding(.vertical, 5)
            .accessibilityElement(children: .combine)
        #endif
    }

    @ViewBuilder private var queueBadge: some View {
        if let count = entry.host?.replyQueues[session.id]?.count ?? session.queueDeferral?.pendingCount, count > 0 {
            Label("\(count) queued", systemImage: "clock")
                .fixedSize().layoutPriority(1)
        }
    }

    private var symbol: String {
        if session.status == "ending" {
            return "circle.dotted"
        }
        if session.question != nil || session.status == "waiting" {
            return "exclamationmark.circle.fill"
        }
        if session.status == "working" {
            return "circle.dashed"
        }
        if session.backgroundAgents > 0 || session.backgroundShells > 0 {
            return "circle.hexagongrid"
        }
        return "circle"
    }
}
