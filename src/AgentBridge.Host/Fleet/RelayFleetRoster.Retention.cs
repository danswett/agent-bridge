using System.Collections.Immutable;
using System.Text.Json;
using AgentBridge.Host.Migration;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

public sealed partial class RelayFleetRoster
{
    const int CheckpointBytes = 8 * 1024 * 1024;
    sealed record RetainedOrder(string Epoch, long Seq, DateTimeOffset At);
    // Rehydrated is JSON-ignored on FleetMachine, so the checkpoint carries it: a relay-rehydrated order is no replay barrier.
    sealed record RetainedRow(FleetMachine Machine, DateTimeOffset Expires, RetainedOrder? Order, bool Rehydrated = false);
    sealed record RetainedView(string Account, string Generation, long Revision, DateTimeOffset CapturedAt, ImmutableArray<RetainedRow> Rows);
    sealed record RetainedState(RetainedView View, long Captured);
    readonly string? checkpointPath;
    readonly Action<string> retentionLog;
    RetainedState? retained;
    readonly object checkpointGate = new();
    RetainedView? pendingCheckpoint;
    Task checkpointWriter = Task.CompletedTask;
    bool checkpointWriting;
    public bool HasRetainedDisplay => !RegistryReads.FreshRequested && Volatile.Read(ref published) is null && Volatile.Read(ref retained) is not null;
    RetainedState? restored;

    // Copilot review (#9119): aged on the monotonic clock, as ReadDisplayAsync ages the retained view.
    public IReadOnlyList<FleetMachine> Restored(string account)
    {
        var held = Volatile.Read(ref restored);
        if (held is null || held.View.Account != account) { return []; }
        var elapsed = clock.GetElapsedTime(held.Captured);
        return held.View.Rows.Where(r => r.Expires - held.View.CapturedAt > elapsed).Select(r => r.Machine).ToList();
    }

    static FleetMachine DisplayOnly(FleetMachine machine) => machine with
    {
        Online = false, Verified = false, HasRegistryRecord = false, MessagingTrust = null,
        Launch = null, Health = null, HealthReader = null, ConnectionUnavailable = true, InPresence = false,
    };

    void Retain(string account, RelayRegistrySnapshot registry, ImmutableArray<FleetMachine> machines, ImmutableDictionary<string, long> seen)
    {
        if (string.IsNullOrWhiteSpace(account) || currentAccount is not null && currentAccount() != account) { return; }
        var now = clock.GetUtcNow();
        var stamp = clock.GetTimestamp();
        var rows = machines.Where(m => seen.ContainsKey(m.Id))
            .Select(m => new RetainedRow(DisplayOnly(m), now + CacheAge - clock.GetElapsedTime(seen[m.Id], stamp),
                m.Order is { } order ? new(order.Epoch, order.Seq, order.At) : null, m.Rehydrated))
            .Where(r => r.Expires > now).ToImmutableArray();
        var view = new RetainedView(account, registry.Generation, registry.Revision, now, rows);
        Volatile.Write(ref retained, new(view, stamp));
        if (checkpointPath is null) { return; }
        lock (checkpointGate)
        {
            pendingCheckpoint = view;
            if (!checkpointWriting) { checkpointWriting = true; checkpointWriter = Task.Run(PersistPendingAsync); }
        }
    }

    internal Task FlushCheckpointAsync() { lock (checkpointGate) { return checkpointWriter; } }

