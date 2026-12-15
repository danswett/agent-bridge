using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Protocol;

public sealed record HealthObservation(string Value, DateTimeOffset ObservedAt);

// The host stopped lane delivery for Value (journal, worker or pump-exception) at Since; it clears when delivery resumes.
public sealed record LaneDeliveryStop(string Value, DateTimeOffset Since, DateTimeOffset ObservedAt)
{
    public static bool IsReason(string value) => value is "journal" or "worker" or "pump-exception";
    // The only attention a sender passes on: exactly what Text writes, so a peer cannot smuggle other words into it.
    public static bool IsText(string? text) => text is { Length: <= 64 } && Regex.IsMatch(text, @"\Alane delivery stopped: (?:journal|worker|pump-exception) since [0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    [System.Text.Json.Serialization.JsonIgnore] public string Attention => Text(Value, Since);
    public static string Text(string reason, DateTimeOffset since) => "lane delivery stopped: " + reason + " since " + since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
}

// Informational only: never a grant or an update command. HostChannel: release or dev (the host's build); HostArch: x64, arm64 or x86
// (owner, Dec 15: the fleet view shows each machine's host version, channel and architecture, from the roster only).
public sealed record MachineHealth(HealthObservation? HostVersion, HealthObservation? UpdateState, LaneDeliveryStop? LaneDelivery = null, HealthObservation? DevBoxKeepAwake = null,
    HealthObservation? HostChannel = null, HealthObservation? HostArch = null)
{
    public const string RelayCapability = "rosterMachineHealthV1";
    // Older relays refuse an unknown health member, so the host sends laneDelivery only to relays that offer this.
    public const string LaneDeliveryCapability = "rosterLaneDeliveryV1";
    public const string DevBoxKeepAwakeCapability = "rosterDevBoxKeepAwakeV1";
    // Older relays refuse the unknown hostChannel and hostArch members, so the host sends them only to relays that offer this.
    public const string HostBuildCapability = "rosterHostBuildV1";
    // Dark until every host reading the roster has this reader: an older reader drops the whole health block (version, update state,
    // lane and Dev Box warnings) on an unknown member. Turned on in a later release, as the reader floor allows.
    public const bool PublishHostBuild = false;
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
        HealthObservation? version = null, update = null, devBox = null, channel = null, arch = null;
        LaneDeliveryStop? lane = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in value.EnumerateObject())
        {
            if (p.Name == "laneDelivery")
            {
                if (!seen.Add(p.Name) || p.Value.ValueKind != JsonValueKind.Object
                    || !p.Value.EnumerateObject().Select(f => f.Name).Order(StringComparer.Ordinal).SequenceEqual(["observedAt", "since", "value"])
                    || p.Value.GetProperty("value") is not { ValueKind: JsonValueKind.String } reason || !LaneDeliveryStop.IsReason(reason.GetString()!)
                    || Stamp(p.Value.GetProperty("since")) is not { } since || Stamp(p.Value.GetProperty("observedAt")) is not { } observed) { return null; }
                lane = new(reason.GetString()!, since, observed);
                continue;
            }
            if (!seen.Add(p.Name) || p.Name is not ("hostVersion" or "updateState" or "devBoxKeepAwake" or "hostChannel" or "hostArch")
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
            else if (p.Name == "updateState")
            {
                if (word is not ("current" or "pending" or "failed")) { return null; }
                update = new(word, at);
            }
            else if (p.Name == "hostChannel")
            {
                if (word is not ("release" or "dev")) { return null; }
                channel = new(word, at);
            }
            else if (p.Name == "hostArch")
            {
                if (word is not ("x64" or "arm64" or "x86")) { return null; }
                arch = new(word, at);
            }
            else
            {
                if (word != "may-hibernate") { return null; }
                devBox = new(word, at);
            }
        }
        return seen.Count == 0 ? null : new(version, update, lane, devBox, channel, arch);
    }

    static DateTimeOffset? Stamp(JsonElement stamp) =>
        stamp.ValueKind == JsonValueKind.String && stamp.GetString() is { Length: <= 40 } && stamp.TryGetDateTimeOffset(out var at) ? at : null;

    public MachineHealth? Fresh(DateTimeOffset now)
    {
        HealthObservation? Keep(HealthObservation? observation) =>
            observation is not null && (observation.ObservedAt - now).Duration() <= LiveWindow ? observation : null;
        var lane = LaneDelivery is not null && (LaneDelivery.ObservedAt - now).Duration() <= LiveWindow ? LaneDelivery : null;
        var fresh = new MachineHealth(Keep(HostVersion), Keep(UpdateState), lane, Keep(DevBoxKeepAwake), Keep(HostChannel), Keep(HostArch));
        return fresh.HostVersion is null && fresh.UpdateState is null && fresh.LaneDelivery is null && fresh.DevBoxKeepAwake is null
            && fresh.HostChannel is null && fresh.HostArch is null ? null : fresh;
    }
}
