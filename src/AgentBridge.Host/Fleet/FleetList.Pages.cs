using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// Opt-in paging (docs/protocol/agent-operations.md): the unpaged reply is one message, so a large
// fleet stops fitting it. One roster read is cut into whole machines and held for the connection.
public sealed partial class FleetList
{
    // Under SecureChannel.MaxMessageBytes with room to spare, counted as the whole response.
    const int PageBytes = 60_000;
    static readonly TimeSpan PageLifetime = TimeSpan.FromSeconds(15);
    readonly ConditionalWeakTable<IProtocolChannel, HeldPages> held = new();

    sealed record PageInfo(string Snapshot, int Index, int Count, int Rows,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Next);

    sealed record Page(IReadOnlyList<FleetListSession> Sessions, IReadOnlyList<FleetListMachine> Machines, [property: JsonPropertyName("page")] PageInfo Info);

    sealed record HeldPages(string Id, string Credential, long Taken, FleetRosterSnapshot Snapshot, IReadOnlyList<Page> Pages);

    async Task<object> PageAsync(IProtocolChannel channel, JsonElement page, bool withNames, AgentCredential caller, CancellationToken ct)
    {
        if (page.ValueKind != JsonValueKind.Object) { throw new InvalidOperationException("refused: fleet.list page must be an object"); }
        var clock = time ?? TimeProvider.System;
        if (!page.TryGetProperty("cursor", out var cursor))
        {
            var snapshot = await ReadAsync(ct);
            var id = RandomNumberGenerator.GetHexString(16, lowercase: true);
            var pages = Pack(id, snapshot.Machines, withNames, clock.GetUtcNow());
            HeldPages? taken = null;
            var first = snapshot.CompleteRead(() =>
            {
                taken = new(id, caller.Id, clock.GetTimestamp(), snapshot, pages);
                return Complete(caller, taken.Pages[0]);
            });
            held.AddOrUpdate(channel, taken!);
            return first;
        }
        // A cursor is good only on the connection and credential that took the snapshot, and only briefly.
        var text = cursor.ValueKind == JsonValueKind.String ? cursor.GetString() : null;
        if (held.TryGetValue(channel, out var kept) && clock.GetElapsedTime(kept.Taken) >= PageLifetime) { held.Remove(channel); kept = null; }
        var index = kept is null || kept.Credential != caller.Id ? -1
            : Enumerable.Range(1, kept.Pages.Count - 1).FirstOrDefault(i => Cursor(kept.Id, i) == text, -1);
        if (index < 0) { throw new InvalidOperationException("refused: fleet.list page cursor is unknown or expired; ask for the first page again"); }
        // The same fence as the first read (own-account mode and account unchanged); a refusal ends the snapshot.
        try { return kept!.Snapshot.CompleteRead(() => Complete(caller, kept.Pages[index])); }
        catch (InvalidOperationException) { held.Remove(channel); throw; }
    }

    static string Cursor(string id, int index) => $"{id}.{index}";

    // Whole machines in the unpaged order. A machine too big to share a page gets one to itself.
    static IReadOnlyList<Page> Pack(string id, IReadOnlyList<FleetMachine> roster, bool withNames, DateTimeOffset now)
    {
        var (sessions, machines) = Project(roster, withNames, now);
        // Sized with the widest numbers and cursor, so filling them in later cannot grow a page.
        var widest = new PageInfo(id, int.MaxValue, int.MaxValue, int.MaxValue, Cursor(id, int.MaxValue));
        bool Fits(List<FleetListSession> rows) =>
            ProtocolJson.ByteCount(new { re = long.MinValue, ok = true, result = (object)new Page(rows, machines, widest) }) <= PageBytes;
        var cut = new List<List<FleetListSession>> { new() };
        foreach (var machine in sessions.GroupBy(s => s.Machine, StringComparer.Ordinal))
        {
            if (cut[^1].Count > 0 && !Fits([.. cut[^1], .. machine])) { cut.Add([]); }
            cut[^1].AddRange(machine);
        }
        return cut.Select((rows, i) => new Page(rows, machines, new(id, i, cut.Count, sessions.Count, i + 1 < cut.Count ? Cursor(id, i + 1) : null))).ToList();
    }
}
