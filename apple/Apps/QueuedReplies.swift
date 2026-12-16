import AgentBridgeAppleCore
import SwiftUI

struct QueuedReplies: View {
    let host: HostStore
    let session: BridgeSession
    let ended: Bool

    @Environment(\.scenePhase) private var phase
    @State private var reload = UUID()
    @State private var reading: UUID?
    @State private var unavailable: UUID?

    private struct Watch: Equatable {
        let session: String
        let connection: UUID
        let active: Bool
        let request: UUID?
        let signal: BridgeQueueDeferral?
        let reload: UUID
    }

    private var queue: ReplyQueue { host.replyQueues[session.id] ?? ReplyQueue() }
    private var online: Bool { host.isLive && !ended }
    private var count: Int? { queue.count ?? session.queueDeferral?.pendingCount }

    var body: some View {
        let watch = Watch(session: session.id, connection: host.connectionID,
                          active: online && phase == .active, request: queue.lastAccepted,
                          signal: session.queueDeferral, reload: reload)
        VStack(alignment: .trailing, spacing: 14) {
            if !queue.messages.isEmpty || (count ?? 0) > 0 {
                status
                ForEach(queue.messages) { message in
                    bubble(message)
                }
            }
        }
        .frame(maxWidth: .infinity, alignment: .trailing)
        .task(id: watch) {
            guard watch.active, session.agent == "copilot" || watch.request != nil ||
                watch.signal != nil || queue.needsRefresh else { return }
            // The host publishes deferrals, but the queue itself is a paged read.
            // Poll only a visible backlog. A failed read waits for a manual refresh
            // or a new session event, avoiding repeated timeouts on older hosts.
            var seconds = 5
            while !Task.isCancelled {
                await host.refreshQueue(session: session.id)
                guard let current = host.replyQueues[session.id], current.checkedAt != nil,
                      current.needsRefresh, host.connectionID == watch.connection else { return }
                do { try await Task.sleep(for: .seconds(seconds)) } catch { return }
                seconds = min(seconds * 2, 30)
            }
        }
    }

    private var status: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack {
                if online, let count, count > 0 {
                    Label("\(count) queued on \(host.name)", systemImage: "clock")
                } else {
                    Label("Message status", systemImage: "clock")
                }
                Spacer(minLength: 4)
                if online {
                    Button("Refresh queue", systemImage: "arrow.clockwise") { reload = UUID() }
                        .labelStyle(.iconOnly).buttonStyle(.glass).help("Refresh queue")
                        .accessibilityIdentifier("conversation.queue.refresh")
                }
            }
            .font(.subheadline.weight(.medium))
            if !online {
                Text(ended ? "Session ended. Showing the last known status." : "Offline. Showing the last known status.")
            } else {
                if (count ?? 0) > 0 || queue.messages.contains(where: { $0.state == .pending }) {
                    let deferral = queue.deferral ?? session.queueDeferral
                    Text(deferral?.advice ??
                        "Waiting for the agent. Check the input box on \(host.name) before sending again.")
                    if deferral == nil, let oldest = queue.messages.filter({ $0.state == .pending }).map(\.date).min(),
                       oldest.timeIntervalSinceNow < -120
                    {
                        Text("On Windows, open Slipgates → Settings → Host log → Refresh to check for delivery errors.")
                            .font(.caption)
                    }
                }
                if let note = queue.note, queue.messages.contains(where: { $0.state != .inbox }) || (count ?? 0) > 0 {
                    Text(note)
                }
            }
        }
        .font(.callout).foregroundStyle(.secondary)
        .fixedSize(horizontal: false, vertical: true)
    }

    private func bubble(_ message: ReplyQueue.Message) -> some View {
        VStack(alignment: .trailing, spacing: 5) {
            if message.preview {
                HStack {
                    Text("Queue preview").foregroundStyle(.secondary)
                    if online, message.state == .pending {
                        Button(reading == message.id ? "Loading…" : "Show full message") {
                            reading = message.id
                            unavailable = nil
                            Task {
                                defer { reading = nil }
                                do { try await host.expandQueuedMessage(message.id, session: session.id) }
                                catch { unavailable = message.id }
                            }
                        }
                        .buttonStyle(.borderless)
                        .disabled(reading != nil)
                    }
                }.font(.caption)
                if unavailable == message.id {
                    Text("The machine couldn’t return the full message. Refresh the queue to check its status.")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
            let text = message.text.isEmpty ? (message.preview ? "Preview unavailable" : "Attachment") : message.text
            Text(verbatim: text)
                .textSelection(.enabled)
                .accessibilityLabel("Queued message, \(text)")
                .accessibilityIdentifier("conversation.queued.message")
                .padding(.horizontal, 16).padding(.vertical, 11)
                .background(.tint.opacity(0.08), in: .rect(cornerRadius: 20))
            ViewThatFits(in: .horizontal) {
                HStack(spacing: 8) { caption(message) }
                VStack(alignment: .trailing, spacing: 4) { caption(message) }
            }
            .font(.caption).foregroundStyle(.secondary)
        }
        .frame(maxWidth: 590, alignment: .trailing)
        .padding(.leading, 24)
    }

    @ViewBuilder private func caption(_ message: ReplyQueue.Message) -> some View {
        switch message.state {
        case .pending: Text("Queued · Waiting for the session")
        case .inbox: Text("Accepted into the session inbox")
        case .unknown: Text("Last seen in queue · Status unavailable")
        case .left: Text("No longer queued · Check the conversation")
        }
        Text(message.date, style: .relative)
        if message.state != .pending {
            Button("Hide copy") { host.dismissQueueCopy(message.id, session: session.id) }
                .buttonStyle(.borderless)
                .accessibilityHint("Hides this local copy only.")
        }
    }
}
