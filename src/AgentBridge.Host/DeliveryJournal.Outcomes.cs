using System.Security.Cryptography;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed record DeliveryTerminalOutcome(string Request, string Outcome, DateTimeOffset At, string? Code);

public sealed partial class DeliveryJournal
{
    readonly Dictionary<string, DeliveryJournalRecord> terminals = new(StringComparer.Ordinal);

    // Handed to an adopted session's inbox (InboxAdoption): custody moved there, so it is not a terminal outcome for its sender.
    internal bool HandedToInbox(Guid request) { lock (gate) { return terminals.TryGetValue(request.ToString("D"), out var r) && r is { State: "dropped", Reason: DeliveryLaneScheduler.Inbox }; } }

    static bool SentBy(DeliveryJournalRecord record, DeliverySender sender) =>
        record.Header.From.Split(" (", StringSplitOptions.None)[0] == new DeliverySender(sender.Id, Owner: sender.Owner).From;

    // Whether the restart sweep may drop a routed body the journal has finished with. Never while the UUID has a possible send that
    // is replay evidence: Recoverable refuses keys-marked recovery of every UUID until that body reconciles it, at each restart.
    // Otherwise any authenticated terminal: Query and a re-offer answer from it, as for delivered. Or history whose last record is
    // older than `before` and authenticates this body: a terminal state without TerminalHmac (pre-#6428), whose evidence a body never
    // clears since only a recovered UUID leaves `replayed`, or a possible send with its own replay identity.
    internal bool Spent(Guid request, string target, DeliverySender sender, string body, DateTimeOffset before)
    {
        lock (gate)
        {
            var id = request.ToString("D");
            if (sendEvidence.Contains((target, id))) { return false; }
            if (terminals.TryGetValue(id, out var terminal)) { return terminal.Session == target && SentBy(terminal, sender); }
            return latest.TryGetValue((target, id), out var record) && SentBy(record, sender) && record.RecordedAt < before &&
                (record.State is "delivered" or "dropped" or "refused" || PossibleSend(record) && ReplayIdentity(record)) &&
                Matches(record, DeliveryEnvelope.NormalizeBody(body));
        }
    }

    void Evidence(DeliveryJournalRecord record)
    {
        replayEvidence.Add(record);
        if (PossibleSend(record)) { sendEvidence.Add((record.Session, record.Header.Id)); }
    }

    internal DeliveryTerminalOutcome? Terminal(Guid request, string target, DeliverySender sender)
    {
        lock (gate)
        {
            if (!terminals.TryGetValue(request.ToString("D"), out var record) || record.Session != target || !SentBy(record, sender) ||
                record is { State: "dropped", Reason: DeliveryLaneScheduler.Inbox })
            { return null; }
            var outcome = record.State == "delivered" ? "delivered" : record.Reason == "targetEnded" ? "targetEnded" : "refused";
            var code = outcome != "refused" ? null : record.Reason switch
            {
                "revoked authority" => "revokedAuthority",
                "restart: pending payload unavailable" => "pendingPayloadUnavailable",
                "noDispatcher" or "revokedAuthority" or "authorityChanged" or "laneStopped" or
                "invalidDurableBinding" or "queueUnavailable" or "priorityRefused" or "tooLargeToVerify" or DeliveryLaneScheduler.Discarded => record.Reason,
                _ => "deliveryDropped",
            };
            return new(record.Header.Id, outcome, record.RecordedAt, code);
        }
    }

    // The existing body MAC remains verifiable with a recovered payload. This second, domain-separated
    // MAC authenticates the terminal metadata (including that body MAC) without retaining the payload.
    byte[] TerminalMac(DeliveryJournalRecord record) => Mac(record with { TerminalHmac = null, ScratchHmac = null }, "terminal-outcome-v1");

    void RememberTerminal(DeliveryJournalRecord record)
    {
        if (record.TerminalHmac is null) { return; }
        bool valid;
        try { valid = CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(record.TerminalHmac), TerminalMac(record)); }
        catch (FormatException) { valid = false; }
        if (!valid || record.State is not ("delivered" or "dropped" or "refused"))
        { throw new InvalidDataException("Delivery terminal evidence cannot be authenticated."); }
        terminals.TryAdd(record.Header.Id, record);
    }
}
