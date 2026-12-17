using AgentBridge.Protocol;

namespace AgentBridge.Host.Core;

// Host-only evidence; never a transcript/message payload or a wire extension.
public sealed record SessionFailure(Guid? Event, DateTimeOffset? At, AgentFailure Failure)
{
    public bool Identified => Event is { } id && id != Guid.Empty && At is not null;
}
