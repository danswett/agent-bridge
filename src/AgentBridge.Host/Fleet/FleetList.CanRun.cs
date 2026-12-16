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
    async Task<object> CanRunAsync(JsonElement data, Reader caller, CancellationToken ct)
    {
        if (data.GetProperty("canRun").ValueKind != JsonValueKind.True || data.EnumerateObject().Any(p => p.Name is not ("canRun" or "fresh"))
            || data.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != data.EnumerateObject().Count())
        { throw new InvalidOperationException("refused: fleet.list canRun takes only canRun: true"); }
        var snapshot = await ReadAsync(ct);
        return snapshot.CompleteRead(() => Complete(caller, CanRun(snapshot.Machines, (time ?? TimeProvider.System).GetUtcNow())));
    }

    // A machine with no valid offer, offline, or with no record of its own (FleetMachine.Launch is null for both) is left out: its Can run is not reported. Stale: the
    // record is older than the roster's live window, so what it lists may have changed.
    internal static object CanRun(IReadOnlyList<FleetMachine> machines, DateTimeOffset now) => new
    {
        machines = machines.Where(m => m is { Order: not null, Launch: { } launch } && FleetLaunchOffers.Valid(launch))
            .OrderBy(m => m.Id, StringComparer.Ordinal)
            .Select(m => new FleetCanRun(m.Id, JsonSerializer.Deserialize<FleetLaunchOffer>(m.Launch!.Value, ProtocolJson.Options)!.Agents, m.Order!.Value.At,
                (m.Order.Value.At - now).Duration() > FleetRegistryReader.LiveWindow ? true : null))
            .ToList(),
    };
}

public sealed record FleetCanRun(string Machine, IReadOnlyList<FleetLaunchAgent> Agents, DateTimeOffset ObservedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Stale = null);
