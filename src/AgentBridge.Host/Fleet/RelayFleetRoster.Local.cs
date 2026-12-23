using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

internal interface ILocalFleetRegistry
{
    string AccountId { get; }
    RelayRegistrySnapshot? RegistrySnapshot { get; }
    PresenceSnapshot Snapshot { get; }
    string? RegistryStreamError { get; }
    event Action? RegistryChanged;
    event Action<IReadOnlyList<PresenceEntry>>? PresenceChanged;
}

internal sealed class RelayLocalFleetRegistry(RelayClient client) : ILocalFleetRegistry
{
    public string AccountId => client.AccountId;
    public RelayRegistrySnapshot? RegistrySnapshot => client.RegistrySnapshot;
    public PresenceSnapshot Snapshot => client.Snapshot;
    public string? RegistryStreamError => client.RegistryStreamError;
    public event Action? RegistryChanged { add => client.RegistryChanged += value; remove => client.RegistryChanged -= value; }
    public event Action<IReadOnlyList<PresenceEntry>>? PresenceChanged { add => client.PresenceChanged += value; remove => client.PresenceChanged -= value; }
}

public sealed partial class RelayFleetRoster
{
    sealed record LocalView(ILocalFleetRegistry Connection, RelayRegistrySnapshot Registry, PresenceSnapshot Presence,
        ImmutableArray<FleetMachine> Machines, FleetMachineIndex Index, ImmutableDictionary<string, long> Seen, long InvalidationEpoch);
    // Tied to the snapshot that failed, so a later reset or new connection reads as unavailable, not invalid.
    sealed record PublicationError(ILocalFleetRegistry Connection, RelayRegistrySnapshot Registry, string Message);
    LocalView? published;
    long invalidationEpoch;
    PublicationError? publicationError;
    RelayRegistrySnapshot? previousRegistry;
    readonly HashSet<string> removed = new(StringComparer.Ordinal);

    void InvalidatePublication()
    {
        Interlocked.Increment(ref invalidationEpoch);
        Volatile.Write(ref published, null);
    }

    // Completes after the next publication attempt, so an opted-in fleet.find wait (#6877) wakes on a registry or presence change.
    TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Changed => Volatile.Read(ref changed).Task;

    void PresenceUpdated(IReadOnlyList<PresenceEntry> _) => Refresh();
    internal void Refresh()
    {
        try { Publish(); }
        finally { Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(); }
    }

    void Publish()
    {
        lock (cache)
        {
            var connection = Volatile.Read(ref relay);
            var registry = connection?.RegistrySnapshot;
            if (connection is null || registry is null) { reduced.Clear(); InvalidatePublication(); return; }
            try
            {
                var presence = connection.Snapshot;
                var ids = registry.Frames.Select(f => f.GetProperty("machine").GetString()!).ToHashSet(StringComparer.Ordinal);
                if (previousRegistry is { } before && !ReferenceEquals(before, registry))
                { removed.UnionWith(before.Frames.Select(f => f.GetProperty("machine").GetString()!).Where(id => !ids.Contains(id))); }
                removed.ExceptWith(ids);
                removed.IntersectWith(presence.Presence.Select(p => p.Id).Concat(presence.Known?.Select(p => p.Id) ?? []));
                if (published is { } prior && !ReferenceEquals(prior.Presence, presence))
                { removed.ExceptWith(presence.Presence.Where(p => p.Kind == "host").Select(p => p.Id)); }
                previousRegistry = registry;
                var members = Members();
                var next = new Dictionary<string, Reduced>(StringComparer.Ordinal);
                var parsed = new List<FleetMachine>();
                foreach (var input in Reconcile(registry, presence, removed))
                {
                    // Checked before the record is read, as Parse does.
                    if (members?.Contains(input.Id) == false) { continue; }
                    if (input.Source is not { } source) { parsed.AddRange(Parse([input.Frame()], healthSource: healthRoster)); continue; }
                    var last = reduced.GetValueOrDefault(input.Id);
                    var key = HostKey(healthRoster?.Invoke(), input.Id);
                    // A shard revision is never reused: its revocation fence depends on the device roster, not only its bytes (cut 6).
                    var shard = input.Record is { ValueKind: JsonValueKind.Object } sr && sr.TryGetProperty("view", out _);
                    var memo = !shard && last is { } r && r.Name == input.Name && r.Live == input.Live && r.LastSeen == input.LastSeen && r.Start == input.Start && r.Present == input.Present
                        && SameBytes(r.Source, source) && SameKey(r.Key, key) ? r : Reduce(input, source, last, key);
                    next[input.Id] = memo;
                    parsed.Add(memo.Machine);
                }
                var machines = Settle(parsed, enforceFreshness: true).ToImmutableArray();
                reduced = next;
                var seen = cache.ToImmutableDictionary(p => p.Key, p => p.Value.Seen, StringComparer.Ordinal);
                publicationError = null;
                Volatile.Write(ref published, new(connection, registry, presence, machines, new(machines, published?.Index), seen, Volatile.Read(ref invalidationEpoch)));
                Retain(connection.AccountId, registry, machines, seen);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or KeyNotFoundException or InvalidDataException or ArgumentException)
            {
                publicationError = new(connection, registry, e is ArgumentException ? "invalid registry publication" : e.Message);
                InvalidatePublication();
            }
        }
    }

