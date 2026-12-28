import Foundation

/// The input box a reply was refused for (#804, v1-sessions.md "Clear and send"). It is shown as the host read it; it is
/// offered for clearing only when everything about it is as the host writes it, and the box signed is the box shown.
public struct BridgeReplyBox: Sendable, Equatable {
    public static let capability = "sessions.replyClear"
    public let text: String
    public let marks: [BridgeEscaped.Mark]
    public let truncated: Bool
    public let digest: String?
    public let clearable: Bool

    /// A refused reply's `input`, or nil when there is none to show.
    public static func input(_ result: JSONValue?) -> Self? { read(result?["input"], offered: true) }

    /// What a confirmed clear deleted from the box, even when the reply itself was then refused.
    public static func cleared(_ result: JSONValue?) -> Self? { read(result?["cleared"], offered: false) }

    private static func read(_ json: JSONValue?, offered: Bool) -> Self? {
        guard let json, let text = json["text"]?.string else { return nil }
        let marks = BridgeEscaped.marks(json["marks"]).flatMap { BridgeEscaped.exact($0, in: text) ? $0 : nil }
        let digest = json["digest"]?.string.flatMap { value in
            value.utf8.count == 64 && value.utf8.allSatisfy { (48 ... 57).contains($0) || (97 ... 102).contains($0) } ? value : nil
        }
        let clearable = offered && json["clearable"]?.bool == true && json["mode"]?.string == "text" && digest != nil && marks != nil
        return Self(text: text, marks: marks ?? [], truncated: json["truncated"]?.bool ?? true, digest: digest, clearable: clearable)
    }

    /// Signs the clear of this box onto the reply's own request. Nothing is signed unless the words shown are the whole box
    /// the host named: a truncated box or a digest that is not the shown text's cannot be confirmed from here.
    public func clearAndSend(sessionID: String, text reply: String, capabilities: Set<String>, machinePublicKey: Data,
                             signerPrivateKey: Data, requestID: UUID = UUID(), now: Date = Date()) throws -> BridgeOperation
    {
        try BridgeOperationValidation.require(Self.capability, in: capabilities)
        guard clearable, !truncated, let digest, BridgeEscaped.digest(text) == digest else {
            throw BridgeOperationError("The box reads differently than it was shown; nothing was signed.")
        }
        let clear = try BridgeSignedCommand.sign(action: .replyClear, targetMachinePublicKey: machinePublicKey, targetSession: sessionID,
                                                 to: BridgeSignedCommand.deviceID(machinePublicKey), signerPrivateKey: signerPrivateKey,
                                                 requestID: requestID, now: now, shown: digest)
        return try BridgeSessionOperations.reply(sessionID: sessionID, text: reply, hasQuestion: false, capabilities: capabilities,
                                                 requestID: requestID, clear: clear)
    }
}

/// How long a mutation may be retried, and whether a retried receipt settles it (#865).
public enum BridgeMutationRetry {
    /// A signed command (a clear, a trust answer) is retried only well inside its five-minute signature, so a replay is
    /// never the host refusing an expired signature; a transfer gets its long upload window, everything else nine minutes.
    public static func limit(op: String, data: [String: JSONValue]) -> Duration {
        if data["clear"] != nil || op == "launch.trust.answer" { return .seconds(4 * 60) }
        return data["transfer"] == nil ? .seconds(9 * 60) : .seconds(20 * 60)
    }

    /// A retried clear the host refuses may be refusing its own replay of a send that already happened, so the attempt
    /// stays uncertain and the repeat warning stays, rather than reading as a clean refusal. A refusal that says what the
    /// clear deleted is the host's own receipt (the box was cleared, then the send refused), so it settles and is shown.
    public static func settles(op: String, data: [String: JSONValue], result: JSONValue, isRetry: Bool) -> Bool {
        !(isRetry && op == "session.reply" && data["clear"] != nil && result["outcome"]?.string == "refused")
            || BridgeReplyBox.cleared(result) != nil
    }
}