    async Task PersistPendingAsync()
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(75));
            RetainedView? view;
            lock (checkpointGate)
            {
                view = pendingCheckpoint; pendingCheckpoint = null;
                if (view is null) { checkpointWriting = false; return; }
            }
            WriteCheckpoint(view);
        }
    }

    void WriteCheckpoint(RetainedView view)
    {
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(view);
            if (view.Rows.Length > 256 || bytes.Length > CheckpointBytes) { throw new InvalidDataException(); }
            DurableFile.Write(checkpointPath!, bytes);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or NotSupportedException)
        { retentionLog("fleet reader checkpoint: write failed"); }
    }

    void RestoreCheckpoint()
    {
        if (checkpointPath is null || currentAccount?.Invoke() is not { Length: > 0 } account) { return; }
        try
        {
            using var file = new FileStream(checkpointPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > CheckpointBytes) { throw new InvalidDataException(); }
            var bytes = new byte[checked((int)file.Length)];
            file.ReadExactly(bytes);
            if (file.ReadByte() != -1) { throw new InvalidDataException(); }
            var view = JsonSerializer.Deserialize<RetainedView>(bytes) ?? throw new InvalidDataException();
            var now = clock.GetUtcNow();
            if (view.Account != account) { return; }
            if (view.CapturedAt > now || view.Rows.IsDefault || view.Rows.Length > 256
                || view.Rows.Any(r => r is null || r.Machine is null || r.Machine.Sessions is null
                    || string.IsNullOrWhiteSpace(r.Machine.Id)
                    || r.Machine.Sessions.Any(s => s is null || string.IsNullOrWhiteSpace(s.Node))
                    || r.Expires > view.CapturedAt + CacheAge
                    || r.Order is { } order && (order.Epoch is not { Length: 16 } || order.Seq < 1))
                || view.Rows.Select(r => r.Machine.Id).Distinct(StringComparer.Ordinal).Count() != view.Rows.Length)
            { throw new InvalidDataException(); }
            var rows = view.Rows.Where(r => r.Expires > now).Select(r => r with
            { Machine = DisplayOnly(r.Machine) with { Order = r.Order is { } o ? (o.Epoch, o.Seq, o.At) : null } }).ToImmutableArray();
            foreach (var row in rows)
            { cache[row.Machine.Id] = (row.Machine with { ConnectionUnavailable = false, Rehydrated = row.Rehydrated }, clock.GetTimestamp() - (long)((CacheAge - (row.Expires - now)).TotalSeconds * clock.TimestampFrequency)); }
            previousRegistry = new(view.Generation, view.Revision,
                rows.Select(r => JsonSerializer.SerializeToElement(new { machine = r.Machine.Id })).ToImmutableArray());
            var state = new RetainedState(view with { CapturedAt = now, Rows = rows }, clock.GetTimestamp());
            Volatile.Write(ref retained, state);
            Volatile.Write(ref restored, state);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException)
        { retentionLog("fleet reader checkpoint: read failed"); }
    }

    // Counted once (RosterStats): a read handed to ReadScopedAsync is counted there; a retained one here, its completion refusals
    // charged to that same read.
    public Task<FleetRosterSnapshot> ReadDisplayAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) { ReadMetrics.Record(RosterReadMiss.Canceled); ct.ThrowIfCancellationRequested(); }
        var held = Volatile.Read(ref retained);
        if (RegistryReads.FreshRequested || Volatile.Read(ref published) is not null || held is null) { return ReadScopedAsync(ct); }
        var epoch = Volatile.Read(ref connectionEpoch);
        void Check()
        {
            var connection = Volatile.Read(ref relay);
            var account = currentAccount is null ? connection?.AccountId : currentAccount();
            // A fresh page continuation completes here too, and never consumes retained history.
            if (RegistryReads.FreshRequested || string.IsNullOrWhiteSpace(account) || account != held.View.Account
                || connection is not null && connection.AccountId != account || epoch != Volatile.Read(ref connectionEpoch)
                || !ReferenceEquals(held, Volatile.Read(ref retained)) || Volatile.Read(ref published) is not null)
            { throw new InvalidOperationException("refused: retained fleet account or publication changed"); }
        }
        try { Check(); }
        catch (InvalidOperationException) { ReadMetrics.Record(RosterReadMiss.AccountChanged); throw; }
        var members = Members();
        var elapsed = clock.GetElapsedTime(held.Captured);
        var machines = held.View.Rows.Where(r => r.Expires - held.View.CapturedAt > elapsed && members?.Contains(r.Machine.Id) != false)
            .Select(r => DisplayOnly(r.Machine)).ToImmutableArray();
        if (machines.IsEmpty) { return ReadScopedAsync(ct); }
        var attempt = ReadMetrics.Begin();
        attempt.Succeed();
        return Task.FromResult(new FleetRosterSnapshot(held.View.Account, machines)
        {
            Completion = build =>
            {
                lock (accountGate)
                {
                    try { Check(); }
                    catch (InvalidOperationException) { attempt.Fail(RosterReadMiss.AccountChanged); throw; }
                    var final = Members();
                    if (members is null ? final is not null : final is null || !members.SetEquals(final))
                    { attempt.Fail(RosterReadMiss.MembershipChanged); throw new InvalidOperationException("refused: fleet membership changed during retained lookup"); }
                    if (held.View.Rows.Any(r => machines.Any(m => m.Id == r.Machine.Id)
                        && r.Expires - held.View.CapturedAt <= clock.GetElapsedTime(held.Captured)))
                    { attempt.Fail(RosterReadMiss.Stale); throw new InvalidOperationException("refused: retained fleet history expired"); }
                    return build();
                }
            },
        });
    }
}
