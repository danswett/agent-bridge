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
    // Account is the relay account whose connection acknowledged the request; only that account's connection reports it.
    // Pending marks a record written before its lane offer answered; a record without it (any older file) is admitted.
    sealed record Tracked(Guid Request, string Session, string Principal, string Account, string? Committed, bool Pending = false);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly string root = PrivateFolder.Ensure(Path.Combine(folder, "relay-message-outcomes"),
        "the relay outcome outbox", "no relay message session outcome is reported");
    readonly SemaphoreSlim pass = new(1, 1);

    // Called before the host acknowledges, so no acknowledged request is ever untracked; an existing record (a reoffer's) is kept.
    internal void Track(Guid request, string session, string principal, string account, bool pending = false)
    {
        if (!File.Exists(FileOf(request))) { Save(new(request, session, principal, account, null, pending)); }
    }

    // The lane holds the request: its record is owed whatever the journal later says.
    internal void Admit(Guid request)
    {
        // A failed write keeps it pending, which still reports: the journal knows the request now.
        try { if (Read(FileOf(request), quiet: true) is { Pending: true } owed) { Save(owed with { Pending = false }); } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"relay message {request:D}: outcome record stays pending ({e.GetType().Name})"); }
    }

    // The lane refused the request, so the host never held it: a record no offer admitted is not owed.
    internal void Retract(Guid request)
    {
        // A failed delete leaves a pending record the journal does not know, which reports nothing.
        try { if (Read(FileOf(request), quiet: true) is { Pending: true } owed) { Forget(owed, null); } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"relay message {request:D}: refused offer's outcome record kept ({e.GetType().Name})"); }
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

    // One pass over every owed report the bound account owes; returns how many were sent. Errors leave the record for the next
    // pass, and another account's records wait for that account, so no other account's connection can report or forget them.
    internal async Task<int> TickAsync(string account, Func<Guid, string, DeliverySender, DeliveryOfferStatus?> status, Report report, CancellationToken ct)
    {
        await pass.WaitAsync(ct);
        try
        {
            var sent = 0;
            foreach (var path in Directory.EnumerateFiles(root, "*.json"))
            {
                if (Read(path) is not { } owed || owed.Account != account) { continue; }
                var known = status(owed.Request, owed.Session, new DeliverySender(owed.Principal));
                // An offer still unanswered (or one a crash cut off before its refusal) has nothing in the journal yet: that is
                // not uncertainty about a delivery, so nothing is reported until an offer admits it.
                if (owed.Pending && known is { State: DeliveryOfferState.Refused, Code: "unknownRequest" }) { continue; }
                if (Map(known) is not { } next) { continue; }
                if (next.Outcome == "uncertain" && owed.Committed == "uncertain") { continue; }
                // The relay refuses a failure after uncertainty, and nothing later can be learned: stop.
                if (next.Outcome == "failed" && owed.Committed == "uncertain") { Forget(owed, "a failure after uncertainty"); continue; }
                (string? State, string? Error) answer;
                try { answer = await report(owed.Request, owed.Session, next.Outcome, next.Reason, ct); }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                { log($"relay message {owed.Request:D}: outcome report failed ({e.GetType().Name}); sent again next pass"); continue; }
                sent++;
                if (answer.Error is "state-regression" or "not-found" or "request-conflict" or "not-target" or "bad-request")
                { Forget(owed, answer.Error); }
                else if (answer.Error is not null || answer.State is null) { }
                // Uncertainty is kept as the committed level, so a later confirmation (or a late one after expiry) is still sent.
                else if (next.Outcome == "uncertain" && answer.State != "expired-retention") { Save(owed with { Committed = "uncertain" }); }
                else { Forget(owed, null); }
            }
            return sent;
        }
        finally { pass.Release(); }
    }

    Tracked? Read(string path, bool quiet = false)
    {
        if (quiet && !File.Exists(path)) { return null; }
        try
        {
            var owed = JsonSerializer.Deserialize<Tracked>(File.ReadAllBytes(path), Json);
            if (owed is { Session.Length: > 0, Principal.Length: > 0, Account.Length: > 0 } && owed.Request != Guid.Empty && path == FileOf(owed.Request)) { return owed; }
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
