using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

// Keep one instance for the host's lifetime, including across relay reconnects.
public sealed class FleetPublisher(ISessionSource source, string machine, Func<string, string?>? name = null, TimeProvider? time = null,
    Func<JsonElement, JsonElement>? sign = null, DeliveryRefusals? refusals = null)
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly string epoch = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    readonly SemaphoreSlim publishing = new(1, 1);
    long sequence;
    long? lastSent;
    string? lastContent;
    HashSet<string> lastSessionIds = new(StringComparer.Ordinal);
    public int SkippedInvalidIds { get; private set; }

    // Called at least every two seconds; force the first snapshot on each new connection.
    // Refusals, timeouts and cancellation propagate to the host's diagnostics owner.
    public async Task<bool> PublishAsync(Func<JsonElement, CancellationToken, Task> put, bool share = true, bool force = false, CancellationToken ct = default,
        bool relaySupportsSessionId = false, bool relaySupportsEvidence = false, bool relaySupportsRefusals = false)
    {
        await publishing.WaitAsync(ct);
        try
        {
            var elapsed = lastSent is { } sent ? clock.GetElapsedTime(sent) : TimeSpan.MaxValue;
            if (share && source.Held is not null) { return false; }
            IReadOnlyList<Session> snapshot = share ? source.Snapshot() : [];
            if (share && source.Held is not null) { return false; }
            if (share) { refusals?.Prune((id, refusal) => source.Get(id) is { } listed && listed.ProcessId == refusal.ProcessId); }
            var marks = share && relaySupportsRefusals ? refusals : null;
            var usable = snapshot.Select(s => (Session: s, Node: HaContract.NodeId(s.Id))).Where(entry =>
                entry.Node["agent_bridge_".Length..] is { Length: 16 } id
                && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))).ToArray();
            SkippedInvalidIds = snapshot.Count - usable.Length;
            // Ended rows must disappear even when ordinary changes are still being coalesced.
            var removed = !lastSessionIds.IsSubsetOf(usable.Select(e => e.Node["agent_bridge_".Length..]));
            if (!force && !removed && elapsed < TimeSpan.FromSeconds(2)) { return false; }
            var ordered = usable.OrderByDescending(e => e.Session.StatusSince).ThenBy(e => e.Session.Id, StringComparer.Ordinal).Take(64).ToArray();
            // observedAt is the publish time, so it is left out of the content compared for the 20 s republish and set only on what is sent.
            (string Id, object Item, bool Marked) Project((Session Session, string Node) entry, string? observedAt, bool withMarker = true)
                {
                    var (s, node) = entry;
                    var id = node["agent_bridge_".Length..];
                    var displayName = name?.Invoke(s.Id)?.Trim();
                    var evidence = relaySupportsEvidence ? ((object Attention, int OpenAsks)?)Evidence(s) : null;
                    var refused = withMarker ? marks?.Get(s.Id) : null;
                    return (id, new
                    {
                        id, node, name = displayName is not null && FleetNames.IsValidName(displayName) ? displayName : null,
                        sessionId = relaySupportsSessionId ? FleetSessionId.ForNode(s.Id, node) : null,
                        state = s.Status, since = s.StatusSince,
                        startedAt = source.ProcessOf(s.Id) is { Id: > 0, StartedAt: { } started }
                            ? started.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) : null,
                        owner = Outcome("owner", s.Owner), pr = Outcome("pr", s.Pr), finished = Outcome("finished", s.Finished),
                        attention = evidence?.Attention, openAsks = evidence?.OpenAsks, observedAt = evidence is null ? null : observedAt,
                        deliveryRefused = refused is null ? null : new
                        {
                            code = refused.Code, since = refused.Since.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                        },
                    }, refused is not null);
                }
            var sessions = ordered.Select(e => Project(e, null).Item).ToList();
            var truncated = usable.Length > 64;
            int? total = truncated ? usable.Length : null;
            var content = JsonSerializer.Serialize(new { truncated, total, sessions }, ProtocolJson.Options);
            if (!force && content == lastContent && elapsed < TimeSpan.FromSeconds(20)) { return false; }
            var seq = ++sequence;
            var at = clock.GetUtcNow();
            var observed = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            var published = ordered.Select(e => Project(e, observed)).ToList();
            // Every refused session: one cut from the record, or left without its marker, makes the record say so.
            var refusedIds = usable.Where(e => marks?.Get(e.Session.Id) is not null).Select(e => e.Node["agent_bridge_".Length..]).ToArray();
            JsonElement record;
            while (true)
            {
                record = JsonSerializer.SerializeToElement(new
                {
                    v = 1, machine, epoch, seq, at, truncated, total, sessions = published.Select(p => p.Item).ToList(),
                    markersComplete = refusedIds.All(id => published.Any(p => p.Id == id && p.Marked)) ? (bool?)null : false,
                }, ProtocolJson.Options);
                record = sign?.Invoke(record) ?? record;
                if (Encoding.UTF8.GetByteCount(record.GetRawText()) <= 16 * 1024) { break; }
                if (published.Count == 0) { throw new InvalidDataException("registry publication exceeds the 16 KiB record limit"); }
                // Markers go before any row: a cut row would also make the machine's list incomplete for routing.
                if (published.Any(p => p.Marked))
                {
                    published = [.. ordered.Take(published.Count).Select(e => Project(e, observed, withMarker: false))];
                    continue;
                }
                // Fit the completed signed record, dropping the least-recent state change first.
                published.RemoveAt(published.Count - 1);
                truncated = true;
                total = usable.Length;
            }
            var started = clock.GetTimestamp();
            await put(record, ct);
            lastSent = started;
            lastContent = content;
            lastSessionIds = published.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            return true;
        }
        finally { publishing.Release(); }
    }

    // Stuck-prompt evidence from state the host already holds (owner decision A1). The kinds are a closed set and carry no question text: a pending
    // question is "question"; an approval is not mapped in this change and a sign-in or error wait has no kind in the registry's vocabulary, so both
    // are "unknown", never guessed; nothing pending is "none". openAsks counts the prompts waiting.
    static (object Attention, int OpenAsks) Evidence(Session s)
    {
        var kind = s.Question is { } q ? (q.Kind == QuestionKind.Form ? "question" : "unknown")
            : s.WaitingOn is not null ? "question" : s.Attention is not null ? "unknown" : "none";
        var asks = s.Question is { } pending ? Math.Max(1, pending.Waiting ?? 1) : s.WaitingOn is not null ? 1 : 0;
        return (new { kind }, asks);
    }

    // Unknown is sent as absent, which readers already treat as unknown, so a relay older than
    // this allow-list (it refuses unknown members) sees nothing new until a value is known.
    // Malformed own evidence is dropped here rather than having the relay refuse the whole record.
    static JsonElement? Outcome(string member, object? evidence)
    {
        if (evidence is null) { return null; }
        var value = JsonSerializer.SerializeToElement(evidence, evidence.GetType(), ProtocolJson.Options);
        return value.TryGetProperty("state", out var state) && state.GetString() != "unknown" && SessionEvidence.Outcome(member, value) ? value : null;
    }
}
