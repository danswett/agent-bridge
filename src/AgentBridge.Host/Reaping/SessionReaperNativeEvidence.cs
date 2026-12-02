using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Watch;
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
        var snapshot = source.CaptureStopSafety()
            ?? throw new InvalidDataException("native stop-safety snapshot unavailable");
        CheckDiscovery();
        var ending = source.Snapshot().Where(session => session.Status == SessionStatus.Ending)
            .Select(session => session.Id).ToHashSet(StringComparer.Ordinal);
        var rows = new List<ReaperSession>();
        var stale = new List<StaleSessionObservation>();
        foreach (var observed in snapshot.Sessions)
        {
            ct.ThrowIfCancellationRequested();
            var process = observed.Process;
            var current = observed.Session;
            var bound = process is { Id: > 0, StartedAt: { } started } && started.Offset == TimeSpan.Zero
                && started > DateTimeOffset.MinValue && started <= began;
            var known = bound && observed.TranscriptRead && observed.TranscriptComplete
                && current.Agent is AgentKind.Copilot or AgentKind.Claude or AgentKind.Codex;
            // Stop-safety retains the transcript form before the host's Ending presentation override.
            stale.Add(new(ending.Contains(current.Id) ? current with { Status = SessionStatus.Ending } : current,
                known ? process : null));
            rows.Add(new(current.Id, current.Title ?? "", machine)
            {
                At = began,
                IdleSince = current.StatusSince,
                State = current.Status.ToString().ToLowerInvariant(),
                // Retain the stop path's unaged work, not the roster's trimmed presentation.
                RunningTools = !known ? null : Busy(current) ? 1 : 0,
                AskingQuestion = !known ? null : current.Question is not null || current.WaitingOn is not null
                    || current.Status == SessionStatus.Waiting ? true : current.Attention is null ? false : null,
            });
        }
        CheckDiscovery();
        // Roles, custody, completion, git/PR, verdict and durable stop intents remain unproved.
        return new(new(machine, began, true, null, null, rows), null, stale, revision);

        void CheckDiscovery()
        {
            ct.ThrowIfCancellationRequested();
            if (snapshot.Held is not null || source.Held is not null || source.Revision != revision
                || source.StopSafetyGeneration != snapshot.Generation)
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
