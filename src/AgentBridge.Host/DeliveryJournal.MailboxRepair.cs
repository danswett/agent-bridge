using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// The person's repair of damaged mailbox history (#5895, design section 2). Damage stays host-wide because
// a rejected record's session is unauthenticated; a repair resumes new agent and system routes for one
// session. It binds a fingerprint of the rejected records it saw, in order: any other damage, including a
// restored, moved or reordered line, changes the fingerprint and voids every repair. Entries admitted
// before it stay held; nothing is revived.
public sealed partial class DeliveryJournal
{
    readonly Dictionary<string, string> repairs = new(StringComparer.Ordinal);
    string? damage;

    bool Damaged(string session) => mailboxDamaged && repairs.GetValueOrDefault(session) != damage;

    string Repaired() => repairs.Count(r => r.Value == damage).ToString(System.Globalization.CultureInfo.InvariantCulture);

    void Rejected(DeliveryJournalRecord r)
    {
        mailboxRejected++;
        damage = Convert.ToHexString(SHA256.HashData([.. Encoding.UTF8.GetBytes(damage ?? ""),
            .. JsonSerializer.SerializeToUtf8Bytes(r, ProtocolJson.Options)]));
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

    // A repair counts only against the exact rejected history replay has seen at its position; a stale one is ignored.
    void ReplayRepair(DeliveryJournalRecord r)
    {
        if (damage is not null && r.Mailbox!.Damage == damage) { repairs[r.Session] = damage; }
    }
}
