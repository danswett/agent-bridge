using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

public static class AgentLaunchRequestCheck
{
    // Keep the raw fields: deserializing first would silently discard agentScope and extraArgs.
    // The caller supplies the selected launcher's configured extra arguments, not request data.
    public static string? Check(JsonElement request, IReadOnlyList<string> extraArgs, bool fleet = false)
    {
        if (request.ValueKind != JsonValueKind.Object) { return "The agent launch request must be an object."; }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in request.EnumerateObject())
        {
            if (!names.Add(field.Name)) { return "The agent launch request contains a duplicate field."; }
            switch (field.Name)
            {
                // Owner (Dec 15): an ungranted fleet launch reopens a stored session; the launch service refuses one that is live.
                case "resume": if (!fleet) { return "An agent launch cannot set resume; an ungranted fleet launch can."; } break;
                case "transfer": return "An agent launch cannot set transfer.";
                case "attachments": return "An agent launch cannot set attachments.";
                case "extraArgs": return "An agent launch cannot set extraArgs.";
                case "agentScope": return "An agent launch cannot set agentScope.";
                case "profile": if (!fleet) { return "An agent launch cannot set profile."; } break;
                case "headless": if (!fleet) { return "An agent launch cannot set headless; an ungranted fleet launch can."; } break;
                // Plan mode goes with a headless Codex launch (LaunchProtocol.Check, below, refuses it for anything else), so it is allowed
                // exactly where headless is. Left out of this list, every Plan-mode fleet or MCP launch was refused as an unsupported field.
                case "plan": if (!fleet) { return "An agent launch cannot set plan; an ungranted fleet launch can."; } break;
                case "request": case "agent": case "workspace": case "fleetName":
                case "model": case "effort": case "context": case "mcpProfiles":
                case "permissions": case "role": case "sessionRole": case "displayRole": case "prompt":
                case "claim": case "endWhenIdle": case "queueDeadline": case "followingDeadline":
                    break;
                default: return "The agent launch request contains an unsupported field.";
            }
        }
        if (!request.TryGetProperty("permissions", out var permissions)
            || permissions.ValueKind != JsonValueKind.String || permissions.GetString() != LaunchProtocol.Ask
                && !(fleet && permissions.GetString() == LaunchProtocol.AllowAll))
        {
            return "An agent launch requires explicit permissions 'ask'.";
        }
        if (extraArgs.Count != 0) { return "Agent launches cannot use configured extra arguments."; }
        try
        {
            var launch = request.Deserialize<LaunchRequest>(ProtocolJson.Options)!;
            return LaunchProtocol.Check(launch) ?? LaunchProtocol.CheckEndWhenIdle(launch);
        }
        catch (JsonException)
        {
            return "The agent launch request has an invalid field shape or a missing required field.";
        }
    }
}
