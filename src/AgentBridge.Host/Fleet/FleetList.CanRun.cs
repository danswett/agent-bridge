using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

public sealed partial class FleetList
{
    // fleet.list {"canRun": true} (#7654; ui.md §6.6.1 rule 4): what each online machine's host lists it can run, from the launch
    // offer in its signed roster record only (owner, Dec 15: the Fleet page reads the roster). Read once for the page rather than
    // repeated on every page's machine summaries (each offer is up to 4 KiB). Workspaces are not in it, and nothing here grants a
    // launch: a launch still asks launchOptions for that host, which refuses a stale or switched-off offer.
    // Paged so an answer always fits one transport message (offers are up to 4 KiB each): cursor is the last machine of the page
    // before, and next says there is more. Each page is read afresh, so a machine may come or go between pages.
    async Task<object> CanRunAsync(JsonElement data, Reader caller, CancellationToken ct)
    {
        if (data.GetProperty("canRun").ValueKind != JsonValueKind.True || data.EnumerateObject().Any(p => p.Name is not ("canRun" or "fresh" or "cursor"))
            || data.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != data.EnumerateObject().Count()
            || data.TryGetProperty("cursor", out var c) && (c.ValueKind != JsonValueKind.String || !AgentBridge.Transport.Wire.IsDeviceId(c.GetString())))
        { throw new InvalidOperationException("refused: fleet.list canRun takes only canRun: true, and the cursor its last page gave"); }
        var cursor = data.TryGetProperty("cursor", out var at) ? at.GetString()!.ToLowerInvariant() : null;
        var snapshot = await ReadAsync(ct);
        return snapshot.CompleteRead(() => Complete(caller, CanRun(snapshot.Machines, (time ?? TimeProvider.System).GetUtcNow(), cursor)));
    }

    // A machine with no valid offer, offline, or with no record of its own (FleetMachine.Launch is null for both) is left out: its Can run is not reported. Stale: the
    // record is older than the roster's live window, so what it lists may have changed.
    internal static object CanRun(IReadOnlyList<FleetMachine> machines, DateTimeOffset now, string? cursor = null)
    {
        var all = machines.Where(m => m is { Order: not null, Launch: { } launch } && FleetLaunchOffers.Valid(launch)
                && (cursor is null || string.CompareOrdinal(m.Id, cursor) > 0))
            .OrderBy(m => m.Id, StringComparer.Ordinal)
            .Select(m => new FleetCanRun(m.Id, JsonSerializer.Deserialize<FleetLaunchOffer>(m.Launch!.Value, ProtocolJson.Options)!.Agents, m.Order!.Value.At,
                (m.Order.Value.At - now).Duration() > FleetRegistryReader.LiveWindow ? true : null))
            .ToList();
        var page = new List<FleetCanRun>();
        foreach (var machine in all)
        {
            // Room kept for next, which a cut page carries, and for the longest request id (long.MinValue), as a script's read is
            // measured again before it is answered (AgentCredentials.CompleteFleetRead).
            if (page.Count > 0 && ProtocolJson.ByteCount(new { re = long.MinValue, ok = true, result = new { machines = page.Append(machine), next = machine.Machine } })
                > AgentBridge.Transport.SecureChannel.MaxMessageBytes) { break; }
            page.Add(machine);
        }
        return new { machines = page, next = page.Count < all.Count ? page[^1].Machine : null };
    }
}

public sealed record FleetCanRun(string Machine, IReadOnlyList<FleetLaunchAgent> Agents, DateTimeOffset ObservedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Stale = null);
