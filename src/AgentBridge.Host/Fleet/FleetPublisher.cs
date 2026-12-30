using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using AgentBridge.Roster;

namespace AgentBridge.Host.Fleet;

// Keep one instance for the host's lifetime, including across relay reconnects.
public sealed partial class FleetPublisher(ISessionSource source, string machine, Func<string, string?>? name = null, TimeProvider? time = null,
    Func<JsonElement, JsonElement>? sign = null, Func<string, SessionProcess?, string?>? sessionRole = null,
    Func<FleetLaunchOffer>? launchOffers = null, Action<string>? log = null, Func<string, SessionProcess?, string?>? displayRole = null,
    Func<DateTimeOffset, MachineHealth>? health = null, Func<string, SessionProcess?, RosterScreenProof?>? screen = null,
    FleetActivations? activations = null, DurableSessionErrors? errors = null, Func<string, SessionProcess?, string?>? cliVersion = null,
    Func<string, (DateTimeOffset Since, int Held, int Urgent)?>? turnHold = null,
    Func<string, SessionProcess?, string?>? replaces = null,
    Func<(IReadOnlyDictionary<string, RosterStopIntentValue?> Rows, DateTimeOffset At)?>? stopIntents = null, Func<string, SessionProcess?, string?>? doorbell = null,
    Func<string, SessionProcess, string, bool>? activated = null, Func<string, ContextWindowUse?>? contextUse = null,
    Func<string, SessionProcess?, LaunchOrigin?>? launchOrigin = null, Func<bool>? shareMetadata = null,
    Func<string, AssignmentRecord?>? assignmentOf = null, Func<string, NameSource?>? nameOf = null)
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
    bool invalidHealthReported;
    public int SkippedInvalidIds { get; private set; }
    // Whether the last sent record was published partial under a hold; status must not reread a hold that cleared mid-publish.
    internal bool LastSentHeld { get; private set; }
    internal TimeSpan UntilHeartbeat => lastSent is { } at ? TimeSpan.FromSeconds(20) - clock.GetElapsedTime(at) : TimeSpan.FromSeconds(20);

    // Whether this connection may publish the launch metadata group (#4972 R4a). An older reader refuses a whole publication on a group
    // it does not know, and no relay yet omits groups a reader did not advertise (#8996), so the group stays unpublished whatever today's
    // relay offers; #8996 replaces this with the reader-negotiated gate.
    public static bool LaunchGroupOffered(IReadOnlySet<string> relayCapabilities) => false;

    // The assignment group (#4972 R4b), held for the same reason until #8996.
    public static bool AssignmentGroupOffered(IReadOnlySet<string> relayCapabilities) => false;

    // The name group (#4971 R3b-2), held for the same reason until #8996.
    public static bool NameGroupOffered(IReadOnlySet<string> relayCapabilities) => false;

    // The row's name group: a recorded name only when it is the name the row carries, not a title fallback; a clear only on a
    // row with no name. A revision past 2^53-1 cannot be published.
    static (string Source, long Revision, bool Cleared)? NameGroup(NameSource? recorded, string? published) =>
        recorded is not { Revision: <= 9007199254740991 } r || (r.Name.Length == 0 ? published is not null : published != r.Name) ? null
        : (r.By, r.Revision, r.Name.Length == 0);

    // Who wrote the row's held assignment, as the observation's source; a release or no record publishes no group. A store from
    // before the launch marker kept the activation, read as the session's own. A revision past 2^53-1 cannot be published.
    static (string Source, long Revision)? AssignmentSource(AssignmentRecord? record) =>
        record is not { Assignment: not null, Revision: <= 9007199254740991 } held ? null
        : (held.By switch { FleetAssignments.Launch => "launcher-claim", FleetAssignments.Person => "person-claim", _ => "session-claim" }, held.Revision);

    // The connection owner coalesces source events; force the first snapshot on each new connection.
    // Refusals, timeouts and cancellation propagate to the host's diagnostics owner.
    public async Task<bool> PublishAsync(Func<JsonElement, CancellationToken, Task> put, bool share = true, bool force = false, CancellationToken ct = default,
        bool relaySupportsSessionId = false, bool relaySupportsEvidence = false, bool relaySupportsSessionRole = false, bool relaySupportsLaunchOffers = false, bool relaySupportsDisplayRole = false,
        bool relaySupportsHealth = false, int relayRecordMaxBytes = RegistryStreamProtocol.LegacyMaxRecordBytes, bool relaySupportsLaneErrors = false, bool relaySupportsFieldObservedAt = false,
        bool relaySupportsLaneDelivery = false, bool relaySupportsAwaitingAnswer = false, bool relaySupportsModelContext = false, bool relaySupportsDevBoxKeepAwake = false, bool relaySupportsScreenProof = false, bool relaySupportsSessionHealth = false, bool relaySupportsPages = false, bool relaySupportsFieldObservedAtV2 = false, bool relaySupportsDurableErrors = false, bool relaySupportsShards = false, bool relaySupportsWait = false, bool relaySupportsLaunchSeatRoles = false, bool relaySupportsExecutionIdentity = false, bool relaySupportsLaneHold = false, bool relaySupportsLastTool = false, bool relaySupportsTurn = false, bool relaySupportsHostBuild = false, bool relaySupportsHostState = false, bool relaySupportsLoadBand = false, bool relaySupportsTurnHold = false, bool relaySupportsRosterStats = false, bool relaySupportsReplaces = false, bool relaySupportsStopIntent = false, bool relaySupportsActivityTimes = false, bool relaySupportsDoorbell = false, bool relaySupportsMetadataLaunch = false, bool relaySupportsMetadataAssignment = false, bool relaySupportsMetadataName = false)
    {
        await publishing.WaitAsync(ct);
        try
        {
            // The relay's negotiated budget, never above our own ceiling nor below the legacy record.
            var recordBudget = Math.Clamp(relayRecordMaxBytes, RegistryStreamProtocol.LegacyMaxRecordBytes, RegistryStreamProtocol.MaxRecordBytes);
            var elapsed = lastSent is { } sent ? clock.GetElapsedTime(sent) : TimeSpan.MaxValue;
            var heldBefore = share ? source.Held : null;
            IReadOnlyList<Session> snapshot = share ? source.Snapshot() : [];
            // A hold on one agent kind must not starve the machine: the heartbeat, health and every session keep flowing past the
            // relay's 60 s expiry. The held kind's sessions are still read from their transcripts each pass, so their rows stay
            // published and findable (a 2-minute grace for a stray process otherwise made every send to that kind "incomplete");
            // what the hold leaves unknown is absence, so truncated tells readers a missing row is unknown rather than ended, and
            // total stays absent. A hold seen before or after the snapshot counts, so a hold that starts or clears mid-snapshot
            // never publishes a partial discovery as complete.
            var heldAfter = share ? source.Held : null;
            var held = heldBefore is null && heldAfter is null ? null : (heldBefore?.Agents ?? []).Union(heldAfter?.Agents ?? []).ToHashSet();
            var usable = snapshot.Select(s =>
            {
                var form = s.Status != SessionStatus.Ending && s.Question is { Kind: QuestionKind.Form } ? s.Question : null;
                // A form is waiting with a form wait under rosterWaitV1 (Decision 4); else the legacy alias, else plain waiting.
                var state = form is not null ? (!relaySupportsWait && relaySupportsAwaitingAnswer ? RegistrySessionStates.AwaitingAnswer : "waiting")
                    : JsonNamingPolicy.CamelCase.ConvertName((s.Status == SessionStatus.Errored && !relaySupportsLaneErrors ? SessionStatus.Waiting : s.Status).ToString());
                return (Session: s, Node: SessionNodeId.For(s.Id), Form: form, State: state, Since: form?.AskedAt ?? s.StatusSince);
            }).Where(entry =>
                entry.Node["agent_bridge_".Length..] is { Length: 16 } id
                && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))).ToArray();
            SkippedInvalidIds = snapshot.Count - usable.Length;
            JsonElement? launch = share && relaySupportsLaunchOffers && launchOffers is not null
                ? JsonSerializer.SerializeToElement(relaySupportsLaunchSeatRoles ? launchOffers() with { SeatRoles = true } : launchOffers(), ProtocolJson.Options) : null;
            if (launch is { } offered && !FleetLaunchOffers.Valid(offered))
            {
                if (!invalidOffersReported) { log?.Invoke("fleet launch offers: invalid-or-too-large"); }
                invalidOffersReported = true;
                launch = null;
            }
            else { invalidOffersReported = false; }
            var ordered = usable.OrderByDescending(e => e.Since).ThenBy(e => e.Session.Id, StringComparer.Ordinal).ToArray();
            var invalidModelContext = (relaySupportsModelContext || relaySupportsSessionHealth) && ordered.Any(e =>
                e.Session.Model is { } model && !RosterModelContext.ValidModel(model) || e.Session.ContextUse is { Valid: false });
            if (invalidModelContext && !invalidModelContextReported) { log?.Invoke("fleet model/context: invalid metadata omitted"); }
            invalidModelContextReported = invalidModelContext;
            var sessionHealth = ordered.ToDictionary(e => e.Session.Id, e => RosterSessionHealth.From(e.Session), StringComparer.Ordinal);
            var invalidSessionHealth = relaySupportsSessionHealth && sessionHealth.Values.Any(h => !h.IsValid());
            if (invalidSessionHealth && !invalidSessionHealthReported) { log?.Invoke("fleet session health: invalid metadata omitted"); }
            invalidSessionHealthReported = invalidSessionHealth;
            var captured = CaptureFields(ordered.Select(e => (e.Session, e.State, e.Form is not null, e.Since)), relaySupportsSessionRole, relaySupportsDisplayRole);
            var durable = share && relaySupportsDurableErrors && activations is not null && errors is not null
                ? DurableErrors(ordered.Select(e => (e.Session, captured[e.Session.Id].Process)), activations, errors) : null;
            // Read once, so the compared content and the sent record carry the same proof; an older relay refuses the members.
            // Cut 7 (#6122): the host's own version on every row, from the one machine-health reading this record also sends, never guessed.
            var healthReading = relaySupportsExecutionIdentity || share && relaySupportsHealth ? health?.Invoke(clock.GetUtcNow()) : null;
            var hostVersion = relaySupportsExecutionIdentity ? RosterExecutionIdentity.Clean(healthReading?.HostVersion?.Value) : null;
            // Cut 16a (#5743): each row's stop intent from the verified stop journal, read once; null (journal unverified) leaves it unknown.
            var intents = relaySupportsStopIntent ? stopIntents?.Invoke() : null;
            var proofs = ordered.ToDictionary(e => e.Session.Id, e => relaySupportsScreenProof ? screen?.Invoke(e.Session.Id, captured[e.Session.Id].Process) : null, StringComparer.Ordinal);
            // #4972 R4a: the person's consent is read on every publish, so turning it off withdraws the group from the next record.
            var consented = share && (relaySupportsMetadataLaunch || relaySupportsMetadataAssignment || relaySupportsMetadataName) && shareMetadata?.Invoke() == true;
            var launchShared = consented && relaySupportsMetadataLaunch && launchOrigin is not null;
            // R4b: only a row's own activation holds an assignment, so the group needs durable errors' activation id.
            var assignmentShared = consented && relaySupportsMetadataAssignment && assignmentOf is not null;
            var nameShared = consented && relaySupportsMetadataName && nameOf is not null;
            // observedAt is the publish time, so it is left out of the content compared for the 20 s republish and set only on what is sent.
            JsonElement Project((Session Session, string Node, Question? Form, string State, DateTimeOffset Since) entry, string? observedAt, ISet<string> omitted, string? stamp = null)
                {
                    var (s, node, form, state, since) = entry;
                    var id = node["agent_bridge_".Length..];
                    var fields = captured[s.Id];
                    var evidence = relaySupportsEvidence ? ((object Attention, int OpenAsks)?)Evidence(s) : null;
                    var proof = proofs[s.Id];
                    var counters = relaySupportsSessionHealth ? sessionHealth[s.Id].Known() : null;
                    (string Activation, string Support, object? Error)? durableRow = durable is not null && durable.TryGetValue(s.Id, out var found) ? found : null;
                    var bell = relaySupportsDoorbell && RosterDoorbell.IsCode(doorbell?.Invoke(s.Id, fields.Process)) ? RosterDoorbell.ReaderUnproven : null;
                    var row = Admissible(JsonSerializer.SerializeToElement(new
                    {
                        id, node, name = fields.Name,
                        sessionId = relaySupportsSessionId ? FleetSessionId.ForNode(s.Id, node) : null,
                        sessionRole = fields.SessionRole,
                        displayRole = fields.DisplayRole,
                        model = (relaySupportsModelContext || relaySupportsSessionHealth) && RosterModelContext.ValidModel(s.Model) ? s.Model : null,
                        compactions = counters?.Compactions, transcriptBytes = counters?.TranscriptBytes,
                        transcriptBytesUnavailable = counters?.TranscriptBytesUnavailable, effort = counters?.Effort, contextTier = counters?.ContextTier,
                        // N10b (#9758): a headless session measures nothing itself; its keeper's fresh usage report stands in.
                        contextUse = relaySupportsModelContext && (s.ContextUse ?? contextUse?.Invoke(s.Id)) is { Valid: true } usage ? usage : null,
                        fieldObservedAt = relaySupportsFieldObservedAt && !relaySupportsFieldObservedAtV2 ? fields.ObservedAt : null,
                        state,
                        since,
                        wait = relaySupportsWait && form is not null ? new { kind = RosterWait.Form, since } : null,
                        laneHold = relaySupportsLaneHold && s.QueueDeferral is { Reason: "composerNotEmpty", DraftBlocked: true } draft
                            ? new { kind = RosterLaneHold.Draft, since = draft.Since } : null,
                        lastTool = relaySupportsLastTool ? RosterLastTool.From(LatestTool(s)) : null,
                        turn = relaySupportsTurn ? RosterTurn.From(s) : null,
                        turnHold = relaySupportsTurnHold && turnHold?.Invoke(s.Id) is { } hold ? RosterTurnHold.From(hold.Since, hold.Held, hold.Urgent) : null,
                        replaces = relaySupportsReplaces ? replaces?.Invoke(s.Id, fields.Process) : null,
                        lastActivityAt = relaySupportsActivityTimes ? s.LastActivityAt : null,
                        lastProgressAt = relaySupportsActivityTimes ? s.AnsweredAt : null,
                        activationId = durableRow?.Activation,
                        errorSupport = durableRow?.Support,
                        error = durable is not null ? durableRow?.Error
                            : relaySupportsLaneErrors && s.QueueDeferral?.LaneError is { } reason
                            ? new { kind = "not-responding", code = "lane-parked", reason } : null,
                        doorbell = bell,
                        agentKind = relaySupportsExecutionIdentity ? RosterExecutionIdentity.KindOf(s.Agent) : null,
                        hostVersion = relaySupportsExecutionIdentity ? hostVersion : null,
                        cliVersion = relaySupportsExecutionIdentity && s.Agent == AgentKind.Copilot ? RosterExecutionIdentity.Clean(cliVersion?.Invoke(s.Id, fields.Process)) : null,
                        stopIntent = intents is not { Rows: var known } ? null : known.TryGetValue(s.Id, out var intent) ? intent : RosterStopIntent.None,
                        // #8927: under durable errors the activation's stored start, so a re-estimate inside StartSlack never moves it.
                        startedAt = fields.Process is { Id: > 0, StartedAt: { } started }
                            ? (durableRow is { } bound && activations?.StartedAtOf(s.Id, bound.Activation) is { } stored ? stored : started)
                                .UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) : null,
                        owner = Outcome("owner", s.Owner), pr = Outcome("pr", s.Pr), finished = Outcome("finished", s.Finished),
                        attention = evidence?.Attention, openAsks = evidence?.OpenAsks, observedAt = evidence is null ? null : observedAt,
                        screenIdle = proof?.ScreenIdle, mainInputReady = proof?.MainInputReady, screenObservedAt = proof?.Stamp,
                        // The compared content carries a fixed time, so only a changed launch or assignment, not the clock, wakes a publish.
                        metadata = RosterRoleMetadata.Session(
                            launchShared && launchOrigin!(s.Id, fields.Process) is { } origin ? (origin.Request, origin.LauncherKind) : null,
                            assignmentShared && durableRow is { Activation: var held } ? AssignmentSource(assignmentOf!(held)) : null,
                            observedAt ?? "2000-01-01T00:00:00Z",
                            nameShared ? NameGroup(nameOf!(s.Id), fields.Name) : null),
                    }, ProtocolJson.Options), omitted);
                    return relaySupportsFieldObservedAtV2 && stamp is not null
                        ? Stamped(row, stamp, intents?.At.UtcDateTime.ToString(RosterFieldObservedAt.Format, CultureInfo.InvariantCulture)) : row;
                }
            var omittedGroups = new HashSet<string>(StringComparer.Ordinal);
            var sessions = ordered.Select(e => Project(e, null, omittedGroups)).ToList();
            ReportOmittedGroups(omittedGroups);
            var observedHealth = share && relaySupportsHealth ? healthReading : null;
            // An older relay refuses the unknown laneDelivery member, so it goes only to one that offers rosterLaneDeliveryV1.
            if (observedHealth is not null && !relaySupportsLaneDelivery) { observedHealth = observedHealth with { LaneDelivery = null }; }
            if (observedHealth is not null && !relaySupportsDevBoxKeepAwake) { observedHealth = observedHealth with { DevBoxKeepAwake = null }; }
            if (observedHealth is not null && !relaySupportsHostBuild) { observedHealth = observedHealth with { HostChannel = null, HostArch = null }; }
            if (observedHealth is not null && !relaySupportsHostState) { observedHealth = observedHealth with { ViewOnly = null, DiscoveryHeld = null }; }
            if (observedHealth is not null && !relaySupportsRosterStats) { observedHealth = observedHealth with { RosterStats = null }; }
            if (observedHealth is not null && !relaySupportsLoadBand) { observedHealth = observedHealth with { Load = null }; }
            var invalidHealth = observedHealth?.Fresh(clock.GetUtcNow()) is { } freshHealth && JsonSerializer.SerializeToElement(freshHealth, ProtocolJson.Options) is var sentHealth
                && sentHealth.EnumerateObject().Any() && MachineHealth.Read(sentHealth) is null;
            if (invalidHealth) { observedHealth = null; }
            if (invalidHealth && !invalidHealthReported) { log?.Invoke("fleet machine health: invalid health omitted"); }
            invalidHealthReported = invalidHealth;
            // rosterStats is a band word, so its change wakes a publication; its observation time does not.
            var healthContent = observedHealth is null ? null : new { hostVersion = observedHealth.HostVersion?.Value, updateState = observedHealth.UpdateState?.Value,
                laneDelivery = observedHealth.LaneDelivery is { } stop ? stop.Attention : null, devBoxKeepAwake = observedHealth.DevBoxKeepAwake?.Value,
                hostChannel = observedHealth.HostChannel?.Value, hostArch = observedHealth.HostArch?.Value, viewOnly = observedHealth.ViewOnly?.Value,
                discoveryHeld = observedHealth.DiscoveryHeld?.Since,
                load = observedHealth.Load is { } band ? new { band.Value, band.State } : null, rosterStats = observedHealth.RosterStats?.Value };
            var truncated = held is not null;
            var content = JsonSerializer.Serialize(new { truncated, sessions, launch, health = healthContent }, ProtocolJson.Options);
            if (!force && content == lastContent && elapsed < TimeSpan.FromSeconds(20)) { return false; }
            var seq = ++sequence;
            var at = clock.GetUtcNow();
            var observed = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            var rows = ordered.Select(e => (object)Project(e, observed, new HashSet<string>(), at.UtcDateTime.ToString(RosterFieldObservedAt.Format, CultureInfo.InvariantCulture))).ToArray();
            // Cut 5 (#6129): the lossless shard carrier where the relay offers it; otherwise the legacy record or page set.
            var shards = relaySupportsShards ? ShardPages([.. ordered.Select((e, i) => (e.Session.Id, rows[i]))], launch, observedHealth?.Fresh(at), seq, at, truncated) : null;
            // A relay holding this connection's shard revision refuses legacy records as stale until the host reconnects
            // (roster-views.md), so losing the carrier after a shard page was put ends the connection rather than fall back.
            if (shards is null && shardsPut) { throw new ShardFallbackReconnectException(); }
            // registryShardsV1: the set's signed legacy companion goes first, for readers that cannot take shards.
            IReadOnlyList<JsonElement> records = shards is null ? PublicationPages(rows, launch, observedHealth?.Fresh(at), seq, at, truncated, recordBudget, relaySupportsPages)
                : [.. PublicationPages(rows, launch, observedHealth?.Fresh(at), seq, at, truncated, RegistryStreamProtocol.LegacyMaxRecordBytes, relaySupportsPages: false, companion: true), .. shards];
            shardsPut |= shards is not null;
            var started = clock.GetTimestamp();
            foreach (var record in records)
            {
                ct.ThrowIfCancellationRequested();
                await put(record, ct);
            }
            lastSent = started;
            lastContent = content;
            LastSentHeld = held is not null;
            return true;
        }
        finally { publishing.Release(); }
    }

    // The latest call, finished or not: the list form keeps only a running one, so a finished call comes from the session's history
    // (oldest first) before the client budget, which can drop every entry.
    ToolCall? LatestTool(Session s) => source.GetUnbudgeted(s.Id)?.Activity.History is { Count: > 0 } history ? history[^1] : s.Activity.CurrentTool;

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
