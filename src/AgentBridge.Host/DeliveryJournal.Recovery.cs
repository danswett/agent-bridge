using AgentBridge.Protocol;

namespace AgentBridge.Host;

public sealed partial class DeliveryJournal
{
    readonly Dictionary<(string, string), long> laneOrder = [];
    // The original enqueue of each pending typed item (#5934 migration TTL); a demotion keeps it, migration re-authenticates it.
    readonly Dictionary<(string, string), DeliveryJournalRecord> firstEnqueue = [];
    readonly Dictionary<string, SortedDictionary<long, DeliveryJournalRecord>> pendingBySession = new(StringComparer.Ordinal);
    readonly HashSet<Guid> unavailablePayloads = [];
    // #6414: the keys-marked handoff chain a restart returned to pending; recovery authenticates it with the body.
    readonly Dictionary<(string, string), List<DeliveryJournalRecord>> keysMarked = [];
    long position;

    static bool PossibleSend(DeliveryJournalRecord record) => record.State is "handoff" or "typed" or "unconfirmed";

    bool ReplayIdentity(DeliveryJournalRecord record)
    {
        try { return record.ReplayHmac is not null && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            Convert.FromBase64String(record.ReplayHmac), Mac(record with { ReplayHmac = null, ScratchHmac = null }, "typed-replay-identity-v1")); }
        catch (FormatException) { return false; }
    }

    internal void ReconcileHandoffs(IReadOnlyDictionary<Guid, DeliveryQueueItem> payloads)
    {
        lock (gate) { replayEvidence.RemoveWhere(r => PossibleSend(r) &&
            Guid.TryParseExact(r.Header.Id, "D", out var id) && payloads.TryGetValue(id, out var saved) &&
            Matches(r, DeliveryEnvelope.NormalizeBody(saved.Body))); }
    }

    internal DeliveryJournalRecord[] PendingRecords()
    {
        lock (gate) { return latest.Values.Where(record => record.State is "enqueued" or "demoted" or "promoted" && !Migrated(record.Header.Id))
            .OrderBy(record => laneOrder[(record.Session, record.Header.Id)]).ToArray(); }
    }

    internal DeliveryJournalRecord[] PendingRecords(string session)
    {
        lock (gate) { return pendingBySession.TryGetValue(session, out var pending) ? pending.Values.Where(r => !Migrated(r.Header.Id)).ToArray() : []; }
    }

    // A UUID a committed migration batch moved to (or held by) the mailbox (#5934) is never pending, queried or retried as typed.
    bool Migrated(string id) => mailbox.ContainsKey(id) || held.Contains(id);

    // Both replay and committed transitions replace the lane entry; demotion moves it to the tail.
    void SetLatest(DeliveryJournalRecord record)
    {
        if (terminals.TryGetValue(record.Header.Id, out var terminal) && record != terminal && record.State != "acked")
        { return; }
        var id = (record.Session, record.Header.Id);
        if (pendingBySession.TryGetValue(record.Session, out var pending) && laneOrder.TryGetValue(id, out var previous))
        { pending.Remove(previous); }
        latest[id] = record;
        laneOrder[id] = ++position;
        if (record.State == "enqueued") { firstEnqueue.TryAdd(id, record); }
        else if (record.State is not ("demoted" or "promoted")) { firstEnqueue.Remove(id); }
        if (record.State is "enqueued" or "demoted" or "promoted")
        {
            if (pending is null) { pendingBySession[record.Session] = pending = []; }
            pending.Add(position, record);
        }
        else if (pending is { Count: 0 }) { pendingBySession.Remove(record.Session); }
    }

    internal void PayloadUnavailable(Guid id)
    {
        lock (gate)
        {
            unavailablePayloads.Add(id);
            if (Find(id) is { State: "enqueued" or "demoted" or "promoted" } record)
            { unverified.Add((record.Session, record.Header.Id)); }
        }
    }

    // Recovered payloads must match the authenticated pre-handoff record. Any historical handoff
    // or drop stays inert, even if a later authentic record claims "enqueued" or "demoted".
    internal bool RecoverPending(string session, Guid request, string body, out DeliveryHeader? header)
    {
        lock (gate)
        {
            header = null;
            var key = (session, request.ToString("D"));
            if (Recoverable(key, request, body) is not { } record) { return false; }
            // A protected body authenticates pending delivery, never quarantined priority authority.
            unverified.Remove(key);
            replayed.Remove(key);
            handoffs.Remove(key);
            handoffHistory.Remove(key);
            keysMarked.Remove(key);
            header = record.Header;
            return true;
        }
    }

    // Caller holds the gate. A UUID moved to (or held by) the mailbox is never typed again.
    DeliveryJournalRecord? Recoverable((string, string) key, Guid request, string body)
    {
        var words = DeliveryEnvelope.NormalizeBody(body);
        if (Uncertain || terminals.ContainsKey(key.Item2) || unavailablePayloads.Contains(request) ||
            (handoffs.ContainsKey(key) || handoffHistory.Contains(key)) && !keysMarked.ContainsKey(key) || droppedHistory.Contains(key) ||
            Migrated(key.Item2) || !latest.TryGetValue(key, out var record) || record.State is not ("enqueued" or "demoted" or "promoted") ||
            unverified.Contains(key) && record.Header.N == 0 ||
            record.Capability is not null || record.PriorityReason is not null ||
            record.PriorityPrevious is not null || record.PriorityBinding is not null ||
            record.Header.Seq is not null || !Matches(record, words) ||
            keysMarked.TryGetValue(key, out var chain) &&
                (!chain.All(handoff => Matches(handoff, words)) || replayEvidence.Any(r => PossibleSend(r) && !Matches(r, words))))
        { return null; }
        return record;
    }
}
