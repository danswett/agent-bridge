using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// One machine of the caller's own account, as the relay's session registry reports it.
// Verified stays false until hostSign exists (design "Signing"); Truncated is the record's own cap flag.
public sealed record FleetMachine(string Id, bool Online, IReadOnlyList<FleetSession> Sessions, bool Truncated = false, bool Verified = false, string? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastSeen = null,
    [property: JsonIgnore] bool HasRegistryRecord = false,
    [property: JsonIgnore] (string Epoch, long Seq, DateTimeOffset At)? Order = null)
{
    // How an offline host said it starts (StartModes: boot or logon), from the relay's roster; null while online or unsaid.
    [JsonIgnore] public string? Start { get; init; }
    // In the relay's presence now, whatever Online (settled registry liveness) says: with no current signed record, it is connecting.
    [JsonIgnore] public bool InPresence { get; init; }
    [JsonIgnore] internal bool ExpiredRead { get; init; }
    [JsonIgnore] internal string? MessagingTrust { get; init; }
    [JsonIgnore] internal bool ConnectionUnavailable { get; init; }
    [JsonIgnore] internal bool Rehydrated { get; init; }
    // A shard-carrier revision's per-page coverage (cut 6); null for a legacy record. Never aggregated across machines.
    [JsonIgnore] public IReadOnlyList<bool>? PageComplete { get; init; }
    JsonElement? launch;
    [JsonIgnore] public JsonElement? Launch { get => Online && HasRegistryRecord ? launch : null; init => launch = value; }
    MachineHealth? health;
    [JsonIgnore] internal Func<MachineHealth?>? HealthReader { get; init; }
    [JsonIgnore] public MachineHealth? Health { get => HealthReader is { } read ? read() : health; init => health = value; }
}

// Where a lookup row came from when no roster record says (Decision 4): it may route a send, which re-fences, but never counts
// in sessionsByState nor qualifies a decision.
public sealed record FleetActivityHint(string Source, DateTimeOffset At);

public sealed record FleetSession(string Node, string? Name, string State, DateTimeOffset Since, string? Id = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
    [property: JsonIgnore] SessionEvidence? Evidence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionRole = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DisplayRole = null,
    [property: JsonIgnore] JsonElement? Metadata = null,
    [property: JsonIgnore] RosterFieldObservedAt? FieldObservedAt = null,
    [property: JsonIgnore] string? StartedAt = null)
{
    [JsonIgnore] internal FleetDecisionFields? Decisions { get; init; }
    // A routing hint, not a state (Decision 4, #6397): a row known only from authenticated activity reads unknown with this.
    [JsonIgnore] public FleetActivityHint? Activity { get; init; }
    [JsonIgnore] public RosterSessionHealth? HealthData { get; init; }
    [JsonIgnore] public ContextWindowUse? ContextUse { get; init; }
    // What a waiting row waits on (Decision 4, #6397); a legacy awaitingAnswer row reads as waiting with a form wait.
    [JsonIgnore] public FleetWait? Wait { get; init; }
    // Messages to it wait behind a draft in its input box (rosterLaneHoldV1).
    [JsonIgnore] public FleetLaneHold? LaneHold { get; init; }
    // Its latest tool call, by category (rosterLastToolV1, roster cut 14).
    [JsonIgnore] public FleetLastTool? LastTool { get; init; }
    // Its latest turn (rosterTurnV1, roster cut 14).
    [JsonIgnore] public FleetTurn? Turn { get; init; }
    // Mail its headless keeper holds behind its open turn (rosterTurnHoldV1).
    [JsonIgnore] public FleetTurnHold? TurnHold { get; init; }
    // The exact session its launch replaced (rosterReplacesV1).
    [JsonIgnore] public string? Replaces { get; init; }
    // That id, then every older one its launch knew of (rosterReplacesChainV1, slice D).
    [JsonIgnore] public IReadOnlyList<string>? ReplacesChain { get; init; }
    internal IReadOnlyList<string> Lineage => ReplacesChain ?? (Replaces is { } id ? [id] : []);
    // When it last did its own work, and its agent last made progress (rosterActivityTimesV1, roster cut 14).
    [JsonIgnore] public DateTimeOffset? LastActivityAt { get; init; }
    [JsonIgnore] public DateTimeOffset? LastProgressAt { get; init; }
    // Which agent it runs (rosterExecutionIdentityV1) and why its mail rings no doorbell (rosterDoorbellV1, #8544).
    [JsonIgnore] public string? AgentKind { get; init; }
    [JsonIgnore] public string? Doorbell { get; init; }
}

public sealed record FleetWait(string Kind, DateTimeOffset Since);

public sealed record FleetTurn(string Id, DateTimeOffset StartedAt, bool Running);

public sealed record FleetTurnHold(DateTimeOffset Since, int Held, int Urgent);

public sealed record FleetLastTool(string Kind, string State, DateTimeOffset StartedAt, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? EndedAt);

public sealed record FleetLaneHold(string Kind, DateTimeOffset Since);

public interface IFleetRoster
{
    Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct);
}

public sealed record FleetRosterSnapshot(string FleetScope, IReadOnlyList<FleetMachine> Machines)
{
    [JsonIgnore] internal Func<Func<object>, object>? Completion { get; init; }
    internal object CompleteRead(Func<object> build) => Completion is { } complete ? complete(build) : build();
}

public interface IScopedFleetRoster : IFleetRoster
{
    Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct);
    Task<FleetRosterSnapshot> ReadDisplayAsync(CancellationToken ct) => ReadScopedAsync(ct);
    Task<FleetRosterSnapshot> ReadForIdAsync(string id, string? machine, CancellationToken ct) => ReadScopedAsync(ct);
    // #6577: retained last-known history is held and nothing newer is published yet.
    bool HasRetainedDisplay => false;
    // #9119 review: this account's rows a restarted host restored from its checkpoint, until they expire, kept after publication.
    IReadOnlyList<FleetMachine> Restored(string account) => [];
}

// Reads locally published views of the host's relay connection, which is the host's own account: the relay
// never sends another account's machines. Once this host holds a pinned, verified device roster,
// only that roster's serving hosts are read (#2643); with no pin, rows pass unverified as before.
public sealed partial class RelayFleetRoster : IScopedFleetRoster
{
    public static readonly TimeSpan CacheAge = TimeSpan.FromHours(24);
    ILocalFleetRegistry? relay;
    readonly Func<RosterVerifier?>? signedRoster;
    readonly Func<RosterVerifier?>? healthRoster;
    readonly Func<string?>? currentAccount;
    readonly TimeProvider clock;
    readonly object accountGate;
    // One accumulator may be shared by the host's readers (init), so RosterStats counts every read once.
    internal RosterReadMetrics ReadMetrics { get; init; }
    // The roster as last published, for RosterStats (not a read, so not counted); null while there is none.
    internal IReadOnlyList<FleetMachine>? PublishedMachines => Volatile.Read(ref published)?.Machines;
    long connectionEpoch;
    readonly Dictionary<string, (FleetMachine Machine, long Seen)> cache = new(StringComparer.Ordinal);

    public RelayFleetRoster(Func<RosterVerifier?>? verifiedRoster = null, TimeProvider? time = null, object? accountGate = null, Func<string?>? currentAccount = null,
        Func<RosterVerifier?>? verifiedHealth = null, Action<string>? log = null, string? checkpointPath = null)
    {
        signedRoster = verifiedRoster;
        healthRoster = verifiedHealth ?? verifiedRoster;
        this.currentAccount = currentAccount;
        clock = time ?? TimeProvider.System;
        this.accountGate = accountGate ?? new();
        ReadMetrics = new(log ?? HostLog.Write, clock);
        this.checkpointPath = checkpointPath;
        retentionLog = log ?? HostLog.Write;
        RestoreCheckpoint();
    }

    // design/fleet-session-registry.md "Offline machines and the cache": a machine's last accepted
    // rows stay, offline and stale, until it leaves the signed roster or the relay's lists, or for
    // CacheAge, measured on the monotonic clock so a wall-clock correction cannot stretch or cut it
    // (`at` is protocol ordering only). Within an epoch seq never falls (a jump is just a newer whole
    // snapshot); a new epoch needs a later `at`. Once an order is cached, a record whose own order is
    // missing or malformed is refused too, so the relay cannot erase it. A refused record leaves the
    // last accepted rows stale.
    public IReadOnlyList<FleetMachine> Read(IEnumerable<JsonElement> frames, bool enforceFreshness = false)
    {
        lock (cache) { return Settle(Parse(frames, Members(), healthSource: healthRoster).ToList(), enforceFreshness); }
    }

    HashSet<string>? Members() => signedRoster?.Invoke() is { } roster ? Hosts(roster) : null;

