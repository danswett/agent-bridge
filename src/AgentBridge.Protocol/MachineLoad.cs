namespace AgentBridge.Protocol;

[UnknownAs(Unavailable)]
public enum MachineLoadState { Unavailable, Fresh, Partial, Stale }

[UnknownAs(Unavailable)]
public enum SessionLoadState { Unavailable, Fresh, Partial }

[UnknownAs(Other)]
public enum LoadAgentKind { Other, Agency, Direct, Copilot, Claude, Codex }

[UnknownAs(Other)]
public enum LoadHandleKind { Other, Handles, Fds }

// Numerical readings on authenticated channels (v1-machine-load.md). Unknown stays absent.
public sealed record MachineLoad
{
    MachineLoadState state;
    IReadOnlyList<SessionLoad> sessions = [];
    bool truncated;

    public DateTimeOffset? SampledAt { get; init; }
    public long? AgeMs { get; init; }
    public double? RunQueueAvg { get; init; }
    public MachineLoadState State { get => truncated && state == MachineLoadState.Fresh ? MachineLoadState.Partial : state; init => state = value; }
    public long? StaleAfterMs { get; init; }
    public MachineLoadCpu? Cpu { get; init; }
    public MachineLoadMemory? Memory { get; init; }
    public IReadOnlyList<SessionLoad> Sessions
    {
        get => sessions;
        init
        {
            truncated = value.Count > 200;
            sessions = truncated ? [.. value.OrderByDescending(s => s.WorkingSetBytes).Take(200)] : value;
        }
    }
    public UnattributedLoad? Unattributed { get; init; }
}

// What the local pipe's load.get answers (#2982): only what launch admission reads. No session list, nothing per session, no CPU or memory
// totals, no sample time. The owner's clearance for the full record (#1150) was for the relay channel and is not widened to local processes.
public sealed record MachineLoadFigures
{
    public MachineLoadState State { get; init; }
    public long? AgeMs { get; init; }
    public double? RunQueueAvg { get; init; }
    public long? StaleAfterMs { get; init; }
}
public sealed record MachineLoadCpu(double? Percent = null, int? Cores = null);
public sealed record MachineLoadMemory(long? TotalBytes = null, long? AvailableBytes = null,
    double? CommittedPercent = null, double? UsedPercent = null);
public sealed record UnattributedLoad(int? Processes = null, long? WorkingSetBytes = null);

public sealed record SessionLoad
{
    [Strict(Strictness.Identity)]
    public required string Session { get; init; }
    public LoadAgentKind Agent { get; init; }
    public int? Processes { get; init; }
    public double? CpuPercent { get; init; }
    public long? WorkingSetBytes { get; init; }
    public int? Handles { get; init; }
    public LoadHandleKind? HandleKind { get; init; }
    public SessionLoadState State { get; init; }
    // True when this host would take session.pause for the session (Pauses); absent when it would not.
    public bool? Pausable { get; init; }
}
