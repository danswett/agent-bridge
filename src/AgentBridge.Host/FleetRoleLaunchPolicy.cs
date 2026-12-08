using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Roster;

namespace AgentBridge.Host;

// The account-wide setting the person changes from the app or phone (fleet-launch-by-role.md, "Fleet-wide state").
// An active rostered person device signs it, so a same-account host key or an agent can never widen or re-enable it.
// Every change takes a higher Version, so a launch admitted under one version can never dispatch under another.
public sealed record FleetRoleAccountPolicy(string Account, long Version, string ChiefRole, FleetRoleLaunchPolicy Policy,
    string By, DateTimeOffset IssuedAt, byte[] Sig, Assertion? Uv = null)
{
    public const string Label = "agent-bridge fleet role policy v1";

    // What `By` signs: each field is its own framed part under a label no roster signature uses.
    public byte[] Signed() => Framing.F(Framing.Label(Label), Framing.Utf8(Account), Text(Version), Framing.Utf8(ChiefRole),
        [Policy.Enabled ? (byte)1 : (byte)0], Text(Policy.LivePerMachine), Text(Policy.LaunchesPerCallerPerHour),
        Framing.F([.. Policy.LeadRoles.Select(Framing.Utf8)]), Framing.Utf8(By), Text(IssuedAt.UtcTicks));

    static byte[] Text(long value) => Framing.Utf8(value.ToString(CultureInfo.InvariantCulture));
}

// One read of the account store: its current record (null when it has none) and this receiver's clock when the store
// confirmed that record current. The adapter must take ConfirmedAt from the authenticated store reply, never a cache.
public sealed record FleetRoleAccountRead(FleetRoleAccountPolicy? Policy, DateTimeOffset ConfirmedAt);

// Conflicting signed bodies at the highest version fail closed until a higher verified version arrives.
// This lives for the host run; a durable mark belongs to the account store adapter.
internal sealed class FleetRoleAccountFence
{
    readonly Lock gate = new();
    long highest;
    byte[]? highestDigest;
    bool conflicted;

    internal long Highest { get { lock (gate) { return highest; } } }

    internal bool Observe(long version, ReadOnlySpan<byte> signedBody)
    {
        var digest = SHA256.HashData(signedBody);
        lock (gate)
        {
            if (version < highest) { return false; }
            if (version == highest)
            {
                conflicted |= !digest.AsSpan().SequenceEqual(highestDigest);
                return !conflicted;
            }
            highest = version;
            highestDigest = digest;
            conflicted = false;
            return true;
        }
    }
}

// Receiver-local ceiling only. It never substitutes for the account policy or caller authentication.
public sealed record FleetRoleLaunchPolicy
{
    public static readonly FleetRoleLaunchPolicy Off = new();
    public bool Enabled { get; init; }
    public int LivePerMachine { get; init; } = 6;
    public int LaunchesPerCallerPerHour { get; init; } = 3;
    public IReadOnlyList<string> LeadRoles { get; init; } = [];

    public static FleetRoleLaunchPolicy Read(JsonElement value, List<string> problems)
    {
        const string path = "agents.fleetRoleLaunch";
        FleetRoleLaunchPolicy Invalid()
        {
            problems.Add($"{path} requires enabled, livePerMachine (1..60), launchesPerCallerPerHour (1..60) and unique leadRoles; it is off");
            return Off;
        }
        if (value.ValueKind != JsonValueKind.Object) { return Invalid(); }
        var fields = value.EnumerateObject().Select(p => p.Name).ToArray();
        string[] known = ["enabled", "livePerMachine", "launchesPerCallerPerHour", "leadRoles"];
        if (fields.Length != known.Length || fields.Distinct(StringComparer.Ordinal).Count() != fields.Length
            || fields.Any(f => !known.Contains(f, StringComparer.Ordinal))
            || !value.TryGetProperty("enabled", out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("livePerMachine", out var live) || !Cap(live, out var maxLive)
            || !value.TryGetProperty("launchesPerCallerPerHour", out var hourly) || !Cap(hourly, out var maxHourly)
            || !value.TryGetProperty("leadRoles", out var roles) || roles.ValueKind != JsonValueKind.Array
            || roles.GetArrayLength() is 0 or > 16) { return Invalid(); }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in roles.EnumerateArray())
        {
            if (role.ValueKind != JsonValueKind.String || role.GetString() is not { } name
                || !LaunchProtocol.IsRole(name) || !names.Add(name)) { return Invalid(); }
        }
        return new() { Enabled = enabled.GetBoolean(), LivePerMachine = maxLive,
            LaunchesPerCallerPerHour = maxHourly, LeadRoles = names.ToArray() };
    }

    static bool Cap(JsonElement value, out int cap)
    {
        cap = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out cap) && cap is >= 1 and <= 60;
    }
}
