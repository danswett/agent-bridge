import AgentBridgeAppleCore
import SwiftUI

struct EarlierMessages: View {
    let host: HostStore
    let session: BridgeSession

    var body: some View {
        let source = ConversationHistory.Source(host: host, sessionID: session.id)
        Messages(host: host, session: session, source: source).id(source)
    }

    private struct Messages: View {
        let host: HostStore
        let session: BridgeSession
        let source: ConversationHistory.Source

        private struct Request {
            let id = UUID()
            var before: String?
        }

        private enum Status { case loading, ready, unavailable, missing, failed }
        @State private var history = ConversationHistory()
        @State private var request = Request()
        @State private var status = Status.loading

        var body: some View {
            VStack(alignment: .leading, spacing: 24) {
                header
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .frame(maxWidth: .infinity)
                ForEach(history.earlierTurns(for: session)) { turn in
                    VStack(alignment: .leading, spacing: 16) {
                        if let prompt = turn.prompt {
                            if let sender = turn.sender {
                                VStack(alignment: .leading, spacing: 5) {
                                    Text(verbatim: sender).font(.subheadline.bold()).foregroundStyle(.secondary)
                                    Text(verbatim: prompt).textSelection(.enabled)
                                }
                            } else {
                                VStack(alignment: .trailing, spacing: 6) {
                                    ConversationPrompt(message: DeliveryEnvelopeDisplay.text(prompt))
                                    if let at = turn.at {
                                        Text(at.formatted(date: .abbreviated, time: .shortened))
                                            .font(.caption).foregroundStyle(.secondary).padding(.trailing, 6)
                                    }
                                }
                            }
                        } else if turn.at == nil {
                            Text("Earlier \(session.agent.capitalized) response").foregroundStyle(.secondary)
                        } else {
                            Text("A turn here couldn’t be read.").foregroundStyle(.secondary)
                        }
                        ForEach(turn.parts) { part in
                            switch part.content {
                            case let .response(text):
                                if !text.isEmpty { BridgeMarkdown(text).textSelection(.enabled) }
                            case let .decision(outcome, question, answer):
                                VStack(alignment: .leading, spacing: 5) {
                                    Text(verbatim: outcome).font(.subheadline.bold()).foregroundStyle(.secondary)
                                    Text(verbatim: question)
                                    if let answer { Text(verbatim: answer).fontWeight(.medium) }
                                }
                                .textSelection(.enabled)
                            }
                        }
                        if turn.truncated || turn.parts.contains(where: \.truncated) {
                            Text("Cut short · see the machine").font(.caption).foregroundStyle(.secondary)
                        }
                    }
                }
            }
            .onChange(of: session.activity?["turn"]?.string) { request = Request() }
            .onChange(of: host.replyQueues[session.id]?.messages.map(\.state)) {
                host.reconcileQueue(session.id, history: history.turns)
            }
            .task(id: request.id) { await load(request) }
        }

        @ViewBuilder private var header: some View {
            switch status {
            case .loading: ProgressView("Loading earlier messages…").controlSize(.small)
            case .unavailable: Text("Earlier messages aren’t available from this machine.")
            case .missing: Text("This session is no longer on the machine.")
            case .failed:
                Button("Couldn’t load earlier messages. Try again") { request = Request(before: request.before) }
            case .ready:
                switch history.boundary {
                case let .earlier(cursor):
                    Button("Load earlier messages") { request = Request(before: cursor) }
                case let .start(at):
                    if history.turns.isEmpty, session.activity?["userMessage"] == nil {
                        Text("No messages yet")
                    } else {
                        Text("Start of session · \(at.formatted(date: .abbreviated, time: .shortened))")
                    }
                case .limited: Text("Start of available history")
                case nil: EmptyView()
                }
            }
        }

        private func load(_ page: Request) async {
            status = .loading
            do {
                var result = try await source.fetch(from: host, before: page.before)
                let restart = page.before != nil && result["stale"]?.bool == true
                if restart { result = try await source.fetch(from: host, before: nil) }
                guard page.id == request.id, !Task.isCancelled else { return }
                try history.merge(result, older: page.before != nil && !restart, restarted: restart)
                host.reconcileQueue(session.id, history: history.turns)
                status = .ready
            } catch {
                guard page.id == request.id, !Task.isCancelled else { return }
                switch error {
                case ConversationHistory.Failure.unavailable: status = .unavailable
                case ConversationHistory.Failure.missing: status = .missing
                default: status = .failed
                }
            }
        }
    }
}
