using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// The person's repair of damaged mailbox history (#5895, design section 2). Damage stays host-wide because
// a rejected record's session is unauthenticated; a repair resumes new agent and system routes for one
// session. It binds a fingerprint of all mailbox history replay read up to the last rejected record: every
// record, its order and each rejection's position. Any other damage, including a restored, moved, replaced or
// reordered line, changes the fingerprint and voids every repair. Entries admitted before it stay held;
// nothing is revived.
public sealed partial class DeliveryJournal
{
    readonly Dictionary<string, string> repairs = new(StringComparer.Ordinal);
    string? damage;
    byte[] history = [];

    bool Damaged(string session) => mailboxDamaged && repairs.GetValueOrDefault(session) != damage;

    string Repaired() => repairs.Count(r => r.Value == damage).ToString(System.Globalization.CultureInfo.InvariantCulture);

    // Replay chains every mailbox record, an authentic one by its MAC and any other by its bytes, so the chain at a
    // rejection binds the members and framing of a failed batch and everything before it. A stamp equal to the final
    // fingerprint was therefore made after the last rejected record: a fingerprint cannot cover the record it stamps.
    void Chain(DeliveryJournalRecord r, bool authentic) => history = SHA256.HashData([.. history,
        .. authentic ? Convert.FromBase64String(r.TerminalHmac!) : JsonSerializer.SerializeToUtf8Bytes(r, ProtocolJson.Options)]);

    void Rejected()
    {
        mailboxRejected++;
        damage = Convert.ToHexString(history);
    }

    // False when the session has no damage to repair. Person-only: callers gate it on the person principal.
    internal bool RepairMailbox(string session)
    {
        lock (gate)
        {
            if (Uncertain) { throw new InvalidOperationException("Delivery journal is uncertain; no mailbox repair."); }
            if (!Damaged(session)) { return false; }
            AppendMailbox(Sealed(session, new DeliveryHeader("system", Guid.NewGuid().ToString("D"), null, Now(), "normal",
                mailboxRejected), "repaired", "", new("mailbox", Damage: damage)));
            repairs[session] = damage!;
            return true;
        }
    }

    // A repair counts only against the exact rejected history replay has seen at its position; ReplayMailbox rejects any other.
    void ReplayRepair(DeliveryJournalRecord r)
    {
        if (damage is not null && r.Mailbox!.Damage == damage) { repairs[r.Session] = damage; }
    }
}

// Damage quarantine refused a route: an admission refusal, never a journal failure, so no caller latches uncertainty.
internal sealed class MailboxDamagedException() : InvalidOperationException("Damaged mailbox history refuses this route.");
