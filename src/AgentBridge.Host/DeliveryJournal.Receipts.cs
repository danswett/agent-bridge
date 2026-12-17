using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBridge.Host;

// #8018 (S1, Engineering's ruling): a receipt asked after the receiver's 150 s replay memory, or after a restart, could never be believed,
// because this journal binds a body only by HMAC and so had no digest to lend: every late ask answered lookup:unproven. The first record
// of a lite offer (the typed `enqueued`, or the mailbox's `mailboxed`) now keeps a keyed digest of the digest the sender signed, and a
// probe that names that digest is told so. Keyed and domain-separated as Binding and PageHash are, never a plain hash: a short
// message's digest can be guessed, and a copy of the journal must not confirm a guess. The request and session are in it, so a digest
// copied onto another record proves nothing there.
public sealed partial class DeliveryJournal
{
    const string ReceiptDomain = "lite-receipt-digest-v1";
    readonly Dictionary<(string Session, string Id), byte[]> receiptDigests = [];
    (string Session, string Id, string Keyed)? offering;

    // The lane names the signed digest of the offer it is about to admit, and the first record written for that request keeps it.
    // Called for every new admission, with null when the offer has none, so a refused offer's digest can never reach a later offer
    // that reuses its request id with another body.
    internal void OfferingReceipt(string session, string id, string? dataSha256)
    {
        lock (gate) { offering = dataSha256 is null ? null : (session, id, Convert.ToBase64String(ReceiptMac(session, id, dataSha256))); }
    }

    internal void OfferedReceipt(string session, string id)
    {
        lock (gate) { if (offering is { } o && o.Session == session && o.Id == id) { offering = null; } }
    }

    // Caller holds the gate.
    DeliveryJournalRecord WithReceipt(DeliveryJournalRecord record) =>
        offering is { } o && o.Session == record.Session && o.Id == record.Header.Id ? record with { ReceiptDigest = o.Keyed } : record;

    // Live and on replay. The first one kept for a request stands: its body never changes, and a migration to the mailbox keeps it.
    // A record written before this change has none, and an unreadable one is as good as none: both prove nothing.
    void RememberReceipt(DeliveryJournalRecord record)
    {
        if (record.ReceiptDigest is not { } kept) { return; }
        try { receiptDigests.TryAdd((record.Session, record.Header.Id), Convert.FromBase64String(kept)); }
        catch (FormatException) { }
    }

    // Whether the record this request was admitted with was made for the body whose signed digest the asker names.
    internal bool ReceiptProves(Guid request, string session, string dataSha256)
    {
        lock (gate)
        {
            var id = request.ToString("D");
            return receiptDigests.TryGetValue((session, id), out var kept) && CryptographicOperations.FixedTimeEquals(kept, ReceiptMac(session, id, dataSha256));
        }
    }

    byte[] ReceiptMac(string session, string id, string dataSha256) =>
        hmac.ComputeHash(StrictUtf8.GetBytes(JsonSerializer.Serialize(new[] { ReceiptDomain, session, id, dataSha256 })));
}
