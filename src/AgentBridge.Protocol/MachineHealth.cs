using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Protocol;

public sealed record HealthObservation(string Value, DateTimeOffset ObservedAt);

// Informational only: never a grant or an update command.
public sealed record MachineHealth(HealthObservation? HostVersion, HealthObservation? UpdateState)
{
    public const string RelayCapability = "rosterMachineHealthV1";
    public static readonly TimeSpan LiveWindow = TimeSpan.FromSeconds(60);

    public static bool IsVersion(string value) => value.Length <= 64 && Regex.IsMatch(value,
        @"\A[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?(?:[-+][A-Za-z0-9.-]+)?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static MachineHealth? Read(JsonElement value)
    {
        try { return Check(value); }
        catch (InvalidOperationException) { return null; }
    }

    static MachineHealth? Check(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) { return null; }
        HealthObservation? version = null, update = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in value.EnumerateObject())
        {
            if (!seen.Add(p.Name) || p.Name is not ("hostVersion" or "updateState")
                || p.Value.ValueKind != JsonValueKind.Object
                || !p.Value.EnumerateObject().Select(f => f.Name).Order(StringComparer.Ordinal).SequenceEqual(["observedAt", "value"])
                || p.Value.GetProperty("value") is not { ValueKind: JsonValueKind.String } text
                || p.Value.GetProperty("observedAt") is not { ValueKind: JsonValueKind.String } stamp
                || stamp.GetString() is not { Length: <= 40 } || !stamp.TryGetDateTimeOffset(out var at)) { return null; }
            var word = text.GetString()!;
            if (p.Name == "hostVersion")
            {
                if (!IsVersion(word)) { return null; }
                version = new(word, at);
            }
            else
            {
                if (word is not ("current" or "pending" or "failed")) { return null; }
                update = new(word, at);
            }
        }
        return seen.Count == 0 ? null : new(version, update);
    }

    public MachineHealth? Fresh(DateTimeOffset now)
    {
        HealthObservation? Keep(HealthObservation? observation) =>
            observation is not null && (observation.ObservedAt - now).Duration() <= LiveWindow ? observation : null;
        var fresh = new MachineHealth(Keep(HostVersion), Keep(UpdateState));
        return fresh.HostVersion is null && fresh.UpdateState is null ? null : fresh;
    }
}