    // One machine's reconciled frame. A registry row keeps its Source frame so an unchanged row can reuse its parse.
    // Start: how an offline host said it starts (boot or logon), from the relay's roster (KnownMachine.Start); null online or unsaid.
    // Present: the host is in the relay's presence, whatever its record says (FleetMachine.InPresence).
    internal sealed record ReconciledFrame(string Id, string? Name, bool Live, DateTimeOffset? LastSeen, JsonElement? Source, JsonElement? Record, bool Stale = false, string? Start = null,
        bool Present = false)
    {
        public JsonElement Frame() => Source is null
            ? JsonSerializer.SerializeToElement(Live ? new { machine = Id, name = Name, online = true, present = true } : (object)new { machine = Id, name = Name, online = false, lastSeen = LastSeen, start = Start, present = Present })
            : JsonSerializer.SerializeToElement(new { machine = Id, name = Name, online = Live, lastSeen = LastSeen, stale = Stale, start = Start, present = Present, record = Record });

        // Frame() without its record, so a registry row is read in place instead of reserialized.
        public JsonElement Header() => JsonSerializer.SerializeToElement(new { machine = Id, name = Name, online = Live, lastSeen = LastSeen, stale = Stale, start = Start, present = Present });
    }

    // #6440: the last parse of each registry row, reused while its frame bytes and presence fields are unchanged,
    // so a single-row update parses only that row. Within a changed row, a session whose bytes match the same
    // index of the last parse keeps its FleetSession (ReadSession is pure). Rows are held from the registry
    // cache's own merged rows, which are never disposed; retained session fields own session-sized documents.
    // Membership is checked before the memo, so a roster change needs no reset. Guarded by the cache lock.
    sealed record Reduced(JsonElement Source, string? Name, bool Live, DateTimeOffset? LastSeen, FleetMachine Machine, JsonElement[] Rows, string? Start = null, bool Present = false, byte[]? Key = null);
    Dictionary<string, Reduced> reduced = new(StringComparer.Ordinal);

    // Metadata trust follows the host key (#8996), so a key change rereads the row and its kept rows are the ones read.
    static bool SameKey(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);

    Reduced Reduce(ReconciledFrame input, JsonElement source, Reduced? prior, byte[]? key)
    {
        var rec = TrustMetadata(input.Record, key);
        var rows = rec is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("sessions", out var list)
            && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToArray() : [];
        // Clone() on the registry's non-disposable elements would retain the entire historical machine frame.
        var machine = ReadMachine(input.Id, input.Header(), rec, null, healthRoster,
            (i, s) => prior is not null && i < prior.Rows.Length && SameBytes(prior.Rows[i], s)
                ? prior.Machine.Sessions[i] : ReadSession(JsonSerializer.SerializeToElement(s)), vetted: true, key: key);
        // An unchanged list keeps its instance, so its cached session index is reused too.
        if (prior is not null && machine.Sessions.Count == prior.Machine.Sessions.Count
            && machine.Sessions.Zip(prior.Machine.Sessions).All(p => ReferenceEquals(p.First, p.Second)))
        { machine = machine with { Sessions = prior.Machine.Sessions }; }
        return new(source, input.Name, input.Live, input.LastSeen, machine, rows, input.Start, input.Present, key);
    }

    static bool SameBytes(JsonElement a, JsonElement b)
    {
        try
        {
            var x = JsonMarshal.GetRawUtf8Value(a);
            var y = JsonMarshal.GetRawUtf8Value(b);
            return x.Length == y.Length && (Unsafe.AreSame(ref MemoryMarshal.GetReference(x), ref MemoryMarshal.GetReference(y)) || x.SequenceEqual(y));
        }
        catch (ObjectDisposedException) { return false; }
    }

