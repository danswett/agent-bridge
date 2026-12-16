import AgentBridgeAppleCore
import Foundation

/// Kept on the authenticated host, independently of the selected view or the
/// latest action slot. No prompt text goes into preferences or widget storage.
struct ReplyQueue {
    struct Message: Identifiable, Equatable {
        enum State { case pending, inbox, unknown, left }
        let id: UUID
        var text: String
        let date: Date
        var preview: Bool
        var state: State
    }

    struct Snapshot {
        var messages: [Message] = []
        var count: Int?
        var next: String?
        var complete = false
        var deferral: BridgeQueueDeferral?
        private var durable = true
        private var cursors = Set<String>()
        private var seen = Set<UUID>()

        /// A handoff removes the row before typing. Only a complete, durable
        /// list can even tell us it left the queue, never that it arrived.
        mutating func append(_ raw: JSONValue, sessionID: String) throws {
            guard raw["id"]?.string == sessionID, let page = raw["queue"], page["available"]?.bool == true,
                  let total = page["count"]?.number.flatMap(Int.init(exactly:)), total >= 0,
                  count == nil || total == count, let rows = page["messages"]?.array, rows.count <= 20,
                  rows.count <= total - messages.count else { throw RelayError.invalidMessage }
            if count == nil { deferral = BridgeQueueDeferral(json: raw["queueDeferral"]) }
            count = total
            durable = durable && page["durable"]?.bool == true
            for row in rows {
                guard let id = row["request"]?.string.flatMap(UUID.init(uuidString:)), seen.insert(id).inserted,
                      let date = SessionPresentation.date(row["queuedAt"]?.string),
                      let text = row["preview"]?.string, text.utf8.count <= 160 else { throw RelayError.invalidMessage }
                messages.append(Message(id: id, text: text, date: date, preview: true, state: .pending))
            }
            next = nil
            if page["truncated"]?.bool == true, let cursor = page["next"]?.string {
                guard !rows.isEmpty, !cursor.isEmpty, cursor.utf8.count <= 256, cursors.insert(cursor).inserted,
                      messages.count < total else { throw RelayError.invalidMessage }
                next = cursor
            }
            complete = durable && messages.count == total && page["truncated"]?.bool == false && page["next"] == nil
        }
    }

    private(set) var messages: [Message] = []
    private(set) var lastAccepted: UUID?
    private(set) var count: Int?
    private(set) var deferral: BridgeQueueDeferral?
    private(set) var note: String?
    private(set) var checkedAt: Date?
    var needsRefresh: Bool {
        (count ?? 0) > 0 || messages.contains { $0.state == .pending || $0.state == .unknown }
    }

    mutating func accept(id: UUID, text: String, inbox: Bool, at: Date = .now) {
        // A concurrent queue read may already have found the host preview.
        messages.removeAll { $0.id == id }
        lastAccepted = id
        count = nil
        messages.append(Message(id: id, text: text, date: at, preview: false, state: inbox ? .inbox : .pending))
        trim()
    }

    mutating func refresh(_ snapshot: Snapshot?) {
        let pending = snapshot?.messages ?? []
        let ids = Set(pending.map(\.id))
        let existing = Set(messages.map(\.id))
        for index in messages.indices where messages[index].state != .inbox {
            if ids.contains(messages[index].id) {
                messages[index].state = .pending
            } else if messages[index].state != .left {
                messages[index].state = snapshot?.complete == true ? .left : .unknown
            }
        }
        messages += pending.filter { !existing.contains($0.id) }
        count = snapshot?.count
        deferral = snapshot?.deferral
        checkedAt = snapshot == nil ? nil : .now
        if let snapshot {
            note = snapshot.complete ? nil : "The machine returned a partial queue. Other messages may still be waiting."
        } else {
            note = "Couldn’t verify the queue. Check the conversation before sending again."
        }
        trim()
    }

    /// Suppress a second copy only when the conversation itself shows this
    /// exact owner envelope and body. Display metadata is never a receipt.
    mutating func matchPrompt(_ raw: String) {
        let bodies = DeliveryEnvelopeDisplay.ownerMessages(raw)
        guard !bodies.isEmpty else { return }
        messages.removeAll { message in
            guard message.state != .pending, let body = bodies[message.id] else { return false }
            let copy = DeliveryEnvelopeDisplay.normalized(message.text)
            return message.preview ? !copy.isEmpty && body.hasPrefix(copy) : body == copy
        }
    }

    mutating func dismiss(_ id: UUID) {
        messages.removeAll { $0.id == id && ($0.state == .left || $0.state == .inbox || $0.state == .unknown) }
    }

    /// Older hosts can ignore queueRequest and send the ordinary first page.
    /// Never substitute another row or treat a preview as a full message.
    mutating func expand(_ raw: JSONValue, session: String, request: UUID) throws {
        guard raw["id"]?.string == session, let page = raw["queue"], page["available"]?.bool == true,
              page["truncated"]?.bool == false, page["next"] == nil,
              let rows = page["messages"]?.array, rows.count == 1, let row = rows.first,
              row["request"]?.string.flatMap(UUID.init(uuidString:)) == request,
              let text = row["text"]?.string, !text.isEmpty, text.utf8.count <= 8192,
              let index = messages.firstIndex(where: { $0.id == request && $0.preview && $0.state == .pending })
        else { throw RelayError.invalidMessage }
        messages[index].text = text
        messages[index].preview = false
    }

    private mutating func trim() {
        if messages.count > 100 {
            messages.removeAll { $0.state == .left }
        }
        while messages.count > 100 {
            messages.remove(at: messages.firstIndex(where: \.preview) ?? 0)
        }
    }
}
