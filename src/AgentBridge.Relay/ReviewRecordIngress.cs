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

    internal ReviewRecordIngress(TableReviewRecordStore store, Func<string, string, string, bool> hosts, Func<string, string, CancellationToken, Task<bool>> admitted,
        Func<string, CancellationToken, Task<bool>> killed) => (this.store, this.hosts, this.admitted, this.killed) = (store, hosts, admitted, killed);

    static readonly string[] Record = ["t", "id", "repository", "pr", "head", "family", "readerSession"];
    static readonly Dictionary<string, string[]> Members = new(StringComparer.Ordinal)
    {
        ["review-claim"] = [.. Record, "model"],
        ["review-release"] = Record,
        ["review-verdict"] = [.. Record, "verdict", "summary"],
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
        if (kind != "host") { return Reply(id, "not-allowed"); }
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
        return Reply(id, op switch
        {
            "review-claim" => Text("model") is { } model ? await store.ClaimAsync(account, key, holder, session, model, Writer, ct) : new("bad-request"),
            "review-release" => await store.ReleaseAsync(account, key, holder, Writer, ct),
            _ => Text("verdict") is { } verdict ? await store.WriteVerdictAsync(account, key, holder, verdict, Text("summary"), Writer, ct) : new("bad-request"),
        });
    }

    static JsonElement Reply(long id, string error) => JsonSerializer.SerializeToElement(new { t = "review-result", id, error }, Json);

    // The caller's own record only (its claim and lease, or its final verdict); never the holder's device or another family.
    static JsonElement Reply(long id, TableReviewRecordStore.ReviewResult r) => JsonSerializer.SerializeToElement(new
    {
        t = "review-result", id, error = r.Error,
        record = r.Error is null && r.Record is { } c ? new { c.Key.Repository, c.Key.Pr, c.Key.Head, c.Key.Family, c.Revision, c.LeaseEnds, c.Verdict, c.WrittenAt } : null,
    }, Json);
}
