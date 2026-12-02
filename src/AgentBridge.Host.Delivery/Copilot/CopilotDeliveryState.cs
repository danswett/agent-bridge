using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Copilot;

public static class CopilotDeliveryState
{
    public static bool BackgroundWaitCandidate(Session session) =>
        session is { Agent: AgentKind.Copilot, Question: null, Status: SessionStatus.Idle or SessionStatus.Working } &&
        session.Activity.Background is { Agents: > 0 } or { Shells: > 0 };

    public static bool Ready(Session session, CopilotInputBoxState? screen) =>
        session.Agent == AgentKind.Copilot && session.Question is null && screen is not null &&
        (session.Status == SessionStatus.Idle && !screen.Working ||
            BackgroundWaitCandidate(session) && screen.BackgroundWait);
}
