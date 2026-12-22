import Foundation

public struct BridgeSession: Identifiable, Sendable, Equatable {
    public let id: String
    public let agent: String
    public let status: String
    public let originalTitle: String
    public let displayTitle: String?
    public var title: String { displayTitle ?? originalTitle }

    public let cwd: String?
    public let repository: String?
    public let branch: String?
    public let model: String?
    public let updatedAt: String?
    public let driver: String
    public let activity: JSONValue?
    public let question: JSONValue?
    public let queueDeferral: BridgeQueueDeferral?
    public let delegates: [BridgeDelegate]
    public let waitingOn: String?
    public let delegatesMore: Int

    public init?(json: JSONValue) {
        guard let id = json["id"]?.string, !id.isEmpty else { return nil }
        self.id = id
        let agent = json["agent"]?.string ?? "unknown"
        self.agent = ["copilot", "claude", "codex"].contains(agent) ? agent : "unknown"
        let status = json["status"]?.string ?? "idle"
        self.status = ["working", "waiting", "idle", "ending"].contains(status) ? status : "idle"
        cwd = json["cwd"]?.string
        originalTitle = [json["title"]?.string, cwd, id].compactMap(\.self).first { !$0.isEmpty } ?? id
        displayTitle = SessionTitle.read(json["displayTitle"])
        repository = json["repository"]?.string
        branch = json["branch"]?.string
        model = json["model"]?.string
        updatedAt = json["updatedAt"]?.string
        driver = json["driver"]?.string == "agent" ? "agent" : "person"
        activity = json["activity"]
        question = json["question"] == .null ? nil : json["question"]
        queueDeferral = BridgeQueueDeferral(json: json["queueDeferral"])
        var seen = Set<String>()
        delegates = (json["subagents"]?.array ?? []).compactMap(BridgeDelegate.init(json:)).filter { seen.insert($0.id).inserted }
        waitingOn = json["waitingOn"]?.string ?? question?["agent"]?.string
        let more = json["subagentsMore"]?.number ?? 0
        delegatesMore = more.isFinite ? Int(min(1_000_000, max(0, more))) : 0
    }

    /// A delegate's latest text must never replace the main agent's conversation.
    public var response: String? {
        ownText("response")
    }

    public var reasoning: String? {
        ownText("reasoning")
    }

    public var responseTruncated: Bool {
        if activity?["source"]?["response"]?.string?.isEmpty == false || activity?["response"]?.string?.isEmpty != false {
            return activity?["own"]?["responseTruncated"]?.bool ?? false
        }
        return activity?["responseTruncated"]?.bool ?? false
    }

    private func ownText(_ key: String) -> String? {
        let own = activity?["own"]?[key]?.string
        if activity?["source"]?[key]?.string?.isEmpty == false {
            return own
        }
        return activity?[key]?.string.flatMap { $0.isEmpty ? nil : $0 } ?? own
    }

    public var backgroundAgents: Int {
        count(activity?["background"]?["agents"])
    }

    public var backgroundShells: Int {
        count(activity?["background"]?["shells"])
    }

    private func count(_ value: JSONValue?) -> Int {
        guard let value = value?.number, value.isFinite, value > 0 else { return 0 }
        return Int(min(value, 1_000_000))
    }

    public var statusText: String {
        if status == "ending" {
            return "Ending session…"
        }
        if question != nil {
            if let waitingOn {
                let name = delegates.first { $0.id == waitingOn }.map { BridgeDelegateLabel.titled($0.name) } ?? "A delegate"
                return "\(name) asks"
            }
            return "Waiting on you"
        }
        if status == "working" {
            return "Working"
        }
        if status == "waiting" {
            return "Waiting on you"
        }
        if backgroundAgents > 0 {
            return "Delegating to \(backgroundAgents) \(backgroundAgents == 1 ? "agent" : "agents")"
        }
        if backgroundShells > 0 {
            return "\(backgroundShells) background \(backgroundShells == 1 ? "command" : "commands")"
        }
        return "Idle"
    }
}

/// Describes the session's queue, never the fate of an individual reply.
public struct BridgeQueueDeferral: Equatable, Sendable {
    public enum Reason: String, Sendable {
        case busy, composerNotEmpty, other, unknown
        case composerUnverified = "composer-unverified"
        case foreignDraft = "foreign-draft"
        case doorbellParked = "doorbell-parked"
    }

    public let reason: Reason
    public let pendingCount: Int?
    public let oldestAgeSeconds: Int?
    private let laneError: Reason?

    public init?(json: JSONValue?) {
        guard case let .object(fields) = json else { return nil }
        reason = fields["reason"]?.string.flatMap(Reason.init(rawValue:)) ?? .unknown
        switch fields["laneError"]?.string {
        case "composer-unverified": laneError = .composerUnverified
        case "foreign-draft": laneError = .foreignDraft
        default: laneError = nil
        }
        pendingCount = Self.count(fields["pendingCount"])
        oldestAgeSeconds = Self.count(fields["oldestAgeSeconds"])
    }

    private static func count(_ value: JSONValue?) -> Int? {
        guard let number = value?.number, number >= 0 else { return nil }
        return Int(exactly: number)
    }

    public var advice: String {
        // A parked mailbox notification also sets composer-unverified, even
        // when the missing confirmation has nothing to do with a draft.
        if reason == .doorbellParked {
            return "The host is waiting for mailbox confirmation. Check the session on the machine before sending again."
        }
        switch laneError ?? reason {
        case .composerNotEmpty, .foreignDraft:
            return "The input box on the machine contains text. Save any existing draft before clearing it."
        case .composerUnverified:
            return "The host can’t verify the input box. Check it on the machine and save any existing draft before clearing it."
        case .busy:
            return "The session is busy. The host will wait until it can safely enter the message."
        case .other:
            return "The host can’t tell whether the session is ready. Check the agent window on the machine."
        default:
            return "Delivery is paused. Check the session on the machine before sending again."
        }
    }
}
