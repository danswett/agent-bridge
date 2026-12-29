using System.Text.Json;

namespace AgentBridge.Roster;

// Record-level machine metadata (fleet-registry-extension.md, machine groups): identity, load, connectivity and counts.
// Descriptive and untrusted like session metadata: no placement, launch or liveness decision reads it.
public static class RosterMachineMetadata
{
    public const string Member = "machineMetadata";

    // The relay advertises rosterMetadataMachineV1 and so admits the member (#4969 R2h).
    public static bool Advertised => true;

    static readonly Dictionary<string, string[]> Sources = new()
    {
        ["identity"] = ["person-claim"],
        ["load"] = ["host-observed"],
        ["connectivity"] = ["host-observed"],
        ["counts"] = ["host-observed"],
    };

    // `retain` and `reencoded`: as for session metadata (RosterRoleMetadata.Read).
    public static JsonElement? Read(JsonElement value, bool retain = false, bool reencoded = false) =>
        RosterRoleMetadata.Envelope(value, "machine", 1 + $"\"{Member}\":".Length, 512, 4, Sources, Sources.ContainsKey, Payload, retain, reencoded);

    static void Payload(string group, JsonElement payload, JsonElement o)
    {
        switch (group)
        {
            case "identity":
                StrictJson.Members(payload, ["role", "hostVersion"], ["role", "hostVersion"], group);
                if (StrictJson.String(payload.GetProperty("role"), "role") is not ("general" or "agents" or "coordinators" or "ci-only" or "control-plane")
                    || StrictJson.String(payload.GetProperty("hostVersion"), "hostVersion") is not { Length: >= 1 and <= 64 } version
                    || !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '+' or '-'))
                { throw new InvalidDataException("invalid machine identity"); }
                break;
            case "load":
                string[] load = ["cpuPercent", "cores", "availableMemoryMiB", "totalMemoryMiB"];
                StrictJson.Members(payload, load, load, group);
                var available = payload.GetProperty("availableMemoryMiB");
                var total = payload.GetProperty("totalMemoryMiB");
                if (StrictJson.Integer(payload.GetProperty("cpuPercent"), "cpuPercent") is not (>= 0 and <= 100)
                    || StrictJson.Integer(payload.GetProperty("cores"), "cores") is not (>= 1 and <= 65535)
                    || !RosterRoleMetadata.IsCount(available) || !RosterRoleMetadata.IsCount(total) || available.GetInt64() > total.GetInt64())
                { throw new InvalidDataException("invalid machine load"); }
                break;
            case "connectivity":
                string[] connectivity = ["hostOnline", "relayOnline", "lastSeen"];
                StrictJson.Members(payload, connectivity, connectivity, group);
                StrictJson.Bool(payload.GetProperty("hostOnline"), "hostOnline");
                StrictJson.Bool(payload.GetProperty("relayOnline"), "relayOnline");
                RosterRoleMetadata.IsTime(o[1], out var observed);
                if (!RosterRoleMetadata.IsTime(payload.GetProperty("lastSeen"), out var seen) || seen > observed)
                { throw new InvalidDataException("invalid machine connectivity"); }
                break;
            default:
                string[] counts = ["working", "waiting", "idle", "ending", "complete"];
                StrictJson.Members(payload, counts, counts, group);
                foreach (var count in counts[..4])
                {
                    if (StrictJson.Integer(payload.GetProperty(count), count) is null) { throw new InvalidDataException("invalid machine count"); }
                }
                StrictJson.Bool(payload.GetProperty("complete"), "complete");
                break;
        }
    }
}
