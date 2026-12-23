namespace AgentBridge.Host.Supervision;

// Notice only: the supervisor may tell a stalled or backlogged session so through the host's own system notice, and nothing else.
// The notice key is the request, so the lane journal files one notice per request however often it is asked.
internal sealed class SupervisorNoticeBoundary(Func<string, string, string, SystemNotice> notify) : ISupervisorActionBoundary
{
    internal const string Text = "Supervisor (agent-bridge host): this session has made no progress after a bounded probe. "
        + "Continue your task, or tell your lead you are blocked. Nothing has been ended.";
    internal const string BacklogText = "Supervisor (agent-bridge host): messages to this session are backing up undelivered. "
        + "Finish or pause your turn so they can be read, or tell your lead you are blocked. Nothing has been ended.";

    public Task<SupervisorActionOutcome> ExecuteAsync(SupervisorActionIntent intent, CancellationToken ct)
    {
        var text = intent.Kind switch
        {
            SupervisorActionKind.NotifySession => Text, SupervisorActionKind.NotifyBacklog => BacklogText, _ => null,
        };
        if (text is null) return Task.FromResult(SupervisorActionOutcome.Refused);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(notify(intent.Target.Session, intent.Request.ToString("N"), text).Outcome
            is SystemNoticeOutcome.Filed or SystemNoticeOutcome.Known ? SupervisorActionOutcome.Requested : SupervisorActionOutcome.Refused);
    }
}