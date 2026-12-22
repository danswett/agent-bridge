import AgentBridgeAppleCore
import Foundation

/// The transcript only lives in the detail view for one connection and session.
struct ConversationHistory {
    struct Source: Hashable {
        let hostID: String
        let instance: String
        let connection: UUID
        let sessionID: String

        @MainActor init(host: HostStore, sessionID: String) {
            hostID = host.id
            instance = host.instance
            connection = host.connectionID
            self.sessionID = sessionID
        }

        @MainActor func matches(_ host: HostStore) -> Bool {
            host.id == hostID && host.instance == instance && host.connectionID == connection
                && host.can("sessions.history") && host.sessions.contains { $0.id == sessionID }
        }

        @MainActor func fetch(from host: HostStore, before: String?) async throws -> JSONValue {
            try Task.checkCancellation()
            var data: [String: JSONValue] = ["id": .string(sessionID), "limit": .number(20)]
            if let before { data["before"] = .string(before) }
            // Cancelling a view must not cancel a read on the shared transport.
            let result = try await Task { @MainActor in
                guard matches(host) else { throw Failure.missing }
                return try await host.call("session.history", data: data, onlyOn: connection, onlyTo: instance)
            }.value
            try Task.checkCancellation()
            guard matches(host) else { throw Failure.missing }
            return result
        }
    }

    enum Failure: Error, Equatable { case missing, unavailable, invalid }
    enum Boundary: Equatable { case earlier(String), start(Date), limited }
    struct Part: Identifiable {
        enum Content: Equatable {
            case response(String)
            case decision(outcome: String, question: String, answer: String?)
        }

        let id: String
        let content: Content
        let truncated: Bool

        static func parse(_ raw: JSONValue) -> Part? {
            guard let id = identifier(raw["id"]) else { return nil }
            var truncated = raw["truncated"]?.bool == true
            let content: Content
            switch raw["kind"]?.string {
            case "response":
                guard let text = raw["text"]?.string, text.utf8.count <= 16384 else { return nil }
                content = .response(text)
            case "question":
                guard let value = raw["question"], let question = BridgeQuestion(json: value),
                      let kind = value["kind"]?.string, kind == "form" || kind == "approval",
                      !question.message.isEmpty, question.message.utf8.count <= 8192 else { return nil }
                let outcome = raw["outcome"]?.string
                let label = switch (kind, outcome) {
                case ("approval", "approved"): "Approved"
                case ("approval", "denied"): "Denied"
                case ("form", "answered"): "Answered"
                case (_, "cancelled"): "Cancelled"
                default: "Outcome unknown"
                }
                let answer = kind == "form" && outcome == "answered" ? raw["answer"]?.string : nil
                content = .decision(outcome: question.agent == nil ? label : "Delegate · \(label)",
                                    question: question.message, answer: answer.flatMap { $0.utf8.count <= 2048 ? $0 : nil })
                truncated = truncated || question.truncated
            default: return nil
            }
            return Part(id: id, content: content, truncated: truncated)
        }
    }

    struct Turn: Identifiable {
        let id: String
        let at: Date?
        let prompt: String?
        let sender: String?
        var parts: [Part]
        let truncated: Bool

        static func parse(_ raw: JSONValue) -> Turn? {
            guard let id = identifier(raw["id"]), let at = SessionPresentation.date(raw["at"]?.string) else { return nil }
            if raw["unreadable"]?.bool == true {
                return Turn(id: id, at: at, prompt: nil, sender: nil, parts: [], truncated: false)
            }
            guard raw["kind"] == nil || raw["kind"]?.string != nil,
                  let prompt = raw["prompt"], let text = prompt["text"]?.string, text.utf8.count <= 8192,
                  prompt["from"] == nil || prompt["from"]?.string != nil else { return nil }
            let sender = ConversationHistory.sender(from: prompt["from"], kind: raw["kind"]?.string)
            var seen = Set<String>()
            let parts = (raw["parts"]?.array ?? []).compactMap(Part.parse).filter { seen.insert($0.id).inserted }
            return Turn(id: id, at: at, prompt: text, sender: sender, parts: parts,
                        truncated: raw["truncated"]?.bool == true || prompt["truncated"]?.bool == true)
        }
    }