    // Caller holds the cache lock. A machine that stays fresh and accepted is returned as the same instance.
    List<FleetMachine> Settle(List<FleetMachine> machines, bool enforceFreshness)
    {
        var now = clock.GetTimestamp();
        var listed = machines.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in cache.Keys.Where(id => !listed.Contains(id) || clock.GetElapsedTime(cache[id].Seen, now) >= CacheAge).ToList()) { cache.Remove(id); }
        for (var i = 0; i < machines.Count; i++)
        {
            var m = machines[i];
            if (enforceFreshness && m.HasRegistryRecord && (m.Order is not { } order || (order.At - clock.GetUtcNow()).Duration() > FleetRegistryReader.LiveWindow))
            { machines[i] = m = m with { Sessions = [], Online = false, Verified = false, HasRegistryRecord = false, ExpiredRead = true }; }
            FleetMachine? held = cache.TryGetValue(m.Id, out var c) ? c.Machine : null;
            if (m.Rehydrated && held is null || m.Online && m.HasRegistryRecord && (held?.Rehydrated == true || held?.Order is not { } a || m.Order is { } b && (a.Epoch == b.Epoch ? b.Seq >= a.Seq : b.At > a.At)))
            {
                cache[m.Id] = (m, now);
            }
            else if (held is not null)
            {
                // A fresh online record refused as out of order is a stale read, not offline history.
                machines[i] = held with { Online = false, Verified = false, HasRegistryRecord = false, ExpiredRead = m.ExpiredRead || m.Online && m.HasRegistryRecord, Name = m.Name ?? held.Name, LastSeen = m.LastSeen ?? held.LastSeen,
                    Start = m.Start, InPresence = m.InPresence };
            }
        }
        return machines;
    }

    // Serving host devices; the roster reader holds the verifier's lock while it changes it.
    static HashSet<string> Hosts(RosterVerifier roster)
    {
        lock (roster)
        {
            return roster.Serving.Where(p => roster.Graph[p.Value].Body.Device?.Kind == "host").Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        }
    }

    // Only the same authenticated account may retain display history across connections.
    public void Attach(RelayClient? connection)
    {
        connection?.StartRegistryStream();
        AttachRegistry(connection is null ? null : new RelayLocalFleetRegistry(connection));
    }

    internal void AttachRegistry(ILocalFleetRegistry? connection)
    {
        lock (accountGate)
        lock (cache)
        {
            if (relay is { } previous) { previous.RegistryChanged -= Refresh; previous.PresenceChanged -= PresenceUpdated; }
            var account = connection?.AccountId ?? currentAccount?.Invoke();
            if (string.IsNullOrWhiteSpace(account) || account != Volatile.Read(ref retained)?.View.Account)
            { cache.Clear(); previousRegistry = null; Volatile.Write(ref retained, null); }
            removed.Clear(); reduced = new(StringComparer.Ordinal); publicationError = null; Volatile.Write(ref published, null); connectionEpoch++;
            Volatile.Write(ref relay, connection);
            if (connection is not null) { connection.RegistryChanged += Refresh; connection.PresenceChanged += PresenceUpdated; }
        }
        Refresh();
    }

    public async Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => (await ReadScopedAsync(ct)).Machines;

    public async Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct)
    {
        return await ReadMeasuredAsync(Volatile.Read(ref relay), Volatile.Read(ref published), ct);
    }

    internal LiteFleetConnection? CaptureMessagingConnection()
    {
        lock (accountGate)
        {
            var current = Volatile.Read(ref relay);
            var epoch = connectionEpoch;
            var view = Volatile.Read(ref published);
            return current is null ? null : new(current.AccountId, view?.Presence.Presence ?? current.Snapshot.Presence,
                ct => ReadMeasuredAsync(current, view, ct), () => epoch == Volatile.Read(ref connectionEpoch) && ReferenceEquals(current, Volatile.Read(ref relay)),
                (id, machine, ct) => ReadMeasuredAsync(current, view, ct, id, machine));
        }
    }

    // Known-only machines have no sessions; registry liveness and supplied metadata take precedence.
    // A machine outside `members` is skipped before its record is read. `reuse` may return an earlier
    // session for a row (by index) whose bytes are unchanged.
    public static IReadOnlyList<FleetMachine> Parse(IEnumerable<JsonElement> frames, IReadOnlySet<string>? members = null, RosterVerifier? healthRoster = null,
        Func<RosterVerifier?>? healthSource = null, Func<int, JsonElement, FleetSession?>? reuse = null)
    {
        var machines = new List<FleetMachine>();
        var known = new List<FleetMachine>();
        foreach (var f in frames)
        {
            if (f.TryGetProperty("known", out var k) && k.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in k.EnumerateArray())
                {
                    if (!entry.TryGetProperty("machine", out var km) || km.GetString() is not { } knownId || members?.Contains(knownId) == false) { continue; }
                    known.Add(new FleetMachine(knownId, entry.TryGetProperty("online", out var knownOnline) && knownOnline.ValueKind == JsonValueKind.True, [],
                        Name: MachineName(entry), LastSeen: LastSeen(entry)));
                }
            }
            if (!f.TryGetProperty("machine", out var m) || m.GetString() is not { } id || members?.Contains(id) == false) { continue; }
            machines.Add(ReadMachine(id, f, f.TryGetProperty("record", out var r) ? r : null, healthRoster, healthSource, reuse));
        }
        foreach (var entry in known)
        {
            var index = machines.FindIndex(m => m.Id == entry.Id);
            if (index < 0) { machines.Add(entry); }
            else
            {
                var machine = machines[index];
                // A fallback name must not change legacy session or find replies.
                machines[index] = machine with
                {
                    Name = machine.Name ?? (machine.Sessions.Count == 0 ? entry.Name : null),
                    LastSeen = machine.LastSeen ?? entry.LastSeen,
                };
            }
        }
        return machines;
    }

    // One registry machine: name, online and lastSeen come from `header`; sessions, order, launch and health from `rec`.
    internal static FleetMachine ReadMachine(string id, JsonElement header, JsonElement? rec, RosterVerifier? healthRoster,
        Func<RosterVerifier?>? healthSource, Func<int, JsonElement, FleetSession?>? reuse)
    {
        var name = MachineName(header);
        var stale = header.TryGetProperty("stale", out var st) && st.ValueKind == JsonValueKind.True;
        var sessions = new List<FleetSession>();
        var truncated = false;
        var hasRegistryRecord = false;
        (string, long, DateTimeOffset)? order = null;
        JsonElement? launch = null;
        JsonElement? healthRecord = null;
        IReadOnlyList<bool>? pageComplete = null;
        if (rec is { ValueKind: JsonValueKind.Object } sr && sr.TryGetProperty("view", out _))
        {
            // Cut 6 (#6121): a shard-carrier revision, assembled whole or not at all; incomplete is never a negative answer.
            hasRegistryRecord = !stale;
            order = Order(sr);
            var assembly = AssembleShards(id, sr, healthSource is null ? healthRoster : healthSource());
            truncated = assembly is not { Complete: true };
            pageComplete = assembly?.PageComplete;
            // A group that is valid JSON but not a session row refuses this machine's revision, not the whole fleet view.
            try { foreach (var s in assembly?.Rows ?? []) { sessions.Add(ReadSession(s, order?.Item2 ?? 0)); } }
            catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or JsonException
                or InvalidDataException or ArgumentException or OverflowException)
            { (assembly, truncated, pageComplete) = (null, true, null); sessions.Clear(); }
            launch = hasRegistryRecord && assembly?.Launch is { } offer && FleetLaunchOffers.Valid(offer) ? offer : null;
        }
        else if (rec is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("sessions", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            hasRegistryRecord = !stale;
            truncated = r.TryGetProperty("truncated", out var tr) && tr.ValueKind == JsonValueKind.True;
            order = Order(r);
            foreach (var s in list.EnumerateArray())
            {
                sessions.Add(reuse?.Invoke(sessions.Count, s) ?? ReadSession(s, order?.Item2 ?? 0));
            }
            launch = hasRegistryRecord && r.TryGetProperty("launch", out var offer) && FleetLaunchOffers.Valid(offer) ? offer.Clone() : null;
            // An assembled page set (RelayRegistryCache) keeps its signed page 0 as `head`, used only for the same order.
            healthRecord = hasRegistryRecord && r.TryGetProperty("health", out _) ? (r.TryGetProperty("head", out var head) && head.ValueKind == JsonValueKind.Object
                && new[] { "epoch", "seq", "at" }.All(k => head.TryGetProperty(k, out var x) && r.TryGetProperty(k, out var y) && x.GetRawText() == y.GetRawText()) ? head : r).Clone() : null;
        }
        return new FleetMachine(id, !stale && header.TryGetProperty("online", out var on) && on.ValueKind == JsonValueKind.True, sessions.ToImmutableList(), truncated, Name: name, LastSeen: LastSeen(header), HasRegistryRecord: hasRegistryRecord, Order: order)
        { Rehydrated = stale, InPresence = header.TryGetProperty("present", out var present) && present.ValueKind == JsonValueKind.True, Start = header.TryGetProperty("start", out var start) && start.ValueKind == JsonValueKind.String ? StartModes.Clean(start.GetString()) : null, Launch = launch, HealthReader = healthRecord is { } record ? () => ReadHealth(healthSource is null ? healthRoster : healthSource(), id, record) : null, PageComplete = pageComplete };
    }

    // The relay's own format (RosterFields): a 16-digit lowercase hex epoch and seq from 1.
    static (string, long, DateTimeOffset)? Order(JsonElement r) =>
        r.TryGetProperty("epoch", out var ep) && ep.ValueKind == JsonValueKind.String && ep.GetString() is { Length: 16 } epoch && epoch.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))
        && r.TryGetProperty("seq", out var sq) && sq.ValueKind == JsonValueKind.Number
        && sq.TryGetInt64(out var seq) && seq >= 1 && r.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.String && at.TryGetDateTimeOffset(out var stamp)
            ? (epoch, seq, stamp) : null;

    // A pure function of the row's bytes, so the reducer may reuse it for an identical row.
    static FleetSession ReadSession(JsonElement s, long seq = 0)
    {
        var since = s.GetProperty("since").GetDateTimeOffset();
        var state = s.TryGetProperty("state", out var published) && published.ValueKind == JsonValueKind.String ? published.GetString()! : "unknown";
        // The legacy alias is exactly a form wait; the state vocabulary stays six (Decision 4).
        var wait = state == RegistrySessionStates.AwaitingAnswer ? new FleetWait(RosterWait.Form, since)
            : RosterWait.Read(s) is { } w ? new FleetWait(w.Kind, w.Since) : null;
        return new FleetSession(s.GetProperty("node").GetString()!, s.TryGetProperty("name", out var n) ? n.GetString() : null,
            wait is null ? state : "waiting", since, s.TryGetProperty("id", out var sid) ? sid.GetString() : null,
            s.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String ? model.GetString() : null, ReadDisplayEvidence(s),
            s.TryGetProperty("sessionId", out var fullId) && fullId.ValueKind == JsonValueKind.String ? fullId.GetString() : null,
            s.TryGetProperty("sessionRole", out var role) && role.ValueKind == JsonValueKind.String ? SessionRoles.Known(role.GetString()) : null,
            s.TryGetProperty("displayRole", out var display) && display.ValueKind == JsonValueKind.String ? DisplayRoles.Known(display.GetString()) : null,
            s.TryGetProperty("metadata", out var metadata) ? RosterRoleMetadata.Read(metadata, s.TryGetProperty("name", out _)) : null, RosterFieldObservedAt.Read(s), StartedAt(s))
        { Decisions = FleetDecisionFields.Read(s, seq), HealthData = RosterSessionHealth.Read(s), ContextUse = ReadContextUse(s), Wait = wait,
            LaneHold = RosterLaneHold.Read(s) is { } hold ? new FleetLaneHold(hold.Kind, hold.Since) : null,
            LastTool = RosterLastTool.Read(s) is { } tool ? new FleetLastTool(tool.Kind, tool.State, tool.StartedAt, tool.EndedAt) : null,
            Turn = RosterTurn.Read(s) is { } turn ? new FleetTurn(turn.Id, turn.StartedAt, turn.Running) : null,
            TurnHold = RosterTurnHold.Read(s) is { } turnHold ? new FleetTurnHold(turnHold.Since, turnHold.Held, turnHold.Urgent) : null,
            // An invalid chain voids the row's whole lineage, as the relay's catalog refuses the row, so replaces alone never stands in.
            Replaces = RosterReplaces.ValidChainRow(s) ? RosterReplaces.Read(s) : null, ReplacesChain = RosterReplaces.ReadChain(s),
            AgentKind = RosterExecutionIdentity.ReadKind(s), Doorbell = RosterDoorbell.Read(s),
            LastActivityAt = RosterActivityTimes.Read(s)?.Activity, LastProgressAt = RosterActivityTimes.Read(s)?.Progress };
    }

    // Only the closed, valid measurement (roster.md "contextUse"); anything else is unknown.
    static ContextWindowUse? ReadContextUse(JsonElement s) =>
        RosterModelContext.Valid(s) && s.TryGetProperty("contextUse", out var use)
            ? new(use.GetProperty("windowTokens").GetInt64(), use.GetProperty("usedTokens").GetInt64(), use.GetProperty("percent").GetDouble(), use.GetProperty("coverage").GetString()!)
            : null;

    static SessionEvidence? ReadDisplayEvidence(JsonElement row)
    {
        if (!row.TryGetProperty("errorSupport", out var support) || support.ValueKind != JsonValueKind.String || support.GetString() is not ("durable-v1" or "unknown"))
        { return SessionEvidence.Read(row, futureAttention: true); }
        // Durable errors belong to decision evidence, not the legacy lane-parked wire shape.
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in row.EnumerateObject()) { if (!property.NameEquals("error")) { property.WriteTo(writer); } }
            writer.WriteEndObject();
        }
        using var display = JsonDocument.Parse(buffer.WrittenMemory);
        return SessionEvidence.Read(display.RootElement, futureAttention: true);
    }

    // The host's observed process start (fleet-registry-extension.md): a resume as a new process under the same
    // session ID publishes a new one. Kept only in its exact published form; anything else is unknown.
    static string? StartedAt(JsonElement s) =>
        s.TryGetProperty("startedAt", out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: 20 } text
        && DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _) ? text : null;

    static MachineHealth? ReadHealth(RosterVerifier? roster, string id, JsonElement record)
    {
        if (roster is null || !record.TryGetProperty("health", out var health)
            || !record.TryGetProperty("machine", out var machine) || machine.ValueKind != JsonValueKind.String || machine.GetString() != id) { return null; }
        lock (roster)
        {
            return roster.AcceptHostSign && roster.Serving.TryGetValue(id, out var add) && !roster.SignerKeyCollides(add)
                && roster.Graph[add].Body.Device is { Kind: RosterKinds.Host, HostSign: { } key }
                && FleetRecordSigning.Verify(record, key) ? MachineHealth.Read(health) : null;
        }
    }

    static DateTimeOffset? LastSeen(JsonElement frame) =>
        frame.TryGetProperty("lastSeen", out var value) && value.ValueKind != JsonValueKind.Null ? value.GetDateTimeOffset() : null;

    static string? MachineName(JsonElement frame)
    {
        if (!frame.TryGetProperty("name", out var value) || value.ValueKind != JsonValueKind.String) { return null; }
        string? name;
        // GetString rejects unpaired JSON surrogate escapes before rune validation can inspect them.
        try { name = value.GetString(); }
        catch (InvalidOperationException) { return null; }
        if (name is not { Length: > 0 and <= 64 }) { return null; }
        var rest = name.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out var used) != OperationStatus.Done
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) { return null; }
            rest = rest[used..];
        }
        var trimmed = name.Trim();
        return trimmed.Length > 0 ? trimmed : null;
    }
}

