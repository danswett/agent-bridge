using System.Text.Json;

namespace AgentBridge.Relay;

// Review-record writes (review-records.md, S2b-1; Eng ruling Dec 14), behind Relay:ReviewRecords. Only the reader's own host
// sends them, for a session it publishes: the holder is that socket's authenticated device and the reader session, never a name
// the caller supplies, and the family is the host's word from its launch-status row for that session. The account kill (the seat
// fence) and the device's admission are checked inside every fenced attempt, so a killed account or removed device writes nothing.
public sealed class ReviewRecordIngress
{
    public const string RelayCapability = "reviewRecordsV1";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly TableReviewRecordStore store;
    // Whether this host device publishes the session (its registry rows), so a host acts only for its own reader sessions.
    readonly Func<string, string, string, bool> hosts;
    readonly Func<string, string, CancellationToken, Task<bool>> admitted;
    readonly Func<string, CancellationToken, Task<bool>> killed;
    // S2b-2: the active holder (session and epoch) of a seat, by seat ID, and the seats whose holder reads every family.
    readonly Func<string, string, CancellationToken, Task<(string Session, int Epoch, string HostDevice)?>>? seatHolder;
    readonly IReadOnlyList<string> readAllSeats;
    static readonly HashSet<string> PersonKinds = ["app", "pwa", "phone"];

    internal ReviewRecordIngress(TableReviewRecordStore store, Func<string, string, string, bool> hosts, Func<string, string, CancellationToken, Task<bool>> admitted,
        Func<string, CancellationToken, Task<bool>> killed, Func<string, string, CancellationToken, Task<(string Session, int Epoch, string HostDevice)?>>? seatHolder = null,
        IReadOnlyList<string>? readAllSeats = null) =>
        (this.store, this.hosts, this.admitted, this.killed, this.seatHolder, this.readAllSeats) = (store, hosts, admitted, killed, seatHolder, readAllSeats ?? []);

    static readonly string[] Record = ["t", "id", "repository", "pr", "head", "family", "readerSession"];
    static readonly Dictionary<string, string[]> Members = new(StringComparer.Ordinal)
    {
        ["review-claim"] = [.. Record, "model", "handover"],
        // S4a: the coordinator's claim to the reader session the same host launched for that family (readerSession is the coordinator).
        ["review-handover"] = [.. Record, "toSession"],
        ["review-release"] = Record,
        ["review-verdict"] = [.. Record, "verdict", "summary"],
        ["review-read"] = ["t", "id", "repository", "pr", "head", "readerSession"],
        // S5a (dark): the pull request's owner binding, for the owning session itself.
        ["review-owner"] = ["t", "id", "repository", "pr", "readerSession"],
        ["review-owner-release"] = ["t", "id", "repository", "pr", "readerSession"],
        // S5b (dark): the owner's host acknowledges a notice it delivered, or found its session gone.
        ["review-notice-ack"] = ["t", "id", "notice", "outcome"],
    };

