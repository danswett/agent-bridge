using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Reaping;

internal static class SessionReaperNativeEvidence
{
    public static async Task<SessionReaperEvidence> ReadAsync(string machine, ISessionSource source,
        TimeProvider clock, CancellationToken ct)
    {
        var began = clock.GetUtcNow();
        await source.RefreshAsync(ct);
        var revision = source.Revision;
        CheckDiscovery();
        var rows = new List<ReaperSession>();
        foreach (var listed in source.Snapshot())
        {
            ct.ThrowIfCancellationRequested();
            var process = source.ProcessOf(listed.Id);
            var current = source.GetForStop(listed.Id);
            if (current is null || current.Id != listed.Id)
                throw new InvalidDataException("native session identity unavailable");
            var bound = process is { Id: > 0, StartedAt: { } started } && started.Offset == TimeSpan.Zero
                && started > DateTimeOffset.MinValue && started <= began;
            var known = bound && current.Agent is AgentKind.Copilot or AgentKind.Claude or AgentKind.Codex;
            rows.Add(new(current.Id, current.Title ?? "", machine)
            {
                At = began, IdleSince = current.StatusSince, State = current.Status.ToString().ToLowerInvariant(),
                // Retain the stop path's unaged work, not the roster's trimmed presentation.
                RunningTools = !known ? null : Busy(current) ? 1 : 0,
                AskingQuestion = !known ? null : current.Question is not null || current.WaitingOn is not null
                    || current.Status == SessionStatus.Waiting ? true : current.Attention is null ? false : null,
            });
            if (source.ProcessOf(listed.Id) != process || source.GetForStop(listed.Id) != current)
                throw new InvalidDataException("native session changed during evidence read");
        }
        CheckDiscovery();
        // Roles, custody, completion, git/PR, verdict and durable stop intents remain unproved.
        return new(new(machine, began, true, null, null, rows), null);

        void CheckDiscovery()
        {
            ct.ThrowIfCancellationRequested();
            if (source.Held is not null || source.Revision != revision)
                throw new InvalidDataException("native discovery incomplete or changed");
        }
    }

    static bool Busy(Session session) =>
        session.Activity.CurrentTool is { Status: ToolStatus.Running }
        || session.BackgroundUnaged is not null || session.Activity.Background is not null
        || session.SubagentsMore is > 0
        || session.Subagents?.Any(agent => !agent.Finished || agent.Shells > 0
            || agent.CurrentTool is { Status: ToolStatus.Running }) == true;
}
