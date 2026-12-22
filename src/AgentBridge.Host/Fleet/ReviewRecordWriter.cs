using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// The reader's write path (review-records.md S2c): a live session credential on this host claims (or renews), releases, or writes
// the verdict of its own review record at one exact head, as that session. Its family is never the caller's word: it is the family
// of the model this host launched the session with (gpt-* is gpt, claude-* is claude), and a session this host did not launch with
// such a model is refused. The relay judges everything else: the live claim's holder, the lease, a final record, the two-family
// conflict, admission and the account kill. Without a relay offering reviewRecordsV1 it answers "unavailable".
public sealed partial class ReviewRecordWriter
{
    public const string ClaimOp = "review.claim", ReleaseOp = "review.release", VerdictOp = "review.verdict";
    public const int MaxSummary = 4096;
    static readonly HashSet<string> Record = ["repository", "pr", "head"], Verdict = ["repository", "pr", "head", "verdict", "summary"];

    readonly AgentCredentials? credentials;
    readonly Func<string, string?> launchedModel;
    // Test seam: answers a request in place of the relay connection.
    readonly Func<Func<long, object>, CancellationToken, Task<JsonElement?>>? send;
    RelayClient? relay;

    public ReviewRecordWriter(AgentCredentials? credentials, Func<string, string?> launchedModel) : this(credentials, launchedModel, null) { }

    internal ReviewRecordWriter(AgentCredentials? credentials, Func<string, string?> launchedModel, Func<Func<long, object>, CancellationToken, Task<JsonElement?>>? send) =>
        (this.credentials, this.launchedModel, this.send) = (credentials, launchedModel, send);

    public void Attach(RelayClient? connection) => Volatile.Write(ref relay, connection);

    public static bool Handles(string op) => op is ClaimOp or ReleaseOp or VerdictOp;

    // gpt-* reads for gpt and claude-* (the sonnet read included) for claude; nothing else is a reader family.
    public static string? FamilyOf(string? model) =>
        model is null ? null : model.StartsWith("gpt-", StringComparison.Ordinal) ? "gpt" : model.StartsWith("claude-", StringComparison.Ordinal) ? "claude" : null;

    public async Task<object?> HandleAsync(IProtocolChannel channel, string op, JsonElement data, AgentAuditLog? audit = null, CancellationToken ct = default)
    {
        if (credentials is null) { throw new InvalidOperationException($"refused: {op} isn't available on this host"); }
        if (credentials.Of(channel) is not { Kind: "session" } caller || !credentials.IsLive(caller))
        { throw new InvalidOperationException($"refused: {op} is for a live session credential that has passed agent.hello"); }
        if (Array.IndexOf(AgentProtocol.Scopes.ToArray(), caller.Scope) < Array.IndexOf(AgentProtocol.Scopes.ToArray(), AgentProtocol.ScopeRead))
        { throw new InvalidOperationException($"refused: this agent's credential has scope '{caller.Scope}'; {op} needs at least '{AgentProtocol.ScopeRead}'"); }
        var members = op == VerdictOp ? Verdict : Record;
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any(p => !members.Contains(p.Name))
            || Text(data, "repository") is not { } repository || !RepoPattern().IsMatch(repository)
            || !data.TryGetProperty("pr", out var p) || p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out var pr) || pr < 1
            || Text(data, "head") is not { } head || !HeadPattern().IsMatch(head))
        { throw new ArgumentException($"{op} needs repository (owner/name), pr (a positive number) and head (the full 40-character lowercase SHA)"); }
        string? verdict = null, summary = null;
        if (op == VerdictOp)
        {
            verdict = Text(data, "verdict");
            var hasSummary = data.TryGetProperty("summary", out var s);
            summary = hasSummary && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            if (verdict is not ("CLEAN" or "NOT CLEAN") || hasSummary && (summary is null || Encoding.UTF8.GetByteCount(summary) > MaxSummary))
            { throw new ArgumentException($"{op} needs verdict CLEAN or NOT CLEAN, and summary, if given, as text of at most {MaxSummary} bytes"); }
        }
        if (launchedModel(caller.Session) is not { } model || FamilyOf(model) is not { } family)
        { throw new InvalidOperationException($"refused: {op} is for a session this host launched as a reader (a gpt-* or claude-* model)"); }
        LocalApi.AuditAgentAction(credentials, caller, op, "review", "attempted", audit);
        var session = caller.Session;
        var reply = await RequestAsync(op switch
        {
            ClaimOp => id => new { t = "review-claim", id, repository, pr, head, family, readerSession = session, model },
            ReleaseOp => id => new { t = "review-release", id, repository, pr, head, family, readerSession = session },
            _ when summary is null => id => new { t = "review-verdict", id, repository, pr, head, family, readerSession = session, verdict },
            _ => id => new { t = "review-verdict", id, repository, pr, head, family, readerSession = session, verdict, summary },
        }, ct);
        // Only a review-result carrying an error member is passed on: the caller's own record, or the relay's code.
        if (reply is not { ValueKind: JsonValueKind.Object } r || Text(r, "t") != "review-result" || !r.TryGetProperty("error", out var e))
        { return new { error = "unavailable" }; }
        if (e.ValueKind == JsonValueKind.String) { return new { error = e.GetString() }; }
        if (e.ValueKind != JsonValueKind.Null || !r.TryGetProperty("record", out var record) || record.ValueKind != JsonValueKind.Object)
        { return new { error = "unavailable" }; }
        return new { family, record = record.Clone() };
    }

    async Task<JsonElement?> RequestAsync(Func<long, object> message, CancellationToken ct)
    {
        try
        {
            if (send is not null) { return await send(message, ct); }
            if (Volatile.Read(ref relay) is not { } r || !r.Capabilities.Contains(ReviewRecordReader.Capability)) { return null; }
            return await r.SeatRequestAsync(message, ct);
        }
        catch (Exception e) when (e is TimeoutException or IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException
            || e is OperationCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(@"\A[A-Za-z0-9._-]+/[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepoPattern();
    [GeneratedRegex(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HeadPattern();
}
