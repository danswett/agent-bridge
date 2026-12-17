namespace AgentBridge.Protocol;

[UnknownAs(Unknown)]
public enum AgentFailureCause
{
    Unknown, EmptyResponse, Auth, Quota, Context, HostWedge, Repeated, CrashLoop,
    NoProgress, Unconfirmed, Audit, Exhausted, Interrupted, Cancelled, Unavailable,
}

[UnknownAs(Critical)]
public enum AgentFailureDisposition { Critical, Transient }

public sealed record AgentFailure(AgentFailureCause Cause)
{
    // Classification is not permission to send; only this captured signature is admitted.
    public AgentFailureDisposition Disposition => Cause == AgentFailureCause.EmptyResponse
        ? AgentFailureDisposition.Transient : AgentFailureDisposition.Critical;
}

[UnknownAs(Stopped)]
public enum AutoRecoveryState { Stopped, Scheduled, Sending, AwaitingProgress, Recovered }

public sealed record AutoRecovery
{
    public required AutoRecoveryState State { get; init; }
    public required int Attempt { get; init; }
    public DateTimeOffset? NextAt { get; init; }
    public DateTimeOffset? LastAt { get; init; }
    public AgentFailureCause? StopCause { get; init; }
}
