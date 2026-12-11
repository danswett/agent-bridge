using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

// Keep one instance for the host's lifetime, including across relay reconnects.
public sealed partial class FleetPublisher(ISessionSource source, string machine, Func<string, string?>? name = null, TimeProvider? time = null,
    Func<JsonElement, JsonElement>? sign = null, Func<string, SessionProcess?, string?>? sessionRole = null,
    Func<FleetLaunchOffer>? launchOffers = null, Action<string>? log = null, Func<string, SessionProcess?, string?>? displayRole = null,
    Func<DateTimeOffset, MachineHealth>? health = null, Func<string, SessionProcess?, RosterScreenProof?>? screen = null)
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly string epoch = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    readonly SemaphoreSlim publishing = new(1, 1);
    long sequence;
    long? lastSent;
    string? lastContent;
    bool invalidOffersReported;
    bool invalidModelContextReported;
    bool invalidSessionHealthReported;
    public int SkippedInvalidIds { get; private set; }
    // Whether the last sent record omitted held agents; status must not reread a hold that cleared mid-publish.
    internal bool LastSentHeld { get; private set; }
    internal TimeSpan UntilHeartbeat => lastSent is { } at ? TimeSpan.FromSeconds(20) - clock.GetElapsedTime(at) : TimeSpan.FromSeconds(20);

    // The connection owner coalesces source events; force the first snapshot on each new connection.
    // Refusals, timeouts and cancellation propagate to the host's diagnostics owner.
    public async Task<bool> PublishAsync(Func<JsonElement, CancellationToken, Task> put, bool share = true, bool force = false, CancellationToken ct = default,
        bool relaySupportsSessionId = false, bool relaySupportsEvidence = false, bool relaySupportsSessionRole = false, bool relaySupportsLaunchOffers = false, bool relaySupportsDisplayRole = false,
        bool relaySupportsHealth = false, int relayRecordMaxBytes = RegistryStreamProtocol.LegacyMaxRecordBytes, bool relaySupportsLaneErrors = false, bool relaySupportsFieldObservedAt = false,
        bool relaySupportsLaneDelivery = false, bool relaySupportsAwaitingAnswer = false, bool relaySupportsModelContext = false, bool relaySupportsDevBoxKeepAwake = false, bool relaySupportsScreenProof = false, bool relaySupportsSessionHealth = false, bool relaySupportsAppUpdate = false)
    {
        await publishing.WaitAsync(ct);
        try
        {
            // The relay's negotiated budget, never above our own ceiling nor below the legacy record.
            var recordBudget = Math.Clamp(relayRecordMaxBytes, RegistryStreamProtocol.LegacyMaxRecordBytes, RegistryStreamProtocol.MaxRecordBytes);
            var elapsed = lastSent is { } sent ? clock.GetElapsedTime(sent) : TimeSpan.MaxValue;
            var heldBefore = share ? source.Held : null;
            IReadOnlyList<Session> snapshot = share ? source.Snapshot() : [];
            // A hold on one agent kind must not starve the machine: the heartbeat, health and other kinds keep flowing past the
            // relay's 60 s expiry. Held rows are omitted, never renewed with stale evidence, and truncated tells readers they are
            // unknown rather than ended; total stays absent because the held count is unknown. A hold seen before or after the
            // snapshot counts, so a hold that starts or clears mid-snapshot never publishes a partial discovery as complete.
            var heldAfter = share ? source.Held : null;
            var held = heldBefore is null && heldAfter is null ? null : (heldBefore?.Agents ?? []).Union(heldAfter?.Agents ?? []).ToHashSet();
            if (held is not null) { snapshot = snapshot.Where(s => !held.Contains(s.Agent)).ToArray(); }
            var usable = snapshot.Select(s =>
            {
                var form = s.Status != SessionStatus.Ending && s.Question is { Kind: QuestionKind.Form } ? s.Question : null;
                var state = form is not null ? (relaySupportsAwaitingAnswer ? RegistrySessionStates.AwaitingAnswer : "waiting")
                    : JsonNamingPolicy.CamelCase.ConvertName((s.Status == SessionStatus.Errored && !relaySupportsLaneErrors ? SessionStatus.Waiting : s.Status).ToString());
                return (Session: s, Node: HaContract.NodeId(s.Id), Form: form, State: state, Since: form?.AskedAt ?? s.StatusSince);
            }).Where(entry =>
                entry.Node["agent_bridge_".Length..] is { Length: 16 } id
                && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))).ToArray();
            SkippedInvalidIds = snapshot.Count - usable.Length;
            JsonElement? launch = share && relaySupportsLaunchOffers && launchOffers is not null
                ? JsonSerializer.SerializeToElement(launchOffers(), ProtocolJson.Options) : null;
            if (launch is { } offered && !FleetLaunchOffers.Valid(offered))
            {
                if (!invalidOffersReported) { log?.Invoke("fleet launch offers: invalid-or-too-large"); }
                invalidOffersReported = true;
                launch = null;
            }
            else { invalidOffersReported = false; }
            var ordered = usable.OrderByDescending(e => e.Since).ThenBy(e => e.Session.Id, StringComparer.Ordinal).Take(64).ToArray();
            var invalidModelContext = (relaySupportsModelContext || relaySupportsSessionHealth) && ordered.Any(e =>
                e.Session.Model is { } model && !RosterModelContext.ValidModel(model) || e.Session.ContextUse is { Valid: false });
            if (invalidModelContext && !invalidModelContextReported) { log?.Invoke("fleet model/context: invalid metadata omitted"); }
            invalidModelContextReported = invalidModelContext;
            var sessionHealth = ordered.ToDictionary(e => e.Session.Id, e => RosterSessionHealth.From(e.Session), StringComparer.Ordinal);
            var invalidSessionHealth = relaySupportsSessionHealth && sessionHealth.Values.Any(h => !h.IsValid());
            if (invalidSessionHealth && !invalidSessionHealthReported) { log?.Invoke("fleet session health: invalid metadata omitted"); }
            invalidSessionHealthReported = invalidSessionHealth;
            var captured = CaptureFields(ordered.Select(e => (e.Session, e.State, e.Form is not null, e.Since)), relaySupportsSessionRole, relaySupportsDisplayRole);
            // Read once, so the compared content and the sent record carry the same proof; an older relay refuses the members.
            var proofs = ordered.ToDictionary(e => e.Session.Id, e => relaySupportsScreenProof ? screen?.Invoke(e.Session.Id, captured[e.Session.Id].Process) : null, StringComparer.Ordinal);
            // observedAt is the publish time, so it is left out of the content compared for the 20 s republish and set only on what is sent.
            (string Id, object Item) Project((Session Session, string Node, Question? Form, string State, DateTimeOffset Since) entry, string? observedAt)
                {
                    var (s, node, _, state, since) = entry;
                    var id = node["agent_bridge_".Length..];
                    var fields = captured[s.Id];
                    var evidence = relaySupportsEvidence ? ((object Attention, int OpenAsks)?)Evidence(s) : null;
                    var proof = proofs[s.Id];
                    var counters = relaySupportsSessionHealth ? sessionHealth[s.Id].Known() : null;
                    return (id, new
                    {
                        id, node, name = fields.Name,
                        sessionId = relaySupportsSessionId ? FleetSessionId.ForNode(s.Id, node) : null,
                        sessionRole = fields.SessionRole,
                        displayRole = fields.DisplayRole,
                        model = (relaySupportsModelContext || relaySupportsSessionHealth) && RosterModelContext.ValidModel(s.Model) ? s.Model : null,
                        compactions = counters?.Compactions, transcriptBytes = counters?.TranscriptBytes,
                        transcriptBytesUnavailable = counters?.TranscriptBytesUnavailable, effort = counters?.Effort, contextTier = counters?.ContextTier,
                        contextUse = relaySupportsModelContext && s.ContextUse is { Valid: true } usage ? usage : null,
                        fieldObservedAt = relaySupportsFieldObservedAt ? fields.ObservedAt : null,
                        state,
                        since,
                        error = relaySupportsLaneErrors && s.QueueDeferral?.LaneError is { } reason
                            ? new { kind = "not-responding", code = "lane-parked", reason } : null,
                        startedAt = fields.Process is { Id: > 0, StartedAt: { } started }
                            ? started.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) : null,
                        owner = Outcome("owner", s.Owner), pr = Outcome("pr", s.Pr), finished = Outcome("finished", s.Finished),
                        attention = evidence?.Attention, openAsks = evidence?.OpenAsks, observedAt = evidence is null ? null : observedAt,
                        screenIdle = proof?.ScreenIdle, mainInputReady = proof?.MainInputReady, screenObservedAt = proof?.Stamp,
                    });
                }
            var sessions = ordered.Select(e => Project(e, null).Item).ToList();
            var observedHealth = share && relaySupportsHealth ? health?.Invoke(clock.GetUtcNow()) : null;
            // An older relay refuses the unknown laneDelivery member, so it goes only to one that offers rosterLaneDeliveryV1.
            if (observedHealth is not null && !relaySupportsLaneDelivery) { observedHealth = observedHealth with { LaneDelivery = null }; }
            if (observedHealth is not null && !relaySupportsDevBoxKeepAwake) { observedHealth = observedHealth with { DevBoxKeepAwake = null }; }
            if (observedHealth is not null && !relaySupportsAppUpdate) { observedHealth = observedHealth with { AppUpdate = null }; }
            var healthContent = observedHealth is null ? null : new { hostVersion = observedHealth.HostVersion?.Value, updateState = observedHealth.UpdateState?.Value,
                laneDelivery = observedHealth.LaneDelivery is { } stop ? stop.Attention : null,
                devBoxKeepAwake = observedHealth.DevBoxKeepAwake?.Value, appUpdate = observedHealth.AppUpdate };
            var truncated = usable.Length > 64 || held is not null;
            int? total = usable.Length > 64 && held is null ? usable.Length : null;
            var content = JsonSerializer.Serialize(new { truncated, total, sessions, launch, health = healthContent }, ProtocolJson.Options);
            if (!force && content == lastContent && elapsed < TimeSpan.FromSeconds(20)) { return false; }
            var seq = ++sequence;
            var at = clock.GetUtcNow();
            var observed = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            var published = ordered.Select(e => Project(e, observed)).ToList();
            JsonElement record;
            while (true)
            {
                record = JsonSerializer.SerializeToElement(new
                {
                    v = 1, machine, epoch, seq, at, truncated, total, sessions = published.Select(p => p.Item).ToList(), launch,
                    health = observedHealth?.Fresh(at),
                }, ProtocolJson.Options);
                // P-256 DER takes at most 96 base64url characters plus 9 JSON bytes; fit before hardware signing.
                if (Encoding.UTF8.GetByteCount(record.GetRawText()) + (sign is null ? 0 : 105) <= recordBudget) { break; }
                // Session routing takes priority; offers must not evict an otherwise fitting session.
                if (launch is not null) { log?.Invoke("fleet launch offers: record-limit"); launch = null; continue; }
                if (published.Count == 0) { throw new InvalidDataException($"registry publication exceeds the {recordBudget / 1024} KiB record limit"); }
                // Drop the least-recent state change first.
                published.RemoveAt(published.Count - 1);
                truncated = true;
                total = held is null ? usable.Length : null;
            }
            record = sign?.Invoke(record) ?? record;
            if (Encoding.UTF8.GetByteCount(record.GetRawText()) > recordBudget)
            { throw new InvalidDataException($"signed registry publication exceeds the {recordBudget / 1024} KiB record limit"); }
            var started = clock.GetTimestamp();
            ct.ThrowIfCancellationRequested();
            await put(record, ct);
            lastSent = started;
            lastContent = content;
            LastSentHeld = held is not null;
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
