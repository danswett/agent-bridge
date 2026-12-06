using System.Collections.Immutable;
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

    void PresenceUpdated(IReadOnlyList<PresenceEntry> _) => Refresh();
    internal void Refresh()
    {
        lock (cache)
        {
            var connection = Volatile.Read(ref relay);
            var registry = connection?.RegistrySnapshot;
            if (connection is null || registry is null) { InvalidatePublication(); return; }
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
                var machines = Read(Reconcile(registry, presence, removed), enforceFreshness: true).ToImmutableArray();
                var seen = cache.ToImmutableDictionary(p => p.Key, p => p.Value.Seen, StringComparer.Ordinal);
                publicationError = null;
                Volatile.Write(ref published, new(connection, registry, presence, machines, new(machines), seen, Volatile.Read(ref invalidationEpoch)));
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or KeyNotFoundException or InvalidDataException)
            {
                publicationError = new(connection, registry, e.Message);
                InvalidatePublication();
            }
        }
    }

    // Presence also updates machines that have never published a registry record.
    internal static IEnumerable<JsonElement> Reconcile(RelayRegistrySnapshot registry, PresenceSnapshot presence, IReadOnlySet<string> removed)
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
            var live = host is not null && (!hasRecord || frame.GetProperty("online").GetBoolean());
            yield return JsonSerializer.SerializeToElement(new
            {
                machine = id, name = host?.Name ?? offline?.Name ?? Text(frame, "name"), online = live,
                lastSeen = offline?.LastSeen ?? (frame.TryGetProperty("lastSeen", out var seen) && seen.ValueKind == JsonValueKind.String ? seen.GetDateTimeOffset() : (DateTimeOffset?)null),
                record = live && hasRecord ? record : (JsonElement?)null,
            });
        }
        foreach (var host in online.Values.Where(p => !listed.Contains(p.Id) && !removed.Contains(p.Id)))
        {
            yield return JsonSerializer.SerializeToElement(new { machine = host.Id, name = host.Name, online = true });
        }
        foreach (var host in known?.Values.Where(p => !listed.Contains(p.Id) && !online.ContainsKey(p.Id) && !removed.Contains(p.Id)) ?? [])
        {
            yield return JsonSerializer.SerializeToElement(new { machine = host.Id, name = host.Name, online = false, lastSeen = host.LastSeen });
        }
    }

    static string? Text(JsonElement frame, string key) =>
        frame.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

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
        try { return await ReadViewAsync(current, view, attempt, ct, id, machine); }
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
                Refuse(error is null ? RosterReadMiss.Unavailable : RosterReadMiss.InvalidRecord,
                    "refused: local fleet registry unavailable: " + (error ?? current.RegistryStreamError ?? "not-ready"));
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
