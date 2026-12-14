using System.Text.Json;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// S9b (#5578, O3 items 4-5, as Engineering ruled): the target host's session outcomes for the relay messages it acknowledged.
// A file per request, written before any report, holds what the host owes the relay and the level the relay last committed.
// Each pass derives the report from the durable delivery journal, so a lost report or a restart repeats it safely, and a
// damaged or forged file can only skip or repeat a report, never invent one. Reporting never re-types or reoffers anything.
internal sealed class RelayMessageOutcomeOutbox(string folder, Action<string> log)
{
    internal delegate Task<(string? State, string? Error)> Report(Guid request, string session, string outcome, string? reason, CancellationToken ct);
    // Ended (S13): owed failed target-ended for a delivery never handed to the lane, while its target's ended evidence holds.
    // Sent: a failure went out once, so it is sent again whatever the evidence says later. DoneAt: answered; kept as the request's
    // fence for a week, so a stale reoffer of a returning session is never handed to the lane.
    sealed record Tracked(Guid Request, string Session, string Principal, string? Committed, bool Ended = false, bool Sent = false,
        DateTimeOffset? DoneAt = null);
    static readonly TimeSpan Tombstone = TimeSpan.FromDays(7);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly string root = PrivateFolder.Ensure(Path.Combine(folder, "relay-message-outcomes"),
        "the relay outcome outbox", "no relay message session outcome is reported");
    readonly SemaphoreSlim pass = new(1, 1);

    // Called once the relay has committed the host's acknowledgement; an existing record (a reoffer's) is kept as it is.
    internal void Track(Guid request, string session, string principal)
    {
        if (!File.Exists(FileOf(request))) { Save(new(request, session, principal, null)); }
        else if (Read(FileOf(request)) is { Ended: true } owed) { Save(owed with { Ended = false }); }
    }

    // S13: whether this request is owed failed target-ended. Such a request is never handed to the lane, so no reoffer can race the report.
    internal bool OwesEnded(Guid request) => File.Exists(FileOf(request)) && Read(FileOf(request)) is { Ended: true };

    // S13: a delivery the lane could not take because its exact target session has ended (RelayMessageTargetResolver).
    internal void TrackEnded(Guid request, string session, string principal)
    {
        if (!File.Exists(FileOf(request))) { Save(new(request, session, principal, null, Ended: true)); }
    }

    // The journal refuses a drop or refusal after any handoff, so only those prove that nothing could have been sent. Typing it
    // could not confirm, and a record it no longer has or cannot trust, are uncertain: never offered as safe to resend.
    internal static (string Outcome, string? Reason)? Map(DeliveryOfferStatus? status) => status switch
    {
        { State: DeliveryOfferState.Delivered } => ("delivered", null),
        { State: DeliveryOfferState.Unconfirmed } => ("uncertain", null),
        { State: DeliveryOfferState.Refused, Code: "unknownRequest" or "requestReused" or "mailbox-damaged" } => ("uncertain", null),
        // A mailbox page can be read before its commit, and the read is not journaled: its drop never proves no delivery.
        { State: DeliveryOfferState.Dropped or DeliveryOfferState.Refused, Mailbox: true } => ("uncertain", null),
        { State: DeliveryOfferState.Dropped, Code: "targetEnded" } => ("failed", "target-ended"),
        { State: DeliveryOfferState.Dropped or DeliveryOfferState.Refused } => ("failed", "refused"),
        _ => null,
    };

    // One pass over every owed report; returns how many were sent. Errors leave the record for the next pass.
    internal async Task<int> TickAsync(Func<Guid, string, DeliverySender, DeliveryOfferStatus?> status, Report report, CancellationToken ct,
        Func<string, bool>? ended = null)
    {
        await pass.WaitAsync(ct);
        try
        {
            var sent = 0;
            foreach (var path in Directory.EnumerateFiles(root, "*.json"))
            {
                if (Read(path) is not { } owed) { continue; }
                if (owed.DoneAt is { } done) { if (DateTimeOffset.UtcNow - done >= Tombstone) { File.Delete(path); } continue; }
                var lane = status(owed.Request, owed.Session, new DeliverySender(owed.Principal));
                (string Outcome, string? Reason)? next;
                if (!owed.Ended) { next = Map(lane); }
                // Failed target-ended only while the lane has no record of the request (nothing was sent) and the evidence still holds;
                // if the lane has taken it since, its own outcome is reported, and if the session is back, the relay offers it again.
                else if (owed.Sent) { next = ("failed", "target-ended"); }
                else if (lane is null) { continue; }
                else if (lane is not { State: DeliveryOfferState.Refused, Code: "unknownRequest", Mailbox: false })
                { Save(owed with { Ended = false }); continue; }
                else if (ended?.Invoke(owed.Session) != true) { Forget(owed, "its target is not ended now"); continue; }
                else { Save(owed = owed with { Sent = true }); next = ("failed", "target-ended"); }
                if (next is not { } chosen) { continue; }
                if (chosen.Outcome == "uncertain" && owed.Committed == "uncertain") { continue; }
                // The relay refuses a failure after uncertainty, and nothing later can be learned: stop.
                if (chosen.Outcome == "failed" && owed.Committed == "uncertain") { Forget(owed, "a failure after uncertainty"); continue; }
                (string? State, string? Error) answer;
                try { answer = await report(owed.Request, owed.Session, chosen.Outcome, chosen.Reason, ct); }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                { log($"relay message {owed.Request:D}: outcome report failed ({e.GetType().Name}); sent again next pass"); continue; }
                sent++;
                if (owed.Ended && (answer.State is not null || answer.Error is "state-regression" or "not-found" or "request-conflict" or "not-target" or "bad-request"))
                { Save(owed with { DoneAt = DateTimeOffset.UtcNow }); }
                else if (answer.Error is "state-regression" or "not-found" or "request-conflict" or "not-target" or "bad-request")
                { Forget(owed, answer.Error); }
                else if (answer.Error is not null || answer.State is null) { }
                // Uncertainty is kept as the committed level, so a later confirmation (or a late one after expiry) is still sent.
                else if (chosen.Outcome == "uncertain" && answer.State != "expired-retention") { Save(owed with { Committed = "uncertain" }); }
                else { Forget(owed, null); }
            }
            return sent;
        }
        finally { pass.Release(); }
    }

    Tracked? Read(string path)
    {
        try
        {
            var owed = JsonSerializer.Deserialize<Tracked>(File.ReadAllBytes(path), Json);
            if (owed is { Session.Length: > 0, Principal.Length: > 0 } && owed.Request != Guid.Empty && path == FileOf(owed.Request)) { return owed; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        log($"relay message outcome record {Path.GetFileName(path)} is unreadable; skipped");
        return null;
    }

    void Save(Tracked owed) => DeviceMacFile.Write(FileOf(owed.Request), JsonSerializer.SerializeToUtf8Bytes(owed, Json), log, writeThrough: true);

    void Forget(Tracked owed, string? why)
    {
        if (why is not null) { log($"relay message {owed.Request:D}: outcome no longer reported ({why})"); }
        File.Delete(FileOf(owed.Request));
    }

    string FileOf(Guid request) => Path.Combine(root, request.ToString("N") + ".json");
}
