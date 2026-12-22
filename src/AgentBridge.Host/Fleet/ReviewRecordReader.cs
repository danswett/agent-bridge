using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// The host's review.read (review-records.md S1b): a live session credential on this host asks the relay's review-read for one
// pull request's exact head, as that session. The reader session is the caller's own credential, never a name the caller
// supplies, so the relay's read-all check (a Chief or Quality seat holder) and its own-scope rule see the real session.
// Read-only: it never claims, releases or writes. Without a relay offering reviewRecordsV1 it answers "unavailable".
public sealed partial class ReviewRecordReader
{
    public const string Op = "review.read";
    public const string Capability = "reviewRecordsV1";
    static readonly HashSet<string> Members = ["repository", "pr", "head"];

    readonly AgentCredentials? credentials;
    // Test seam: answers a request in place of the relay connection.
    readonly Func<Func<long, object>, CancellationToken, Task<JsonElement?>>? send;
    RelayClient? relay;

    public ReviewRecordReader(AgentCredentials? credentials) : this(credentials, null) { }

    internal ReviewRecordReader(AgentCredentials? credentials, Func<Func<long, object>, CancellationToken, Task<JsonElement?>>? send) =>
        (this.credentials, this.send) = (credentials, send);

    public void Attach(RelayClient? connection) => Volatile.Write(ref relay, connection);

    public async Task<object?> HandleAsync(IProtocolChannel channel, JsonElement data, AgentAuditLog? audit = null, CancellationToken ct = default)
    {
        if (credentials is null) { throw new InvalidOperationException($"refused: {Op} isn't available on this host"); }
        if (credentials.Of(channel) is not { Kind: "session" } caller || !credentials.IsLive(caller))
        { throw new InvalidOperationException($"refused: {Op} is for a live session credential that has passed agent.hello"); }
        if (Array.IndexOf(AgentProtocol.Scopes.ToArray(), caller.Scope) < Array.IndexOf(AgentProtocol.Scopes.ToArray(), AgentProtocol.ScopeRead))
        { throw new InvalidOperationException($"refused: this agent's credential has scope '{caller.Scope}'; {Op} needs at least '{AgentProtocol.ScopeRead}'"); }
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any(p => !Members.Contains(p.Name))
            || Text(data, "repository") is not { } repository || !RepoPattern().IsMatch(repository)
            || !data.TryGetProperty("pr", out var p) || p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out var pr) || pr < 1
            || Text(data, "head") is not { } head || !HeadPattern().IsMatch(head))
        { throw new ArgumentException($"{Op} needs repository (owner/name), pr (a positive number) and head (the full 40-character lowercase SHA)"); }
        LocalApi.AuditAgentAction(credentials, caller, Op, "review", "attempted", audit);
        var reply = await RequestAsync(id => new { t = "review-read", id, repository, pr, head, readerSession = caller.Session }, ct);
        // Only a review-result for this head with a records array (answered without an error member), or an error code, is passed on.
        if (reply is not { ValueKind: JsonValueKind.Object } r || Text(r, "t") != "review-result" || !r.TryGetProperty("error", out var e))
        { return new { error = "unavailable" }; }
        if (e.ValueKind == JsonValueKind.String) { return new { error = e.GetString() }; }
        if (e.ValueKind != JsonValueKind.Null || Text(r, "head") != head || !r.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array)
        { return new { error = "unavailable" }; }
        return new { head, at = r.TryGetProperty("at", out var at) ? at.Clone() : (JsonElement?)null, records = records.Clone() };
    }

    async Task<JsonElement?> RequestAsync(Func<long, object> message, CancellationToken ct)
    {
        try
        {
            if (send is not null) { return await send(message, ct); }
            if (Volatile.Read(ref relay) is not { } r || !r.Capabilities.Contains(Capability)) { return null; }
            return await r.SeatRequestAsync(message, ct);
        }
        catch (Exception e) when (e is TimeoutException or IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException
            || e is OperationCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(@"\A[A-Za-z0-9._-]+/[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant)]
    internal static partial Regex RepoPattern();
    [GeneratedRegex(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant)]
    internal static partial Regex HeadPattern();
}