    // Presence also updates machines that have never published a registry record.
    internal static IEnumerable<ReconciledFrame> Reconcile(RelayRegistrySnapshot registry, PresenceSnapshot presence, IReadOnlySet<string> removed)
    {
        var online = presence.Presence.Where(p => p.Kind == "host").ToDictionary(p => p.Id, StringComparer.Ordinal);
        var known = presence.Known?.Where(p => p.Kind == "host").ToDictionary(p => p.Id, StringComparer.Ordinal);
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var frame in registry.Frames)
        {
            var id = frame.GetProperty("machine").GetString()!;
            var hasRecord = frame.TryGetProperty("record", out var record);
            if (!hasRecord && known is not null && !known.ContainsKey(id) && !online.ContainsKey(id)) { continue; }
            listed.Add(id);
            online.TryGetValue(id, out var host);
            KnownMachine? offline = null;
            known?.TryGetValue(id, out offline);
            var stale = frame.TryGetProperty("stale", out var st) && st.ValueKind == JsonValueKind.True;
            var live = !stale && host is not null && (!hasRecord || frame.GetProperty("online").GetBoolean());
            yield return new(id, host?.Name ?? offline?.Name ?? Text(frame, "name"), live,
                offline?.LastSeen ?? (frame.TryGetProperty("lastSeen", out var seen) && seen.ValueKind == JsonValueKind.String ? seen.GetDateTimeOffset() : null),
                frame, (live || stale) && hasRecord ? record : null, stale, live ? null : offline?.Start, host is not null);
        }
        foreach (var host in online.Values.Where(p => !listed.Contains(p.Id) && !removed.Contains(p.Id)))
        {
            yield return new(host.Id, host.Name, true, null, null, null, Present: true);
        }
        foreach (var host in known?.Values.Where(p => !listed.Contains(p.Id) && !online.ContainsKey(p.Id) && !removed.Contains(p.Id)) ?? [])
        {
            yield return new(host.Id, host.Name, false, host.LastSeen, null, null, Start: host.Start);
        }
    }

    static string? Text(JsonElement frame, string key) =>
        frame.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // A session's fleet name in the roster as last published (the doorbell's label): no read, wait or lock, so it is safe under
    // the ringer's mailbox lock. Null with no publication, no row, no name, or rows that disagree. Display only; it grants nothing.
    internal string? PublishedName(string machine, string session)
    {
        if (Volatile.Read(ref published) is not { } view) { return null; }
        var names = view.Index.Find(session, machine).Where(m => m.Id == machine).SelectMany(m => FleetSessionIndex.Find(m.Sessions, session))
            .Select(s => s.Name).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return names is [{ Length: > 0 } name] ? name : null;
    }

    public Task<FleetRosterSnapshot> ReadForIdAsync(string id, string? machine, CancellationToken ct)
    {
        return ReadMeasuredAsync(Volatile.Read(ref relay), Volatile.Read(ref published), ct, id, machine);
    }

    async Task<FleetRosterSnapshot> ReadMeasuredAsync(ILocalFleetRegistry? current, LocalView? view, CancellationToken ct, string? id = null, string? machine = null)
    {
        var attempt = ReadMetrics.Begin();
        if (current is null)
        {
            attempt.Fail(RosterReadMiss.Disconnected);
            throw new InvalidOperationException("refused: this host isn't connected to the relay");
        }
        // Battery B8 (#7704): a read that needs the current publication, and finds the view a step behind the stream or presence
        // (their change event not yet handled), publishes it here and reads that, rather than refusing and being asked again. The
        // parse reuses every unchanged row, so this costs one row's work; an unchanged view costs nothing. A stream whose last
        // publication failed is not tried again here (its next change, or presence's, tries it), so a failing input cannot spin.
        if (RegistryReads.FreshRequested && current.RegistrySnapshot is { } stream
            && !(Volatile.Read(ref publicationError) is { } failed && ReferenceEquals(failed.Connection, current) && ReferenceEquals(failed.Registry, stream))
            && (view is null || !ReferenceEquals(view.Connection, current) || !ReferenceEquals(stream, view.Registry) || !ReferenceEquals(current.Snapshot, view.Presence)))
        {
            Refresh();
            view = Volatile.Read(ref published);
        }
        try
        {
            var snapshot = await ReadViewAsync(current, view, attempt, ct, id, machine);
            attempt.Succeed();
            return snapshot;
        }
        catch (OperationCanceledException) { attempt.Fail(RosterReadMiss.Canceled); throw; }
        catch (TimeoutException) { attempt.Fail(RosterReadMiss.Timeout); throw; }
        catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException or InvalidDataException)
        { attempt.Fail(RosterReadMiss.InvalidRecord); throw; }
        catch (Exception e) when (e is InvalidOperationException or IOException or HttpRequestException)
        { attempt.Fail(RosterReadMiss.RelayReadFailed); throw; }
    }

    Task<FleetRosterSnapshot> ReadViewAsync(ILocalFleetRegistry current, LocalView? view, RosterReadMetrics.Attempt attempt, CancellationToken ct, string? id = null, string? machine = null)
    {
        ct.ThrowIfCancellationRequested();
        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        void Refuse(RosterReadMiss cause, string message)
        {
            attempt.Fail(cause);
            throw new InvalidOperationException(message);
        }
        void Check()
        {
            if (!ReferenceEquals(current, Volatile.Read(ref relay))) { Refuse(RosterReadMiss.ConnectionChanged, "refused: the fleet connection changed during lookup"); }
            if (string.IsNullOrWhiteSpace(current.AccountId)) { Refuse(RosterReadMiss.AccountChanged, "refused: the fleet connection has no authenticated account scope"); }
            if (currentAccount is not null && currentAccount() != current.AccountId) { Refuse(RosterReadMiss.AccountChanged, "refused: the host account changed during lookup"); }
            var stream = current.RegistrySnapshot;
            if (view is null || view.InvalidationEpoch != Volatile.Read(ref invalidationEpoch)
                || !ReferenceEquals(view.Connection, current) || stream is null || stream.Generation != view.Registry.Generation)
            {
                var error = Volatile.Read(ref publicationError) is { } p && ReferenceEquals(p.Connection, current) && ReferenceEquals(p.Registry, stream) ? p.Message : null;
                var reason = error ?? current.RegistryStreamError ?? "not-ready";
                if (reason == "unsupported")
                { reason += ": relay does not advertise registryStreamV1; deploy a compatible relay before activating host fleet reads"; }
                Refuse(error is null ? RosterReadMiss.Unavailable : RosterReadMiss.InvalidRecord,
                    "refused: local fleet registry unavailable: " + reason);
            }
            if (RegistryReads.FreshRequested && (!ReferenceEquals(stream, view.Registry) || !ReferenceEquals(current.Snapshot, view.Presence)))
            { Refuse(RosterReadMiss.PublicationPending, "refused: local fleet registry update is still being published"); }
        }
        Check();
        var members = signedRoster?.Invoke() is { } roster ? Hosts(roster) : null;
        var now = clock.GetUtcNow();
        bool Expired(FleetMachine m) => m.ExpiredRead || m.Online && m.HasRegistryRecord &&
            (view!.Seen.TryGetValue(m.Id, out var seen) && clock.GetElapsedTime(seen) >= CacheAge
                || m.Order is not { } order || (order.At - now).Duration() > FleetRegistryReader.LiveWindow);
        var selected = id is null ? view!.Machines : view!.Index.Find(id, machine).ToImmutableArray();
        var machines = selected.Where(m => members?.Contains(m.Id) != false).Select(m =>
            view.Seen.TryGetValue(m.Id, out var seen) && clock.GetElapsedTime(seen) >= CacheAge
                ? m with { Sessions = [], Online = false, Verified = false, HasRegistryRecord = false, ExpiredRead = m.ExpiredRead || m.Online && m.HasRegistryRecord }
                : m.Online && m.HasRegistryRecord && (m.Order is not { } order || (order.At - now).Duration() > FleetRegistryReader.LiveWindow)
                    ? m with { Online = false, Verified = false, HasRegistryRecord = false, ExpiredRead = true } : m).ToImmutableArray();
        // An incomplete peer never masks a positive exact-ID match.
        if (id is null || !machines.Any(m => m.Online && FleetSessionIndex.Find(m.Sessions, id).Any()))
        {
            if (machines.Any(m => m.Online && m.Truncated)) { attempt.Fail(RosterReadMiss.Truncated); }
            else if (view!.Machines.Any(m => members?.Contains(m.Id) != false && (machine is null || m.Id == machine) && Expired(m)))
            { attempt.Fail(RosterReadMiss.Stale); }
        }
        return Task.FromResult(new FleetRosterSnapshot(current.AccountId, machines)
        {
            Completion = build =>
            {
                lock (accountGate)
                {
                    Check();
                    try
                    {
                        var final = signedRoster?.Invoke() is { } verified ? Hosts(verified) : null;
                        if (members is null ? final is not null : final is null || !members.SetEquals(final))
                        { Refuse(RosterReadMiss.MembershipChanged, "refused: fleet membership changed during lookup"); }
                    }
                    catch (InvalidOperationException) { attempt.Fail(RosterReadMiss.MembershipChanged); throw; }
                    return build();
                }
            },
        });
    }
}