    /// Only personal prompts belong in the "You" bubble, including on hosts
    /// that predate the optional sender field.
    static func sender(from value: JSONValue?, kind: String? = nil) -> String? {
        guard value == nil || value?.string != nil else { return "Other sender" }
        return switch (kind, value?.string) {
        case ("notification", _), (_, "notification"): "Notification"
        case ("scheduled", _), (_, "schedule"): "Scheduled prompt"
        case (_, "agent"): "Sent by an agent"
        case (nil, nil), (nil, "person"), ("user", nil), ("user", "person"): nil
        default: "Other sender"
        }
    }

    private static func identifier(_ value: JSONValue?) -> String? {
        guard let id = value?.string, !id.isEmpty, id.utf8.count <= 64 else { return nil }
        return id
    }

    private(set) var turns: [Turn] = []
    private(set) var boundary: Boundary?

    mutating func merge(_ result: JSONValue, older: Bool, restarted: Bool = false) throws {
        if result["missing"]?.bool == true { throw Failure.missing }
        if result["unavailable"] != nil { throw Failure.unavailable }
        guard let values = result["turns"]?.array, values.count <= 20 else { throw Failure.invalid }
        let edge: Boundary
        if let cursor = result["before"] {
            guard let token = cursor.string, !token.isEmpty, token.utf8.count <= 256,
                  result["start"] == nil, !values.isEmpty else { throw Failure.invalid }
            edge = .earlier(token)
        } else if result["start"]?["limited"]?.bool == true {
            edge = .limited
        } else if let at = SessionPresentation.date(result["start"]?["at"]?.string) {
            edge = .start(at)
        } else {
            throw Failure.invalid
        }

        var seen = Set<String>()
        let page = values.compactMap(Turn.parse).filter { seen.insert($0.id).inserted }
        // A newest-page refresh must not replace the cursor of an older page already loaded.
        if older || restarted || turns.isEmpty || seen.contains(turns[0].id) { boundary = edge }
        var additions: [Turn] = []
        for turn in page {
            if let index = turns.firstIndex(where: { $0.id == turn.id }) {
                turns[index] = turn
            } else {
                additions.append(turn)
            }
        }
        turns.insert(contentsOf: additions, at: older ? 0 : turns.count)
        if turns.count > 500 {
            turns = Array(turns.suffix(500))
            boundary = .limited
        } else if turns.count == 500, case .earlier = boundary {
            boundary = .limited
        }
    }

    /// The next prompt can arrive before its reply. Keep the previous reply above
    /// that prompt even if the host has not returned its history page yet.
    func earlierTurns(for session: BridgeSession) -> [Turn] {
        let current = session.activity?["turn"]?.string
        var earlier = turns.filter { $0.id != current }
        guard let current, let previous = Self.identifier(session.activity?["responseTurn"]), previous != current,
              session.response != nil || session.responseTruncated else { return earlier }
        let id = Self.identifier(session.activity?["responseId"])
        let reply = Part(id: id ?? "", content: .response(session.response ?? ""), truncated: session.responseTruncated)
        guard let index = earlier.firstIndex(where: { $0.id == previous }) else {
            earlier.append(Turn(id: previous, at: nil, prompt: nil, sender: nil, parts: [reply], truncated: false))
            return earlier
        }
        let parts = earlier[index].parts
        if let slot = parts.lastIndex(where: { part in
            guard case .response = part.content else { return false }
            return id == nil || part.id == id
        }) {
            if id != nil, !reply.truncated || parts[slot].truncated {
                earlier[index].parts[slot] = reply
            }
        } else if !parts.contains(where: { $0.id == reply.id }) {
            earlier[index].parts.append(reply)
        }
        return earlier
    }
}
