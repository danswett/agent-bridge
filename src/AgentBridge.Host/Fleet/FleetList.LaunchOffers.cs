using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

public sealed partial class FleetList
{
    public Func<string, bool>? LaunchReadReady { get; init; }

    async Task<object> LaunchOptionsAsync(JsonElement data, JsonElement target, AgentCredential caller, CancellationToken ct)
    {
        if (target.ValueKind != JsonValueKind.String || !Wire.IsDeviceId(target.GetString())
            || data.EnumerateObject().Any(p => p.Name is not ("launchOptions" or "fresh"))
            || data.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != data.EnumerateObject().Count())
        { throw new InvalidOperationException("refused: fleet.list launchOptions needs an exclusive exact host device ID"); }
        if (RoutingRoster is not IScopedFleetRoster scoped)
        { throw new InvalidOperationException("refused: fleet.list launchOptions needs an authenticated account-scoped registry"); }
        using var fresh = RegistryReads.Scope(true);
        var snapshot = await scoped.ReadScopedAsync(ct);
        if (string.IsNullOrWhiteSpace(snapshot.FleetScope))
        { throw new InvalidOperationException("refused: fleet.list launchOptions has no authenticated account scope"); }
        var matches = snapshot.Machines.Where(m => m.Id == target.GetString()).Take(2).ToArray();
        var now = (time ?? TimeProvider.System).GetUtcNow();
        object result = matches.Length == 1 && matches[0] is { Online: true, HasRegistryRecord: true, Order: { } order, Launch: { } launch }
            && (order.At - now).Duration() <= FleetRegistryReader.LiveWindow && FleetLaunchOffers.Valid(launch)
            && launch.GetProperty("launchRequest").GetBoolean() && LaunchReadReady?.Invoke(matches[0].Id) == true
            ? new { result = "found", machine = matches[0].Id, fleetScope = snapshot.FleetScope, launch }
            : new FindRefusal("refused: fleet.list launchOptions is unknown, offline, stale, unavailable or missing");
        result = snapshot.CompleteRead(() => Complete(caller, result));
        return result is FindRefusal refused ? throw new InvalidOperationException(refused.Reason) : result;
    }
}