public sealed record FleetListSession(string Machine, string Node, string State, DateTimeOffset Since, long SecondsInState, bool MachineOnline,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MachineName = null,
    [property: JsonIgnore] SessionEvidence? Evidence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Trust = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionRole = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionRoleTrust = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DisplayRole = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RosterFieldObservedAt? FieldObservedAt = null)
{
    static readonly JsonElement True = JsonSerializer.SerializeToElement(true);
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Model { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Compactions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? TranscriptBytes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TranscriptBytesUnavailable { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Effort { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ContextTier { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SessionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ContextWindowUse? ContextUse { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FleetWait? Wait { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FleetLaneHold? LaneHold { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FleetLastTool? LastTool { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FleetTurn? Turn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FleetTurnHold? TurnHold { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Replaces { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? ReplacesChain { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? LastActivityAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? LastProgressAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AgentKind { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Doorbell { get; init; }

    // A row from an offline machine is only ever its cached last copy, so it is always stale.
    [JsonExtensionData] public Dictionary<string, JsonElement>? EvidenceFields
    {
        get
        {
            var fields = Evidence?.Copy();
            if (!MachineOnline) { (fields ??= new(StringComparer.Ordinal))["stale"] = True; }
            return fields;
        }
    }
}

public sealed record FleetListMachine(string Machine, string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MachineName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastSeen, bool Complete,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MachineHealth? Health = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, int>? SessionsByState = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? ConnectionUnavailable { get; init; }
    // For the Fleet page, from the roster only (owner, Dec 15). Connecting: in the relay's presence, its signed record not yet in.
    // Start: an offline host's start mode (boot or logon). A machine's launch offers stay with fleet.list launchOptions (up to 4 KiB
    // each, too much to repeat on every page's machine summaries).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Connecting { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Start { get; init; }
    // #6219: an offline or silent machine's last signed version and update state; each absent while that field is live in health.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FleetLastKnown? LastKnown { get; init; }
    // Audit item 5: the host-level attention item while that host has stopped lane delivery; gone once it resumes or goes stale.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Attention => (Health?.LaneDelivery?.Attention, Health?.DevBoxKeepAwake) switch
    {
        ({ } lane, not null) => lane + "; Dev Box may hibernate",
        ({ } lane, null) => lane,
        (null, not null) => "Dev Box may hibernate",
        _ => null,
    };
}

// #6219: what a machine's last verified signed record said about its build, kept for display once that record is no longer live. Only
// observations no later than the live window ahead count; each keeps its own observedAt. Never current health, never a grant.
public sealed record FleetLastKnown(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HealthObservation? HostVersion,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HealthObservation? UpdateState)
{
    internal static FleetLastKnown? From(MachineHealth? health, MachineHealth? live, DateTimeOffset now)
    {
        HealthObservation? Past(HealthObservation? observation, HealthObservation? current) =>
            current is null && observation is not null && observation.ObservedAt - now <= MachineHealth.LiveWindow ? observation : null;
        var (version, update) = (Past(health?.HostVersion, live?.HostVersion), Past(health?.UpdateState, live?.UpdateState));
        return version is null && update is null ? null : new(version, update);
    }

    // The most a later page's recomputed lastKnown can carry from this signed health, for sizing pages.
    internal static FleetLastKnown? Widest(MachineHealth? health) =>
        health?.HostVersion is null && health?.UpdateState is null ? null : new(health.HostVersion, health.UpdateState);
}

// The fleet.list pipe op (#1412, design/fleet-session-registry.md slice 4): an agent that passed
// agent.hello lists its own account's sessions. The reply is built field by field from
// FleetListSession, so nothing else the registry or a session holds can reach the agent.
public sealed partial class FleetList(AgentCredentials? credentials, IFleetRoster? roster, TimeProvider? time = null, AgentAuditLog? audit = null,
    IScopedFleetRoster? messagingRoster = null)
{
    public const string Op = "fleet.list";
    public const string FindOp = "fleet.find";
    IFleetRoster? RoutingRoster => messagingRoster ?? roster;
    internal IScopedFleetRoster? WarningRoster => roster as IScopedFleetRoster;
    internal bool PlatformSupported { get; init; } = OperatingSystem.IsWindows();
    // Unset: the legacy backoff waits on real time, as before; an opted-in wait (waitMs) waits on the lookup's own clock.
    internal Func<TimeSpan, CancellationToken, Task>? LookupRetryDelay { get; init; }
    internal Action<string> LogLookup { get; init; } = HostLog.Write;

    // Battery B10 (#7704): one line per answer, none for the same lookup answered the same way again within LookupLogEvery.
    static readonly TimeSpan LookupLogEvery = TimeSpan.FromMinutes(10);
    const int LookupLogKeep = 256;
    readonly Dictionary<(string Id, string? Machine), (string Outcome, long At)> lookupsLogged = [];

    bool LookupChangedSince(string id, string? machine, string outcome)
    {
        var clock = time ?? TimeProvider.System;
        var now = clock.GetTimestamp();
        lock (lookupsLogged)
        {
            if (lookupsLogged.TryGetValue((id, machine), out var last) && last.Outcome == outcome && clock.GetElapsedTime(last.At, now) < LookupLogEvery) { return false; }
            if (lookupsLogged.Count >= LookupLogKeep) { lookupsLogged.Clear(); }
            lookupsLogged[(id, machine)] = (outcome, now);
            return true;
        }
    }
    // Wakes an opted-in fleet.find wait when the routing registry publishes; null leaves only the fallback poll.
    internal Func<Task>? LookupChanged { get; init; }
    // fleet.find's optional waitMs cap (#6877): longer than a relay blip, inside a client's reply wait.
    public const int MaxFindWaitMs = 35_000;

    // What this host's own sessions find asks for (#6877): one wait that rides out a 30-second relay or host outage, and a reply
    // wait with room for it (a local request otherwise gives up after 15 s). An outage that outlasts it still refuses, never notFound.
    public const int ClientFindWaitMs = 30_000;
    public static readonly TimeSpan ClientFindReplyTimeout = TimeSpan.FromMilliseconds(MaxFindWaitMs + 10_000);
    static readonly TimeSpan FindWaitPoll = TimeSpan.FromSeconds(2);

    // Notification only: the required audit append succeeds before this hook or any roster read.
    public Action<string>? AuditFleetList { get; set; }
    // Counts every fleet.list and fleet.find call with its outcome and latency (owner, Dec 15).
    internal RosterStats? Stats { get; set; }

    // Who reads: an agent connection's credential, or the person in the local app (Chief ruling (A), Dec 15: read-only, the same projection,
    // include, paging and audit; no write or launch rights). LocalApi decides person; a person read has no credential to complete or keep live.
    internal sealed record Reader(AgentCredential? Agent, string Principal, string Key);
    internal const string PersonPrincipal = "person:local";

    public async Task<object?> HandleAsync(IProtocolChannel channel, JsonElement data, CancellationToken ct = default, AgentAuditLog? auditLog = null,
        bool person = false)
    {
        var laps = new Laps(time ?? TimeProvider.System);
        var mode = "list";
        var ok = false;
        try
        {
            // The audit append is the only disk write a listing makes.
            Reader caller;
            try { caller = Authorize(channel, Op, auditLog ?? audit, person); }
            finally { laps.Lap("audit"); }
            // Only include, fresh and page are read; a principal or account in the body is ignored. Names are what a
            // person typed, so they come only when asked for (design §5.8).
            var withNames = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("include", out var inc) && inc.ValueKind == JsonValueKind.String && inc.GetString() == "content";
            // A fresh name fence needs the latest fully published local stream, never a network get.
            using var fresh = RegistryReads.Scope(IsFresh(data));
            AuditFleetList?.Invoke(caller.Principal);
            object? result;
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("view", out _))
            { mode = "roles"; result = await RolesAsync(data, caller, ct); }
            else if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("launchOptions", out var target))
            { mode = "launchOptions"; result = await LaunchOptionsAsync(data, target, caller, ct); }
            else if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("canRun", out _))
            { mode = "canRun"; result = await CanRunAsync(data, caller, ct); }
            else if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("page", out var page))
            { mode = "page"; result = await PageAsync(channel, page, withNames, caller, laps, ct); }
            else { result = await ListAsync(withNames, caller, laps, ct); }
            ok = true;
            return result;
        }
        finally { SaySlow(laps, mode, ok, auditLog ?? audit); Stats?.FleetList(ok, laps.Total); }
    }

    // A slow call gets one host.log line of stage times: stage names and milliseconds only, never a caller, session,
    // machine or name. A burst says one line per window and counts the slow calls it held back.
    static readonly TimeSpan SlowCall = TimeSpan.FromMilliseconds(250);
    static readonly TimeSpan SlowLineEvery = TimeSpan.FromSeconds(10);
    readonly object slowGate = new();
    long? slowSaid;
    int slowHeld;

    sealed class Laps
    {
        readonly long started;
        long last;
        readonly StringBuilder stages = new();
        public Laps(TimeProvider clock) { Clock = clock; started = last = clock.GetTimestamp(); }
        public TimeProvider Clock { get; }
        public TimeSpan Total => Clock.GetElapsedTime(started);
        public void Lap(string stage)
        {
            var now = Clock.GetTimestamp();
            stages.Append(CultureInfo.InvariantCulture, $" {stage}={(long)Clock.GetElapsedTime(last, now).TotalMilliseconds}ms");
            last = now;
        }
        public override string ToString() => stages.ToString();
    }

    void SaySlow(Laps laps, string mode, bool ok, AgentAuditLog? sink)
    {
        var total = laps.Total;
        if (total < SlowCall || sink is null) { return; }
        string line;
        lock (slowGate)
        {
            var now = laps.Clock.GetTimestamp();
            if (slowSaid is { } said && laps.Clock.GetElapsedTime(said, now) < SlowLineEvery) { slowHeld++; return; }
            line = string.Create(CultureInfo.InvariantCulture,
                $"fleet.list slow: total={(long)total.TotalMilliseconds}ms{laps} mode={mode} {(ok ? "ok" : "failed")} held={slowHeld}");
            slowSaid = now;
            slowHeld = 0;
        }
        sink.Say(line);
    }

    static bool IsFresh(JsonElement data) => data.ValueKind == JsonValueKind.Object && data.TryGetProperty("fresh", out var f) && f.ValueKind == JsonValueKind.True;

    // Only the exact-ID branch routes. An own-account lite match is
    // routing metadata, never roster verification; its distinct trust is for messaging only.
    // RosterStats: every call is counted, from before authorization, with the outcome FindCoreAsync reached (refused when it stopped
    // before a lookup ran).
    public async Task<object?> FindAsync(IProtocolChannel channel, JsonElement data, CancellationToken ct = default, AgentAuditLog? auditLog = null,
        bool person = false)
    {
        var clock = time ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var counted = new System.Runtime.CompilerServices.StrongBox<string>("refused");
        try { return await FindCoreAsync(channel, data, counted, ct, auditLog, person); }
        catch (OperationCanceledException) when (counted.Value == "refused") { counted.Value = "cancelled"; throw; }
        finally { Stats?.FleetFind(counted.Value ?? "refused", clock.GetElapsedTime(started)); }
    }

    async Task<object?> FindCoreAsync(IProtocolChannel channel, JsonElement data, System.Runtime.CompilerServices.StrongBox<string> counted, CancellationToken ct, AgentAuditLog? auditLog,
        bool person)
    {
        var caller = Authorize(channel, FindOp, auditLog ?? audit, person);        var discovery = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("displayRole", out _) ? ReadDiscovery(data) : null;
        var sessionId = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("sessionId", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        // A role is checked here with the other selectors; its seat is read only once every other input has passed.
        var role = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("role", out var named) ? RoleSelector(data, named) : null;
        // #6865 slice 4b: a class and a typed subject resolve the subject's custody holder, custody first.
        var custody = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("roleClass", out var custodyClass) ? CustodySelector(data, custodyClass) : ((string RoleClass, JsonElement Subject)?)null;
        var follow = false;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("followSuccessor", out var f))
        {
            if (f.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || f.GetBoolean() && (discovery is not null || role is not null || custody is not null))
            { throw new InvalidOperationException("refused: fleet.find followSuccessor is a boolean and needs a sessionId"); }
            follow = f.GetBoolean();
        }
        var target = JsonSerializer.Serialize(sessionId is { Length: > 64 } ? sessionId[..(char.IsHighSurrogate(sessionId[63]) ? 63 : 64)] + "..." : sessionId ?? "<missing>");
        if (discovery is null && role is null && custody is null && (sessionId is null || !FleetSessionMatch.IsId(sessionId) || data.TryGetProperty("name", out _) || data.TryGetProperty("machineName", out _)))
        { throw new InvalidOperationException($"refused: fleet.find sessionId {target} needs an exclusive session ID; names never route"); }
        string? machine = null;
        if (data.TryGetProperty("machine", out var m) && m.ValueKind != JsonValueKind.Null)
        {
            machine = m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            if (machine is null || !Wire.IsDeviceId(machine))
            {
                throw new InvalidOperationException($"refused: fleet.find sessionId {target}: machine must be an exact device ID");
            }
        }
        AuditFleetList?.Invoke(caller.Principal);
        TimeSpan? wait = null;
        if (data.TryGetProperty("waitMs", out var w))
        {
            if (w.ValueKind != JsonValueKind.Number || !w.TryGetInt32(out var ms) || ms is < 0 or > MaxFindWaitMs)
            { throw new InvalidOperationException($"refused: fleet.find waitMs must be an integer from 0 to {MaxFindWaitMs}"); }
            wait = TimeSpan.FromMilliseconds(ms);
        }
        if (RoutingRoster is not IScopedFleetRoster scoped) { throw new InvalidOperationException("refused: fleet.find needs an authenticated account-scoped registry"); }
        SeatHolder? seat = null;
        if (role is not null) { seat = await HolderAsync(role, ct); sessionId = seat.HolderSessionId; }
        long? custodyRevision = null;
        string? custodyAccount = null;
        Func<bool>? custodyCurrent = null;
        if (custody is { } c)
        {
            var (held, revision, account, current) = await CustodyHolderAsync(c.RoleClass, c.Subject, ct);
            (seat, custodyRevision, sessionId, custodyAccount, custodyCurrent) = (held, revision, held.HolderSessionId, account, current);
        }
        var clock = time ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var outcome = "unavailable";
        using var pin = sessionId is not null ? RegistryReads.PinAccount() : null;
        // By custody, the registry is read only for the account the custody and its seat were read for (gpt #7216 P1).
        if (custodyAccount is not null) { RegistryReads.LookupAccount!.Value = custodyAccount; }
        // A client that hangs up ends the wait: no further registry read or backoff runs for it (#6877).
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task UntilGone(Task work)
        {
            if (await Task.WhenAny(work, channel.Closed) != work) { gone.Cancel(); throw new OperationCanceledException(gone.Token); }
            await work;
        }
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                // Captured before the read, so a publication between a failed read and the wait still wakes it.
                var change = wait is null ? null : LookupChanged?.Invoke();
                try
                {
                    // A negative ID answer needs the current publication, not an earlier usable capture.
                    using var fresh = RegistryReads.Scope(sessionId is not null || IsFresh(data));
                    var read = sessionId is null ? scoped.ReadScopedAsync(gone.Token) : scoped.ReadForIdAsync(sessionId, machine, gone.Token);
                    await UntilGone(read);
                    var snapshot = await read;
                    if (string.IsNullOrWhiteSpace(snapshot.FleetScope)) { throw new InvalidOperationException("refused: fleet.find has no authenticated account scope"); }
                    if (custodyAccount is not null && snapshot.FleetScope != custodyAccount)
                    { throw new InvalidOperationException($"refused: fleet.find roleClass {custody!.Value.RoleClass}: the registry answered for another account than the custody; held, never routed elsewhere"); }
                    // The custody and its seat were read on one connection: once it is replaced (even for the same account), what they said
                    // is not joined to this registry read; the caller asks again.
                    if (custodyCurrent is not null && !custodyCurrent())
                    { throw new InvalidOperationException($"refused: fleet.find roleClass {custody!.Value.RoleClass}: the relay connection the custody was read on was replaced; ask again"); }
                    var pending = "found";
                    FindSession? row = null;
                    var found = discovery is null ? Find(snapshot, sessionId!, machine, clock.GetUtcNow(), out pending, out row, follow) : Discover(snapshot, discovery);
                    // #8965: a truncated assembly may complete with the next publication, so an opted-in wait re-reads until its deadline.
                    var rereading = pending == FleetLookupOutcome.RegistryIncomplete && wait - clock.GetElapsedTime(started) > TimeSpan.Zero;
                    var kept = discovery is null && seat is null ? KnownOnTruncated(scoped, snapshot, sessionId!, machine, pending) : null;
                    if (kept is not null && !rereading) { (pending, found) = ("stale", kept); }
                    // #9119 review: a wait that may end on this read gets its stale answer in the same completion, never a second one.
                    object? keptAnswer = null;
                    var result = snapshot.CompleteRead(() => { var done = Complete(caller, found); if (kept is not null && rereading) { keptAnswer = Complete(caller, kept); } return done; });
                    if (result is FindRefusal refused) { throw new InvalidOperationException(refused.Reason); }
                    // #9119 review: the history changes only once the read and its credential completed.
                    if (discovery is null && seat is null) { Remember(snapshot.FleetScope, sessionId!, machine, pending, row); }
                    outcome = discovery is null ? pending : "candidates";
                    // By role, the seat it was resolved through (R2b): a send carries it so the relay admits the put only for that seat.
                    if (seat is not null && JsonSerializer.SerializeToNode(result, ProtocolJson.Options) is System.Text.Json.Nodes.JsonObject answer)
                    {
                        answer["seat"] = new System.Text.Json.Nodes.JsonObject { ["roleId"] = seat.RoleId, ["epoch"] = seat.Epoch };
                        // By custody, the revision it was resolved at, so a later step can recheck it has not moved.
                        if (custodyRevision is { } revision) { answer["custody"] = new System.Text.Json.Nodes.JsonObject { ["revision"] = revision }; }
                        result = answer;
                    }
                    // #8965: a truncated assembly may complete with the next publication, so an opted-in wait re-reads until its deadline.
                    if (outcome == FleetLookupOutcome.RegistryIncomplete && rereading)
                    { throw new TruncatedRead(result, keptAnswer); }
                    return result;
                }
                catch (Exception e) when (sessionId is not null && (e is TruncatedRead || TransientLookup(e)))
                {
                    var left = wait - clock.GetElapsedTime(started);
                    if (wait is null ? attempt < 3 : left > TimeSpan.Zero)
                    {
                        if (left is { } remaining)
                        {
                            // One deadline: a publication wakes the wait, else a jittered poll; the last poll lands on the deadline.
                            using var poll = CancellationTokenSource.CreateLinkedTokenSource(gone.Token);
                            var jittered = FindWaitPoll * (0.5 + Random.Shared.NextDouble());
                            var pause = jittered < remaining ? jittered : remaining;
                            var fallback = LookupRetryDelay?.Invoke(pause, poll.Token) ?? Task.Delay(pause, clock, poll.Token);
                            await UntilGone(change is null ? fallback : Task.WhenAny(change, fallback));
                            poll.Cancel();
                            gone.Token.ThrowIfCancellationRequested();
                        }
                        else { await UntilGone((LookupRetryDelay ?? Task.Delay)(TimeSpan.FromSeconds(1 << attempt), gone.Token)); }
                        // A credential revoked or ended during backoff gets no further reads.
                        if (caller.Agent is { } agent && !credentials!.IsLive(agent)) { throw new InvalidOperationException("refused: the credential is no longer live"); }
                        continue;
                    }
                    if (e is TruncatedRead { Stale: { } stale }) { outcome = "stale"; return stale; }
                    if (e is TruncatedRead truncated) { outcome = FleetLookupOutcome.RegistryIncomplete; return truncated.Answer; }
                    if (discovery is null && seat is null && await LastKnownAsync(scoped, caller, sessionId, machine, gone.Token) is { } kept) { outcome = "stale"; return kept; }
                    outcome = e.Message switch
                    {
                        PublicationPending => FleetLookupOutcome.RegistryIncomplete,
                        "refused: " + FleetLookupOutcome.CoverageUnknown => FleetLookupOutcome.CoverageUnknown,
                        "refused: " + FleetLookupOutcome.TargetUnreachable => FleetLookupOutcome.TargetUnreachable,
                        _ => "unavailable",
                    };
                    throw new InvalidOperationException("refused: " + (outcome == "unavailable" ? FleetLookupOutcome.LookupUnavailable : outcome));
                }
                catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException or InvalidDataException or IOException or HttpRequestException or TimeoutException
                    || e is InvalidOperationException && !e.Message.StartsWith("refused:", StringComparison.Ordinal))
                { throw new InvalidOperationException($"fleet.find registry-get: {e.Message}", e); }
            }
        }
        catch (OperationCanceledException) when (gone.IsCancellationRequested) { outcome = "cancelled"; throw; }
        finally
        {
            if (sessionId is not null && LookupChangedSince(sessionId, machine, outcome)) { LogLookup("fleet.find outcome=" + outcome); }
            counted.Value = outcome;
        }    }

    const string PublicationPending = "refused: local fleet registry update is still being published";

    sealed class TruncatedRead(object answer, object? stale) : Exception
    {
        public object Answer { get; } = answer;
        // The account's last-known row for the ID, answered instead once the wait is over.
        public object? Stale { get; } = stale;
    }

    // #8965: the rows sessions were last found as, per account. A later read whose list from that row's machine is truncated
    // (online, assembled incomplete) answers it as stale, one row that never routes, rather than a bare incomplete. #9119 review:
    // rows match as fleet.find matches IDs, so a node ID, bare ID or exact UUID finds the same row; after a restart, rows the
    // checkpoint restored stand in until the account's own history has one.
    const int KnownRowsKeep = 256;
    readonly List<(string Scope, FindSession Row)> knownRows = [];
    // Copilot review (#9119): IDs a completed notFound proved absent (on its machine filter, if any), so a restored checkpoint row
    // stands in for them no longer.
    readonly List<(string Scope, string? Machine, string Id)> knownAbsent = [];

    static bool Matches(FindSession row, string id) => FleetSessionMatch.MatchesId(row.Node, row.SessionId, id);

    static FindSession LastKnownRow(FleetMachine m, FleetSession s) => new(s.Id ?? s.Node, s.Node, m.Id, s.State, s.Since,
        false, m.Name, s.Model, SessionId: FleetSessionId.ForNode(s.SessionId, s.Node), StartedAt: s.StartedAt);

    // Read-only: the history is changed only by Remember, once a read has completed.
    object? KnownOnTruncated(IScopedFleetRoster scoped, FleetRosterSnapshot snapshot, string sessionId, string? machine, string outcome)
    {
        if (outcome != FleetLookupOutcome.RegistryIncomplete) { return null; }
        List<FindSession> rows;
        List<(string Scope, string? Machine, string Id)> absent;
        lock (knownRows)
        {
            rows = knownRows.Where(k => k.Scope == snapshot.FleetScope && Matches(k.Row, sessionId)).Select(k => k.Row).ToList();
            absent = knownAbsent.Where(a => a.Scope == snapshot.FleetScope).ToList();
        }
        if (rows.Count == 0)
        {
            rows = scoped.Restored(snapshot.FleetScope).SelectMany(m => FleetSessionIndex.Find(m.Sessions, sessionId).Select(s => LastKnownRow(m, s)))
                .Where(r => !absent.Any(a => (a.Machine is null || a.Machine == r.Machine) && Matches(r, a.Id))).ToList();
        }
        rows = rows.Where(r => (machine is null || r.Machine == machine) && snapshot.Machines.Any(m => m.Id == r.Machine && m.Online && m.Truncated)).ToList();
        if (rows.Count != 1) { return null; }
        return new
        {
            result = "stale", fleetScope = snapshot.FleetScope,
            session = rows[0] with { Online = false, Trust = null, SessionRole = null, SessionRoleTrust = null, Activity = null, Wait = null },
        };
    }

    void Remember(string scope, string sessionId, string? machine, string outcome, FindSession? row)
    {
        lock (knownRows)
        {
            if (outcome is "found" or "stale" && row is not null)
            {
                knownRows.RemoveAll(k => k.Scope == scope && (Matches(k.Row, sessionId) || k.Row.Machine == row.Machine && k.Row.Node == row.Node));
                if (knownRows.Count >= KnownRowsKeep) { knownRows.RemoveAt(0); }
                knownRows.Add((scope, row));
                // A machine-filtered absence stays proved for its machine when the session is found on another.
                knownAbsent.RemoveAll(a => a.Scope == scope && (a.Machine is null || a.Machine == row.Machine) && Matches(row, a.Id));
            }
            // A machine-filtered notFound proves absence only on that machine.
            else if (outcome == "notFound")
            {
                knownRows.RemoveAll(k => k.Scope == scope && (machine is null || k.Row.Machine == machine) && Matches(k.Row, sessionId));
                if (knownAbsent.Count >= KnownRowsKeep) { knownAbsent.RemoveAt(0); }
                knownAbsent.Add((scope, machine, sessionId));
            }
        }
    }

    // #6577: until a restarted host's registry is published again, an ID read that exhausts its retries answers from this account's
    // retained last-known rows (display-only, marked connectionUnavailable) as result "stale", one offline row that never routes.
    // Any other answer (no such row, two rows, an account or publication change) keeps the original refusal.
    async Task<object?> LastKnownAsync(IScopedFleetRoster scoped, Reader caller, string sessionId, string? machine, CancellationToken ct)
    {
        if (!scoped.HasRetainedDisplay) { return null; }
        try
        {
            var held = await scoped.ReadDisplayAsync(ct);
            // Copilot review (#9119): only the account this lookup pinned; another account's retained history, or a failure before
            // any account was pinned, keeps the refusal.
            if (RegistryReads.LookupAccount?.Value is not { } pinned || pinned != held.FleetScope) { return null; }
            var rows = held.Machines.Where(m => m.ConnectionUnavailable && !m.Online && (machine is null || m.Id == machine))
                .SelectMany(m => FleetSessionIndex.Find(m.Sessions, sessionId).Select(s => LastKnownRow(m, s))).ToList();
            if (rows.Count != 1 || string.IsNullOrWhiteSpace(held.FleetScope)) { return null; }
            var answer = held.CompleteRead(() => Complete(caller, new { result = "stale", fleetScope = held.FleetScope, session = rows[0] }));
            // #9119 review: a refusal is never a stale answer; the original lookup failure stands (a completion that fails throws, caught below).
            if (answer is FindRefusal) { return null; }
            Remember(held.FleetScope, sessionId, machine, "stale", rows[0]);
            return answer;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or HttpRequestException or TimeoutException) { return null; }
    }

    // send/find --role (#6866, LANE-NATIVE R2): the relay's role seat store, through this host's seat client; null refuses role lookups.
    internal IRoleSeatClient? Seats { get; init; }

    // fleet.seat-claim: a person-started session claims its own catalog role's seat (RoleSeatSelfClaim); null refuses it.
    internal RoleSeatSelfClaim? SeatClaim { get; init; }

    // fleet.find { role }: the catalog role's seat holder now, which is then found as by its session ID. Only the holder's session
    // ID comes from the seat; where it runs is the registry's, as for any ID. A role is never mixed with another selector.
    static string RoleSelector(JsonElement data, JsonElement role)
    {
        var name = role.ValueKind == JsonValueKind.String ? role.GetString() : null;
        return name is not null && LaunchProtocol.IsRole(name) && !data.TryGetProperty("sessionId", out _) && !data.TryGetProperty("displayRole", out _)
            && !data.TryGetProperty("name", out _) && !data.TryGetProperty("machineName", out _) ? name
            : throw new InvalidOperationException("refused: fleet.find role needs one catalog role name (letters, digits and hyphens, up to 64) and no other selector");
    }

    // fleet.find { roleClass, subject }: exactly those two, and no other selector. The subject is the relay's typed object
    // ({kind:pr|issue, provider, repository, number} or {kind:lane, namespace, key}), rebuilt here under the relay's own member rules,
    // so only a small canonical object is ever forwarded: one that escaping grows past a relay frame would cost this host its relay.
    static (string RoleClass, JsonElement Subject) CustodySelector(JsonElement data, JsonElement roleClass)
    {
        var name = roleClass.ValueKind == JsonValueKind.String ? roleClass.GetString() : null;
        return name is not null && LaunchProtocol.IsRole(name) && data.TryGetProperty("subject", out var given) && CustodySubject(given) is { } subject
            && !data.TryGetProperty("role", out _) && !data.TryGetProperty("sessionId", out _) && !data.TryGetProperty("displayRole", out _)
            && !data.TryGetProperty("name", out _) && !data.TryGetProperty("machineName", out _) ? (name, subject)
            : throw new InvalidOperationException("refused: fleet.find roleClass needs one class (letters, digits and hyphens, up to 64) and a subject object, and no other selector");
    }

    // Exactly the members of one kind, each once, as SubjectCustodyRegistry.Subject takes them; anything else is null.
    internal static JsonElement? CustodySubject(JsonElement s)
    {
        if (s.ValueKind != JsonValueKind.Object) { return null; }
        var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in s.EnumerateObject()) { if (!members.TryAdd(p.Name, p.Value)) { return null; } }
        string? Text(string member) => members.TryGetValue(member, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static bool Id(string? text) => text is { Length: >= 1 and <= 128 } && char.IsAsciiLetterOrDigit(text[0])
            && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '/' or '-');
        var kind = Text("kind");
        if (kind is "pr" or "issue" && members.Count == 4 && Text("provider") is "github" or "ado" or "other" && Id(Text("repository"))
            && members.TryGetValue("number", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var number) && number > 0)
        { return JsonSerializer.SerializeToElement(new { kind, provider = Text("provider"), repository = Text("repository"), number }); }
        return kind == "lane" && members.Count == 3 && Id(Text("namespace")) && Id(Text("key"))
            ? JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["kind"] = "lane", ["namespace"] = Text("namespace")!, ["key"] = Text("key")! })
            : null;
    }

    // Custody first (roster-custody-index.md): an assigned subject resolves only its seat's holder now. Unknown custody, or an
    // assigned seat with no holder, HOLDS; a proven no-match would fall back to the least-loaded seat, which is not built yet.
    async Task<(SeatHolder, long, string, Func<bool>)> CustodyHolderAsync(string roleClass, JsonElement subject, CancellationToken ct)
    {
        if (Seats is null) { throw new InvalidOperationException("refused: fleet.find roleClass: this host reads no role seats"); }
        var held = await Seats.ResolveCustodyAsync(roleClass, subject, ct);
        var at = $"refused: fleet.find roleClass {roleClass}";
        if (held.Error is { } why) { throw new InvalidOperationException($"{at}: custody {why}"); }
        return held.Outcome switch
        {
            "assigned" when held.RoleId is { } roleId && held.HolderSessionId is { } holder && FleetSessionMatch.IsId(holder) && held.Epoch >= 1
                => string.IsNullOrWhiteSpace(held.Account) || held.Current is null
                    ? throw new InvalidOperationException($"{at}: custody unknown (no account it was read for); held, never routed elsewhere")
                    : (new SeatHolder(null, roleId, holder, held.Epoch), held.Revision, held.Account, held.Current),
            "assigned" => throw new InvalidOperationException($"{at}: the subject's seat has no holder now; held, never routed elsewhere"),
            "noMatch" => throw new InvalidOperationException($"{at}: no custody for that subject; least-loaded fallback is not built yet"),
            _ => throw new InvalidOperationException($"{at}: custody unknown (expired or unconfirmed); held, never routed elsewhere"),
        };
    }

    async Task<SeatHolder> HolderAsync(string name, CancellationToken ct)
    {
        if (Seats is null) { throw new InvalidOperationException("refused: fleet.find role: this host reads no role seats"); }
        var seat = await Seats.ReadAsync(name, ct);
        if (seat.Error is { } why) { throw new InvalidOperationException($"refused: fleet.find role {name}: seat {why}"); }
        return seat.HolderSessionId is { } holder && FleetSessionMatch.IsId(holder) && seat.Epoch >= 1 ? seat
            : throw new InvalidOperationException($"refused: fleet.find role {name} has no holder");
    }

    // A row or coverage refusal may clear with the next publication, so it gets the same bounded backoff as an outage.
    internal static bool TransientLookup(Exception e) => e is IOException or HttpRequestException or TimeoutException or LiteFleetRoster.ReconnectPending
        || e is InvalidOperationException && (e.Message is "refused: " + FleetLookupOutcome.CoverageUnknown or "refused: " + FleetLookupOutcome.TargetUnreachable or PublicationPending
            || !e.Message.StartsWith("refused: local fleet registry unavailable: unsupported", StringComparison.Ordinal)
                && e.Message.StartsWith("refused: local fleet registry unavailable:", StringComparison.Ordinal));

    internal static object Find(FleetRosterSnapshot snapshot, string sessionId, string? machine, DateTimeOffset? now = null, bool followSuccessor = false) =>
        Find(snapshot, sessionId, machine, now ?? DateTimeOffset.UtcNow, out _, out _, followSuccessor);

    const int MaxSuccessorHops = 8;

    // followSuccessor (owner S54): an exact full id proven ended or absent is answered by the one session that declares it replaced
    // it (roster replaces), hop by hop through ended successors. Only rows from covering machines count, never a name or short id;
    // two successors of one id are ambiguous, and a cycle (through any live row a candidate's lineage names) or a chain past the
    // hop cap keeps the original notFound. Slice D: a row succeeds every id in its replacesChain, and only the nearest count, so a
    // live Y still answers before the Z that replaced it.
    static object Find(FleetRosterSnapshot snapshot, string sessionId, string? machine, DateTimeOffset now, out string outcome, out FindSession? row, bool followSuccessor)
    {
        var answer = FindExact(snapshot, sessionId, machine, now, out outcome, out row);
        if (!followSuccessor || outcome != "notFound" || !FleetSessionId.IsCanonical(sessionId)) { return answer; }
        var covering = snapshot.Machines.Where(x => (machine is null || x.Id == machine) && FleetLookupOutcome.Covers(x)).ToList();
        var visited = new HashSet<string>(StringComparer.Ordinal) { sessionId };
        var from = sessionId;
        // A compressed chain is charged the distance it represents, so the cap counts replacements, not lookups.
        for (var hops = 0; hops < MaxSuccessorHops;)
        {
            var all = covering.SelectMany(x => x.Sessions.Where(s => s.Lineage.Contains(from) && !FleetSessionMatch.IsStale(s))
                .Select(s => (Machine: x, Session: s, Id: FleetSessionId.ForNode(s.SessionId, s.Node)))).Where(r => r.Id is not null).ToList();
            var ids = all.Select(r => r.Id!).ToHashSet(StringComparer.Ordinal);
            if (LineagesCycle(LineageClosure(covering, all.Select(r => (r.Id!, r.Session.Lineage))), null)) { return answer; }
            var next = all.Where(r => !r.Session.Lineage.Any(o => o != r.Id && ids.Contains(o))).ToList();
            if (next.Count == 0) { return answer; }
            if (next.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() >= 2)
            {
                outcome = "ambiguous";
                return new { result = "ambiguous", fleetScope = snapshot.FleetScope, candidates = next.Select(r => Candidate(r.Machine, r.Session)).ToList() };
            }
            var id = next[0].Id!;
            var lineage = next[0].Session.Lineage;
            var distance = lineage.ToList().IndexOf(from);
            var skipped = lineage.Take(distance).ToHashSet(StringComparer.Ordinal);
            // A compressed chain must not hide a fork at an id it skips: a row on another line that succeeds one of them
            // (an older host's single replaces, or a failed lineage read) competes with this row, as it would hop by hop.
            var rivals = covering.SelectMany(x => x.Sessions.Where(s => !FleetSessionMatch.IsStale(s) && s.Lineage.Any(skipped.Contains))
                .Select(s => (Machine: x, Session: s, Id: FleetSessionId.ForNode(s.SessionId, s.Node))))
                .Where(r => r.Id is not null && r.Id != id && !lineage.Contains(r.Id) && !r.Session.Lineage.Contains(id)).ToList();
            if (rivals.Count > 0)
            {
                outcome = "ambiguous";
                return new { result = "ambiguous", fleetScope = snapshot.FleetScope, candidates = next.Concat(rivals).Select(r => Candidate(r.Machine, r.Session)).ToList() };
            }
            // An id the chain skips that still has a covering row (an older host published it with replaces only) is the nearer
            // session, as it would be hop by hop: stop there, charged only the hops to it.
            var nearer = Enumerable.Range(0, distance).Reverse().FirstOrDefault(k => covering.Any(x => x.Sessions.Any(s =>
                !FleetSessionMatch.IsStale(s) && FleetSessionId.ForNode(s.SessionId, s.Node) == lineage[k])), -1);
            if (nearer >= 0) { id = lineage[nearer]; hops += distance - nearer; }
            else { hops += distance + 1; }
            if (hops > MaxSuccessorHops || !visited.Add(id)) { return answer; }
            // A redirect answers with the successor's row, never this id's: row stays null, so the history for this id is untouched.
            var hit = FindExact(snapshot, id, machine, now, out var reached, out _);
            if (reached == "notFound") { from = id; continue; }
            outcome = reached;
            if (reached != "found" || JsonSerializer.SerializeToNode(hit, ProtocolJson.Options) is not System.Text.Json.Nodes.JsonObject found) { return hit; }
            found["redirectedFrom"] = sessionId;
            return found;
        }
        outcome = "notFound";
        return answer;
    }

    // The candidates plus every live covering row their lineages name, transitively: a cycle through a row that does not itself
    // name `from` (Z replaces Y and X, Y replaces Z) is still a cycle. Each row is added once.
    static List<(string Id, IReadOnlyList<string> Lineage)> LineageClosure(List<FleetMachine> covering, IEnumerable<(string Id, IReadOnlyList<string> Lineage)> start)
    {
        var byId = covering.SelectMany(x => x.Sessions).Where(s => !FleetSessionMatch.IsStale(s))
            .Select(s => (Id: FleetSessionId.ForNode(s.SessionId, s.Node), s.Lineage)).Where(r => r.Id is not null)
            .ToLookup(r => r.Id!, r => r.Lineage, StringComparer.Ordinal);
        var rows = start.ToList();
        var seen = rows.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            foreach (var named in rows[i].Lineage)
            {
                if (!seen.Add(named)) { continue; }
                foreach (var lineage in byId[named]) { rows.Add((named, lineage)); }
            }
        }
        // A chain's order is a link too, even for an id with no row: [Z, Y, X] says Z replaced Y and X, and Y replaced X.
        var count = rows.Count;
        for (var i = 0; i < count; i++)
        {
            var lineage = rows[i].Lineage;
            for (var k = 0; k < lineage.Count - 1; k++) { rows.Add((lineage[k], lineage.Skip(k + 1).ToList())); }
        }
        return rows;
    }

    // True when the rows' lineages, restricted to `ids` (default: the rows themselves), contain a cycle (including a row naming itself).
    // Kahn's traversal from the queue of rows naming no other row: each row and lineage edge is visited once.
    internal static bool LineagesCycle(IEnumerable<(string Id, IReadOnlyList<string> Lineage)> rows, HashSet<string>? ids)
    {
        var list = rows as IReadOnlyCollection<(string Id, IReadOnlyList<string> Lineage)> ?? rows.ToList();
        ids ??= list.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var edges = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (id, lineage) in list)
        {
            if (!edges.TryGetValue(id, out var set)) { edges[id] = set = new(StringComparer.Ordinal); }
            set.UnionWith(lineage.Where(ids.Contains));
        }
        var waiting = new Dictionary<string, int>(StringComparer.Ordinal);
        var named = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (id, older) in edges)
        {
            var count = 0;
            foreach (var o in older.Where(edges.ContainsKey))
            {
                count++;
                if (!named.TryGetValue(o, out var by)) { named[o] = by = []; }
                by.Add(id);
            }
            waiting[id] = count;
        }
        var ready = new Queue<string>(waiting.Where(w => w.Value == 0).Select(w => w.Key));
        var done = 0;
        while (ready.TryDequeue(out var leaf))
        {
            done++;
            if (!named.TryGetValue(leaf, out var by)) { continue; }
            foreach (var newer in by) { if (--waiting[newer] == 0) { ready.Enqueue(newer); } }
        }
        return done < edges.Count;
    }

    // Slice D: the lineage one trusted live row shows for this exact id, which a launch replacing it records after it; empty when unsure.
    internal static IReadOnlyList<string> LineageOf(FleetRosterSnapshot snapshot, string id)
    {
        var rows = snapshot.Machines.Where(FleetLookupOutcome.Covers).SelectMany(x => x.Sessions)
            .Where(s => !FleetSessionMatch.IsStale(s) && FleetSessionId.ForNode(s.SessionId, s.Node) == id).ToList();
        return rows is [var row] ? row.Lineage : [];
    }

    // Fail-open: no account-scoped registry, or any failed read, is no lineage.
    public async Task<IReadOnlyList<string>> LineageAsync(string id, CancellationToken ct)
    {
        if (RoutingRoster is not IScopedFleetRoster scoped || !FleetSessionId.IsCanonical(id)) { return []; }
        try
        {
            using var pin = RegistryReads.PinAccount();
            using var fresh = RegistryReads.Scope(true);
            var snapshot = await scoped.ReadForIdAsync(id, null, ct);
            return (IReadOnlyList<string>)snapshot.CompleteRead(() => LineageOf(snapshot, id));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            LogLookup("fleet.lineage outcome=failed:" + e.GetType().Name);
            return [];
        }
    }

    static FindSession Candidate(FleetMachine m, FleetSession s) => new(s.Id ?? s.Node, s.Node, m.Id, s.State, s.Since, m.Online, m.Name, s.Model,
        SessionId: FleetSessionId.ForNode(s.SessionId, s.Node), Trust: m.MessagingTrust, SessionRole: s.SessionRole, SessionRoleTrust: RoleTrust(m, s.SessionRole),
        StartedAt: s.StartedAt, Activity: s.Activity, Wait: s.Wait);

    static object FindExact(FleetRosterSnapshot snapshot, string sessionId, string? machine, DateTimeOffset now, out string outcome, out FindSession? row)
    {
        outcome = "unavailable";
        row = null;
        var fleetScope = snapshot.FleetScope;
        var scope = snapshot.Machines.Where(x => machine is null || x.Id == machine).ToList();
        var hits = scope.Select(x => (Machine: x, Sessions: FleetSessionIndex.Find(x.Sessions, sessionId).ToList())).Where(h => h.Sessions.Count > 0).ToList();
        var live = hits.Where(h => h.Machine.Online).ToList();
        if (live.Any(h => !h.Machine.Verified && h.Machine.MessagingTrust != LiteFleetRoster.Trust)) { return new { result = "unverified", fleetScope, machines = live.Select(h => new FindMachine(h.Machine.Id, h.Machine.Name, Online: true)) }; }
        var cands = live.SelectMany(h => h.Sessions.Select(s => Candidate(h.Machine, s))).ToList();
        if (cands.Count >= 2) { outcome = "ambiguous"; return new { result = "ambiguous", fleetScope, candidates = cands }; }
        if (cands.Count == 0)
        {
            var incomplete = scope.Where(x => x.Online && x.Truncated).Select(x => x.Id).ToList();
            if (incomplete.Count > 0) { outcome = "registryIncomplete"; return new { result = "incomplete", fleetScope, machines = incomplete }; }
            // Finish the scoped read and credential-rotation fence before surfacing a refusal. A row for the ID outranks
            // coverage: an unreachable one says the session may still exist, a current trusted ended one that it does not.
            var rows = scope.SelectMany(x => x.Sessions.Where(s => FleetSessionMatch.MatchesId(s.Node, s.SessionId, sessionId)).Select(s => (Machine: x, Session: s))).ToList();
            if (rows.Any(r => !r.Machine.Online || FleetSessionMatch.IsStale(r.Session) || r.Session.State is not ("dead" or "ended")))
            { return new FindRefusal("refused: " + FleetLookupOutcome.TargetUnreachable); }
            if (rows.Any(r => FleetLookupOutcome.Covers(r.Machine))) { outcome = "notFound"; return new { result = "notFound", fleetScope, basis = "terminal" }; }
            // Machines offline past the lapse window stop blocking coverage, but only beside one that covers.
            var lapsed = scope.Where(x => FleetLookupOutcome.Lapsed(x, now)).ToList();
            var counted = scope.Except(lapsed).ToList();
            if (counted.Count == 0 || !counted.All(FleetLookupOutcome.Covers)) { return new FindRefusal("refused: " + FleetLookupOutcome.CoverageUnknown); }
            outcome = "notFound";
            return lapsed.Count == 0 ? new { result = "notFound", fleetScope, basis = "coverage" }
                : new { result = "notFound", fleetScope, basis = "coverage", lapsed = lapsed.Select(x => x.Id).ToList() };
        }
        // One live routing match; messaging trust never authorizes another operation.
        outcome = "found";
        row = cands[0];
        return new { result = "found", fleetScope, session = cands[0] };
    }

    sealed record FindRefusal(string Reason);

    sealed record FindMachine(string Machine,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MachineName,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Online = null);

    sealed record FindSession(string Id, string? Node, string Machine, string State, DateTimeOffset Since, bool Online,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MachineName,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Trust = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionRole = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionRoleTrust = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StartedAt = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FleetActivityHint? Activity = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FleetWait? Wait = null);

    // A role is its host's own word: "untrusted" until that machine's record is roster-verified, and none is until #1776.
    // Verified or not, a reader may only refuse on it, never allow (docs/design/session-role.md).
    static string? RoleTrust(FleetMachine machine, string? role) => role is null ? null : machine.Verified ? "verified" : "untrusted";

    Reader Authorize(IProtocolChannel channel, string op, AgentAuditLog? auditLog, bool person = false)
    {
        if (person)
        {
            if (!PlatformSupported) { throw new InvalidOperationException($"refused: {op} isn't available on this host"); }
            // Audited as every agent read is: the attempt is written before any roster read, or the read is refused.
            var entry = new AgentAuditEntry("local", Guid.NewGuid().ToString("D"), PersonPrincipal, [], op, "fleet", "attempted");
            bool written;
            try { written = (auditLog ?? audit)?.Append(entry) == true; }
            catch (Exception) { written = false; }
            if (!written) { throw new InvalidOperationException($"refused: {op} could not be audited"); }
            if (RoutingRoster is null) { throw new InvalidOperationException($"refused: {op} has no session registry on this host"); }
            return new(null, PersonPrincipal, PersonPrincipal);
        }
        credentials?.CheckScriptOperation(channel, op);
        if (credentials is null || !PlatformSupported) { throw new InvalidOperationException($"refused: {op} isn't available on this host"); }
        if (credentials.Of(channel) is not { } caller)
        {
            throw new InvalidOperationException($"refused: {op} is for an agent connection that has passed agent.hello");
        }
        if (Array.IndexOf(AgentProtocol.Scopes.ToArray(), caller.Scope) < Array.IndexOf(AgentProtocol.Scopes.ToArray(), AgentProtocol.ScopeRead))
        {
            throw new InvalidOperationException($"refused: this agent's credential has scope '{caller.Scope}'; {op} needs at least '{AgentProtocol.ScopeRead}'");
        }
        LocalApi.AuditAgentAction(credentials, caller, op, "fleet", "attempted", auditLog);
        if (RoutingRoster is null) { throw new InvalidOperationException($"refused: {op} has no session registry on this host"); }
        return new(caller, credentials.PrincipalOf(caller), caller.Id);
    }

    object Complete(Reader caller, object result)
    {
        if (caller.Agent is { } agent) { credentials!.CompleteFleetRead(agent, result); }
        return result;
    }

    async Task<FleetRosterSnapshot> ReadAsync(CancellationToken ct) => RoutingRoster is IScopedFleetRoster scoped ? await scoped.ReadDisplayAsync(ct)
        : new FleetRosterSnapshot("", await RoutingRoster!.ReadAsync(ct));

    async Task<object> ListAsync(bool withNames, Reader caller, Laps laps, CancellationToken ct)
    {
        var snapshot = await ReadAsync(ct);
        laps.Lap("read");
        var done = snapshot.CompleteRead(() =>
        {
            var result = List(snapshot.Machines, withNames, (time ?? TimeProvider.System).GetUtcNow());
            laps.Lap("project");
            return Complete(caller, result);
        });
        laps.Lap("complete");
        return done;
    }

    static object List(IReadOnlyList<FleetMachine> roster, bool withNames, DateTimeOffset now)
    {
        var (sessions, machines) = Project(roster, withNames, now);
        return new { sessions, machines };
    }

    // The one allow-listed projection, paged or not.
    static (List<FleetListSession> Sessions, List<FleetListMachine> Machines) Project(IReadOnlyList<FleetMachine> machines, bool withNames, DateTimeOffset now) => (
        machines.SelectMany(m => m.Sessions.Select(s => new FleetListSession(
            m.Id, s.Node, s.State, s.Since, Math.Max(0, (long)(now - s.Since).TotalSeconds), m.Online, withNames ? s.Name : null, m.Name, s.Evidence, m.MessagingTrust,
            // A role only from a live row: a cached one says nothing about the session now.
            m.Online ? s.SessionRole : null, RoleTrust(m, m.Online ? s.SessionRole : null), m.Online ? s.DisplayRole : null,
            s.FieldObservedAt?.Visible(withNames && s.Name is not null, m.Online && s.SessionRole is not null, m.Online && s.DisplayRole is not null))
        {
            Model = RosterModelContext.ValidModel(s.Model) ? s.Model : null, Compactions = s.HealthData?.Compactions,
            TranscriptBytes = s.HealthData?.TranscriptBytes, TranscriptBytesUnavailable = s.HealthData?.TranscriptBytesUnavailable,
            Effort = s.HealthData?.Effort, ContextTier = s.HealthData?.ContextTier,
            SessionId = FleetSessionId.ForNode(s.SessionId, s.Node), ContextUse = s.ContextUse is { Valid: true } use ? use : null, Wait = s.Wait, LaneHold = s.LaneHold, LastTool = s.LastTool, Turn = s.Turn, Replaces = s.Replaces, ReplacesChain = s.ReplacesChain,
            // Mail held now: a cached count from a machine that stopped reporting says nothing about now.
            TurnHold = m.Online ? s.TurnHold : null,
            LastActivityAt = s.LastActivityAt, LastProgressAt = s.LastProgressAt,
            // The doorbell says how the session is reached now, so only a live row carries it.
            AgentKind = s.AgentKind, Doorbell = m.Online && !FleetSessionMatch.IsStale(s) ? s.Doorbell : null,
        })).ToList(),
        ProjectMachines(machines, now));

    internal static List<FleetListMachine> ProjectMachines(IReadOnlyList<FleetMachine> machines, DateTimeOffset now, DateTimeOffset? decisionAt = null) =>
        machines.OrderBy(m => m.Id, StringComparer.Ordinal).Select(m =>
        {
            var signed = m.Health;
            var live = m.Online && m.HasRegistryRecord && m.Order is { } order && (order.At - now).Duration() <= MachineHealth.LiveWindow
                ? signed?.Fresh(now) : null;
            return new FleetListMachine(m.Id, m.Online ? "online" : "offline", m.Name, m.LastSeen, m.Online && m.HasRegistryRecord && !m.Truncated,
                live, DecisionCounts(m, now, decisionAt))
            {
                ConnectionUnavailable = m.ConnectionUnavailable ? true : null,
                Connecting = m.InPresence && !m.HasRegistryRecord ? true : null,
                Start = m.InPresence ? null : m.Start,
                LastKnown = FleetLastKnown.From(signed, live, now),
            };
        }).ToList();
}