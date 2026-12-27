using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// Opt-in paging (docs/protocol/agent-operations.md): the unpaged reply is one message, so a large
// fleet stops fitting it. One roster read is cut into bounded pages and held for the connection.
public sealed partial class FleetList
{
    // Under SecureChannel.MaxMessageBytes with room to spare, counted as the whole response.
    const int PageBytes = 60_000;
    const int MaxPageRows = 256;
    static readonly TimeSpan PageLifetime = TimeSpan.FromSeconds(15);
    readonly ConditionalWeakTable<IProtocolChannel, HeldPages> held = new();

    internal sealed record PageInfo(string Snapshot, int Index, int Count, int Rows,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Next);

    internal sealed record Page(IReadOnlyList<FleetListSession> Sessions, IReadOnlyList<FleetListMachine> Machines, [property: JsonPropertyName("page")] PageInfo Info);

    sealed record HeldPages(string Id, string Credential, long Taken, DateTimeOffset ObservedAt, FleetRosterSnapshot Snapshot, IReadOnlyList<Page> Pages,
        IReadOnlyList<MachineHealth?> Signed)
    {
        public PageExpiry? Expiry { get; set; }
    }

    // Timer state must not root the connection or its roster after the connection is collected.
    sealed class PageExpiry(ConditionalWeakTable<IProtocolChannel, HeldPages> table, WeakReference<IProtocolChannel> channel, string id) : IDisposable
    {
        ITimer? timer;
        public void Start(TimeProvider clock, TimeSpan remaining)
        {
            timer = clock.CreateTimer(static state => ((PageExpiry)state!).Expire(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            timer.Change(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
        void Expire()
        {
            lock (table)
            {
                if (channel.TryGetTarget(out var key) && table.TryGetValue(key, out var kept) && kept.Id == id) { table.Remove(key); }
            }
            Dispose();
        }
        public void Dispose() => timer?.Dispose();
    }

    void HoldPages(IProtocolChannel channel, HeldPages kept, TimeProvider clock)
    {
        lock (held)
        {
            if (held.TryGetValue(channel, out var previous)) { previous.Expiry?.Dispose(); }
            kept.Expiry = new(held, new(channel), kept.Id);
            held.AddOrUpdate(channel, kept);
            kept.Expiry.Start(clock, PageLifetime - clock.GetElapsedTime(kept.Taken));
        }
    }

    HeldPages? KeptPages(IProtocolChannel channel, TimeProvider clock)
    {
        lock (held)
        {
            if (!held.TryGetValue(channel, out var kept)) { return null; }
            if (clock.GetElapsedTime(kept.Taken) < PageLifetime) { return kept; }
            held.Remove(channel);
            kept.Expiry?.Dispose();
            return null;
        }
    }

    void ReleasePages(IProtocolChannel channel, HeldPages kept)
    {
        lock (held)
        {
            if (held.TryGetValue(channel, out var current) && ReferenceEquals(current, kept)) { held.Remove(channel); }
            kept.Expiry?.Dispose();
        }
    }

    async Task<object> PageAsync(IProtocolChannel channel, JsonElement page, bool withNames, Reader caller, Laps laps, CancellationToken ct)
    {
        if (page.ValueKind != JsonValueKind.Object) { throw new InvalidOperationException("refused: fleet.list page must be an object"); }
        var clock = time ?? TimeProvider.System;
        if (!page.TryGetProperty("cursor", out var cursor))
        {
            var size = MaxPageRows;
            if (page.TryGetProperty("size", out var requested)
                && (requested.ValueKind != JsonValueKind.Number || !requested.TryGetInt32(out size) || size is < 1 or > MaxPageRows))
            { throw new InvalidOperationException($"refused: fleet.list page size must be an integer from 1 to {MaxPageRows}"); }
            var snapshot = await ReadAsync(ct);
            laps.Lap("read");
            var id = RandomNumberGenerator.GetHexString(16, lowercase: true);
            var observedAt = clock.GetUtcNow();
            var pages = Pack(id, snapshot.Machines, withNames, observedAt, size);
            laps.Lap("project");
            // The signed health each machine held when the snapshot was taken; later pages recompute lastKnown only from it.
            var signed = snapshot.Machines.OrderBy(m => m.Id, StringComparer.Ordinal).Select(m => m.Health).ToList();
            HeldPages? taken = null;
            var first = snapshot.CompleteRead(() =>
            {
                taken = new(id, caller.Key, clock.GetTimestamp(), observedAt, snapshot, pages, signed);
                return Complete(caller, Recheck(taken.Pages[0], snapshot, signed, observedAt));
            });
            laps.Lap("complete");
            HoldPages(channel, taken!, clock);
            return first;
        }
        if (page.TryGetProperty("size", out _))
        { throw new InvalidOperationException("refused: fleet.list page size belongs on the first request, not a cursor"); }
        // A cursor is good only on the connection and credential that took the snapshot, and only briefly.
        var text = cursor.ValueKind == JsonValueKind.String ? cursor.GetString() : null;
        var kept = KeptPages(channel, clock);
        var index = kept is null || kept.Credential != caller.Key ? -1
            : Enumerable.Range(1, kept.Pages.Count - 1).FirstOrDefault(i => Cursor(kept.Id, i) == text, -1);
        if (index < 0) { throw new InvalidOperationException("refused: fleet.list page cursor is unknown or expired; ask for the first page again"); }
        // The same fence as the first read (own-account mode and account unchanged); a refusal ends the snapshot.
        try
        {
            var next = kept!.Snapshot.CompleteRead(() =>
            {
                if (clock.GetElapsedTime(kept.Taken) >= PageLifetime)
                { throw new InvalidOperationException("refused: fleet.list page cursor is unknown or expired; ask for the first page again"); }
                return Complete(caller, Recheck(kept.Pages[index], kept.Snapshot, kept.Signed, kept.ObservedAt));
            });
            laps.Lap("complete");
            return next;
        }
        catch (InvalidOperationException) { ReleasePages(channel, kept!); throw; }
    }

    static string Cursor(string id, int index) => $"{id}.{index}";

    // Like health, lastKnown comes from what the snapshot held (the page was sized from it); the current read only gates it,
    // so a different record seen between pages can neither change lastKnown nor grow the page past its budget.
    Page Recheck(Page page, FleetRosterSnapshot snapshot, IReadOnlyList<MachineHealth?> signed, DateTimeOffset observedAt)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        var ordered = snapshot.Machines.OrderBy(m => m.Id, StringComparer.Ordinal).ToList();
        var current = ProjectMachines(ordered, now, observedAt);
        return page with { Machines = page.Machines.Select((kept, i) =>
        {
            var health = current[i].Health is null ? null : kept.Health?.Fresh(now);
            return kept with
            {
                Health = health,
                SessionsByState = current[i].SessionsByState,
                LastKnown = ordered[i].Health is null ? null : FleetLastKnown.From(signed[i], health, now),
            };
        }).ToList() };
    }

    // Keep machines whole when both bounds permit; otherwise split their rows in the unpaged order.
    internal static IReadOnlyList<Page> Pack(string id, IReadOnlyList<FleetMachine> roster, bool withNames, DateTimeOffset now, int pageSize = MaxPageRows)
    {
        var (sessions, machines) = Project(roster, withNames, now);
        // A later page recomputes lastKnown, so the budget reserves the most the signed health could give it.
        var signed = roster.OrderBy(m => m.Id, StringComparer.Ordinal).Select(m => m.Health).ToList();
        var widestMachines = machines.Select((m, i) => (m.SessionsByState is null ? m : m with
        { SessionsByState = m.SessionsByState.ToDictionary(p => p.Key, _ => int.MaxValue) }) with { LastKnown = FleetLastKnown.Widest(signed[i]) }).ToList();
        // Sized with the widest numbers and cursor, so filling them in later cannot grow a page.
        var widest = new PageInfo(id, int.MaxValue, int.MaxValue, int.MaxValue, Cursor(id, int.MaxValue));
        var budget = PageBytes - ProtocolJson.ByteCount(new { re = long.MinValue, ok = true, result = (object)new Page([], widestMachines, widest) });
        if (budget < 0) { throw new InvalidOperationException("refused: fleet.list page machine summaries exceed the response budget"); }
        var cut = new List<List<FleetListSession>> { new() };
        var used = 0;
        void Append(List<FleetListSession> rows, int bytes)
        {
            if (bytes > budget) { throw new InvalidOperationException("refused: fleet.list page session exceeds the response budget"); }
            if (cut[^1].Count > 0 && (cut[^1].Count + rows.Count > pageSize || (long)used + 1 + bytes > budget))
            { cut.Add([]); used = 0; }
            used += bytes + (cut[^1].Count > 0 ? 1 : 0);
            cut[^1].AddRange(rows);
        }
        foreach (var machine in sessions.GroupBy(s => s.Machine, StringComparer.Ordinal))
        {
            var rows = machine.ToList();
            var bytes = ProtocolJson.ByteCount(rows) - 2;
            if (rows.Count <= pageSize && bytes <= budget) { Append(rows, bytes); }
            else { foreach (var row in rows) { Append([row], ProtocolJson.ByteCount(row)); } }
        }
        return cut.Select((rows, i) => new Page(rows, machines, new(id, i, cut.Count, sessions.Count, i + 1 < cut.Count ? Cursor(id, i + 1) : null))).ToList();
    }
}