    public async Task<JsonElement> HandleAsync(string account, string device, string kind, bool pending, JsonElement message, CancellationToken ct = default)
    {
        if (message.ValueKind == JsonValueKind.Object && !RoleSeatIngress.Strict(message, null)) { return Reply(0, pending ? "needs-device-approval" : "bad-request"); }
        var id = message.ValueKind == JsonValueKind.Object && message.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number
            && i.TryGetInt64(out var n) && n > 0 ? n : 0;
        if (pending) { return Reply(id, "needs-device-approval"); }
        if (!await admitted(account, device, ct)) { return Reply(id, "not-allowed"); }
        if (message.ValueKind != JsonValueKind.Object || id == 0 || RoleSeatIngress.Text(message, "t") is not { } op || !Members.TryGetValue(op, out var allowed)
            || !RoleSeatIngress.Strict(message, allowed)) { return Reply(id, "bad-request"); }
        if (op == "review-read") { return await ReadAsync(account, device, kind, id, message, ct); }
        if (kind != "host") { return Reply(id, "not-allowed"); }
        if (op is "review-owner" or "review-owner-release") { return await OwnerAsync(account, device, id, op, message, ct); }
        if (op == "review-notice-ack")
        {
            if (RoleSeatIngress.Text(message, "notice") is not { } notice || RoleSeatIngress.Text(message, "outcome") is not ("delivered" or "ended")) { return Reply(id, "bad-request"); }
            async Task<bool> Acker(CancellationToken t) => await admitted(account, device, t) && !await killed(account, t);
            return JsonSerializer.SerializeToElement(new { t = "review-result", id, error = await store.AckNoticeAsync(account, device, notice, Acker, ct) }, Json);
        }
        string? Text(string name) => RoleSeatIngress.Text(message, name);
        if (Text("repository") is not { } repository || RoleSeatIngress.Long(message, "pr") is not { } pr || pr is < 1 or > int.MaxValue || Text("head") is not { } head
            || Text("family") is not ("gpt" or "claude") || Text("readerSession") is not { Length: > 0 and <= 128 } session || session.Contains('/')
            || message.TryGetProperty("summary", out var s) && (s.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
                // A summary that cannot be decoded (a lone surrogate) is refused, never stored as absent on a final verdict (gpt #7288 P2).
                || s.ValueKind == JsonValueKind.String && Text("summary") is null))
        { return Reply(id, "bad-request"); }
        var key = new TableReviewRecordStore.Key(repository, (int)pr, head, Text("family")!);
        var holder = device + "/" + session;
        // Inside every fenced attempt: admitted now, publishing this reader session, and the account not killed.
        async Task<bool> Writer(CancellationToken t) => await admitted(account, device, t) && hosts(account, device, session) && !await killed(account, t);
        if (op == "review-handover")
        {
            // The reader the same host launched for this family (its launch record is the host's word); it must be published too.
            if (Text("toSession") is not { Length: > 0 and <= 128 } to || to.Contains('/')) { return Reply(id, "bad-request"); }
            async Task<bool> Both(CancellationToken t) => await Writer(t) && hosts(account, device, to);
            return Reply(id, await store.HandoverAsync(account, key, holder, device + "/" + to, to, Both, ct));
        }
        if (message.TryGetProperty("handover", out var h) && h.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { return Reply(id, "bad-request"); }
        return Reply(id, op switch
        {
            "review-claim" => Text("model") is { } model
                ? await store.ClaimAsync(account, key, holder, session, model, Writer, ct, coordinator: message.TryGetProperty("handover", out var c) && c.ValueKind == JsonValueKind.True)
                : new("bad-request"),
            "review-release" => await store.ReleaseAsync(account, key, holder, Writer, ct),
            _ => Text("verdict") is { } verdict ? await store.WriteVerdictAsync(account, key, holder, verdict, Text("summary"), Writer, ct) : new("bad-request"),
        });
    }

    // CI's S1 read (review-records.md "Read access"): a person device, or a reader session that is the active holder of a read-all
    // seat (before and after the records, so a holder that changed meanwhile reads own scope), sees every family. Any other reader
    // sees its own record in full and other families only as claimed or needed until it has written its own verdict at that head.
    // Never a holder device, scope key or seat ID.
    async Task<JsonElement> ReadAsync(string account, string device, string kind, long id, JsonElement message, CancellationToken ct)
    {
        var person = PersonKinds.Contains(kind);
        if (!person && kind != "host") { return Reply(id, "not-allowed"); }
        var session = RoleSeatIngress.Text(message, "readerSession");
        if (RoleSeatIngress.Text(message, "repository") is not { } repository || RoleSeatIngress.Long(message, "pr") is not { } pr || pr is < 1 or > int.MaxValue
            || RoleSeatIngress.Text(message, "head") is not { } head || !person && session is not { Length: > 0 and <= 128 } || session?.Contains('/') == true)
        { return Reply(id, "bad-request"); }
        async Task<bool> Reader(CancellationToken t) => await admitted(account, device, t) && (person || hosts(account, device, session!));
        var before = person ? null : await HolderOfReadAll(account, device, session!, ct);
        var read = await store.ReadAsync(account, repository, (int)pr, head, Reader, ct);
        if (read.Error is not null) { return Reply(id, read.Error); }
        var all = person || before is { } b && await HolderOfReadAll(account, device, session!, ct) == b;
        var holder = person ? null : device + "/" + session;
        var at = read.At ?? DateTimeOffset.MinValue;
        var mine = read.Records!.Where(r => r.Holder == holder || r.Writer == holder).ToList();
        var wrote = mine.Any(r => r.Final);
        return JsonSerializer.SerializeToElement(new
        {
            t = "review-result", id, error = (string?)null, head, at,
            records = read.Records!.Select(r => all || wrote || mine.Contains(r)
                ? (object)new { family = r.Key.Family, state = State(r, at), r.Verdict, r.Summary, r.WrittenAt, r.Model, r.ReaderSession, r.Revision }
                : new { family = r.Key.Family, state = r.Final || r.Claimed(at) ? "claimed" : "needed" }),
        }, Json);
    }

    // S5a: bound, renewed or released by the owning session's own host, for a session it publishes, under the same per-attempt checks as a
    // claim; a read-all seat holder (as for review-read) may release a binding it does not hold. The answer is the caller's own view: the
    // generation, the expiry and whether the caller is the holder, never another holder, the history or the readers.
    async Task<JsonElement> OwnerAsync(string account, string device, long id, string op, JsonElement message, CancellationToken ct)
    {
        if (RoleSeatIngress.Text(message, "repository") is not { } repository || RoleSeatIngress.Long(message, "pr") is not { } pr || pr is < 1 or > int.MaxValue
            || RoleSeatIngress.Text(message, "readerSession") is not { Length: > 0 and <= 128 } session || session.Contains('/')) { return Reply(id, "bad-request"); }
        var holder = device + "/" + session;
        async Task<bool> Writer(CancellationToken t) => await admitted(account, device, t) && hosts(account, device, session) && !await killed(account, t);
        if (op == "review-owner") { return OwnerReply(id, holder, await store.BindOwnerAsync(account, repository, (int)pr, holder, Writer, ct)); }
        // The read-all seat is asked again inside every fenced attempt, so a seat lost meanwhile releases nothing it does not hold.
        var readAll = false;
        async Task<bool> Releaser(CancellationToken t)
        {
            if (!await Writer(t)) { return false; }
            readAll = await HolderOfReadAll(account, device, session, t) is not null;
            return true;
        }
        // Gone: the holder's device no longer publishes the holder's session, judged in the same attempt.
        bool Gone(string bound) => bound.IndexOf('/') is var at and > 0 && !hosts(account, bound[..at], bound[(at + 1)..]);
        return OwnerReply(id, holder, await store.ReleaseOwnerAsync(account, repository, (int)pr, holder, () => readAll, Releaser, ct, Gone));
    }

    static JsonElement OwnerReply(long id, string holder, TableReviewRecordStore.OwnerResult result)
    {
        return JsonSerializer.SerializeToElement(new
        {
            t = "review-result", id, error = result.Error,
            owner = result.Error is null && result.Owner is { } o ? new { o.Repository, o.Pr, o.Generation, o.ExpiresAt, bound = o.Holder == holder } : null,
        }, Json);
    }

    static string State(TableReviewRecordStore.ReviewRecord r, DateTimeOffset at) => r.Final ? "final" : r.Claimed(at) ? "claimed" : "needed";

    // The read-all seat this session actively holds now, claimed from this very host device, as (seat, epoch); null when none
    // (or the seats cannot be read). Another host publishing the same session ID is not the holder.
    async Task<(string, int)?> HolderOfReadAll(string account, string device, string session, CancellationToken ct)
    {
        if (seatHolder is null) { return null; }
        foreach (var seat in readAllSeats)
        {
            if (await seatHolder(account, seat, ct) is { } h && h.Session == session && h.HostDevice == device) { return (seat, h.Epoch); }
        }
        return null;
    }

    static JsonElement Reply(long id, string error) => JsonSerializer.SerializeToElement(new { t = "review-result", id, error }, Json);

    // The caller's own record only (its claim and lease, or its final verdict); never the holder's device or another family.
    static JsonElement Reply(long id, TableReviewRecordStore.ReviewResult r) => JsonSerializer.SerializeToElement(new
    {
        t = "review-result", id, error = r.Error,
        record = r.Error is null && r.Record is { } c ? new { c.Key.Repository, c.Key.Pr, c.Key.Head, c.Key.Family, c.Revision, c.LeaseEnds, c.Verdict, c.WrittenAt, c.PendingHandover } : null,
    }, Json);
}
