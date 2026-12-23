namespace AgentBridge.Host.Mcp;

// #8966: how an MCP tool call failed, in the terms the CLI verb's exit codes distinguish.
public enum DoorOutcome { Arguments, RefusedBeforeSend, Refused, HostError, Unavailable, Failed, HostErrorBeforeSend }

// The exit code each tool's CLI verb gives today for the same failure, which MCP adds to the failure as exit_code. The CLI codes are
// the script-facing truth and do not change here. DoorParityTests requires a row for every tool with a CLI verb, except its shrink-only
// UnmappedOutcomes list.
public static class DoorOutcomes
{
    // sessions/get/usage (SessionCommands) and fleet roles (FleetRoleCatalog): 2 for bad arguments, 1 for anything the host refuses or cannot answer.
    // send exits 1 for every failure before sending (usage, credential, not sent); after sending, its outcomes are results.
    static readonly Dictionary<DoorOutcome, int> Send = new()
    {
        [DoorOutcome.Arguments] = 1, [DoorOutcome.RefusedBeforeSend] = 1, [DoorOutcome.Refused] = 1, [DoorOutcome.HostError] = 1, [DoorOutcome.Unavailable] = 1, [DoorOutcome.Failed] = 1, [DoorOutcome.HostErrorBeforeSend] = 1,
    };

    static readonly Dictionary<DoorOutcome, int> Session = new()
    {
        [DoorOutcome.Arguments] = 2, [DoorOutcome.RefusedBeforeSend] = 1, [DoorOutcome.Refused] = 1, [DoorOutcome.HostError] = 1, [DoorOutcome.Unavailable] = 1, [DoorOutcome.Failed] = 1, [DoorOutcome.HostErrorBeforeSend] = 1,
    };

    // fleet resume and launches watch (AgentDoorCommands): 2 arguments, 4 refused before sending, 5 the host's refusal, 6 transport.
    static readonly Dictionary<DoorOutcome, int> Door = new()
    {
        [DoorOutcome.Arguments] = 2, [DoorOutcome.RefusedBeforeSend] = 4, [DoorOutcome.Refused] = 5, [DoorOutcome.HostError] = 5, [DoorOutcome.Unavailable] = 6, [DoorOutcome.Failed] = 6, [DoorOutcome.HostErrorBeforeSend] = 4,
    };

    // fleet list, sessions find and fleet options (SessionsFindCommands.Report): 2 arguments, 5 any refusal, 6 anything else (a host
    // error without the refused: prefix too).
    static readonly Dictionary<DoorOutcome, int> Fleet = new()
    {
        [DoorOutcome.Arguments] = 2, [DoorOutcome.RefusedBeforeSend] = 5, [DoorOutcome.Refused] = 5, [DoorOutcome.HostError] = 6, [DoorOutcome.Unavailable] = 6, [DoorOutcome.Failed] = 6, [DoorOutcome.HostErrorBeforeSend] = 6,
    };

    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<DoorOutcome, int>> Codes = new Dictionary<string, IReadOnlyDictionary<DoorOutcome, int>>
    {
        ["list_agent_sessions"] = Session,
        ["read_agent_session"] = Session,
        ["read_agent_usage"] = Session,
        ["list_fleet_roles"] = Session,
        ["resume_agent_session"] = Door,
        ["wait_for_launch"] = Door,
        ["send_to_agent_session"] = Send,
        ["list_fleet_sessions"] = Fleet,
        ["find_fleet_session"] = Fleet,
        ["get_launch_options"] = Fleet,
    };

    public static int? Code(string tool, DoorOutcome outcome) => Codes.TryGetValue(tool, out var row) ? row[outcome] : null;

    // validated: the arguments passed; sent: the call has reached the host past this connection's own checks.
    public static DoorOutcome Of(Exception e, bool validated, bool sent) => !validated ? DoorOutcome.Arguments : e switch
    {
        // #9114: an operational host error before sending (agent.hello failed) is not a refusal: fleet verbs report it as 6.
        McpToolException { Kind: McpFailure.Refused, Operational: true } => sent ? DoorOutcome.HostError : DoorOutcome.HostErrorBeforeSend,
        McpToolException { Kind: McpFailure.Refused } => sent ? DoorOutcome.Refused : DoorOutcome.RefusedBeforeSend,
        McpToolException { Kind: McpFailure.Unavailable } => DoorOutcome.Unavailable,
        _ => DoorOutcome.Failed,
    };
}
