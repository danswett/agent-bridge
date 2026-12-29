using AgentBridge.Host.Core;
using AgentBridge.Host.Supervision;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Reaping;

internal static class SessionReaperNativeEvidence
{
    public static async Task<SessionReaperEvidence> ReadAsync(string machine, ISessionSource source,
        TimeProvider clock, CancellationToken ct, SessionHealthNativeEvidence? health = null,
        SessionReaperSettings? config = null)
    {
        var began = clock.GetUtcNow();
        var readHealth = health?.Capture(config);
        await source.RefreshAsync(ct);
        var revision = source.Revision;
        var snapshot = source.CaptureStopSafety()
            ?? throw new InvalidDataException("native stop-safety snapshot unavailable");
        CheckDiscovery();
        var rows = new List<ReaperSession>();
        var facts = health is null ? null : new List<SessionReaperHealthFact>();
        foreach (var observed in snapshot.Sessions)
        {
            ct.ThrowIfCancellationRequested();
            var process = observed.Process;
            var current = observed.Session;
            var bound = process is { Id: > 0, StartedAt: { } started } && started.Offset == TimeSpan.Zero
                && started > DateTimeOffset.MinValue && started <= began;
            var known = bound && observed.TranscriptRead && observed.TranscriptComplete
                && current.Agent is AgentKind.Copilot or AgentKind.Claude or AgentKind.Codex;
            rows.Add(new(current.Id, current.Title ?? "", machine)
            {
                At = began, State = current.Status.ToString().ToLowerInvariant(),
                IdleSince = known && process?.StartedAt is { } start && current.StatusSince >= start ? current.StatusSince : null,
                // Retain the stop path's unaged work, not the roster's trimmed presentation.
                RunningTools = !known ? null : Busy(current) ? 1 : 0,
                AskingQuestion = !known ? null : current.Question is not null || current.WaitingOn is not null
                    || current.Status == SessionStatus.Waiting ? true : current.Attention is null ? false : null,
                Attention = current.Attention?.Kind.ToString().ToLowerInvariant(),
            });
            if (readHealth is not null) facts!.Add(readHealth.Read(observed, began));
        }
        CheckDiscovery();
        readHealth?.Commit();
        // Roles, custody, completion, git/PR, verdict and durable stop intents remain unproved.
        return new(new(machine, began, true, null, null, rows), null) { Health = facts };

        void CheckDiscovery()
        {
            ct.ThrowIfCancellationRequested();
            if (snapshot.Held is not null || source.Held is not null) { throw new InvalidDataException("native discovery held"); }
            if (source.Revision != revision || source.StopSafetyGeneration != snapshot.Generation)
                throw new InvalidDataException("native discovery changed");
        }
    }

    internal static bool Busy(Session session) =>
        session.Activity.CurrentTool is { Status: ToolStatus.Running }
        || session.BackgroundUnaged is not null || session.Activity.Background is not null
        || session.SubagentsMore is > 0
        || session.Subagents?.Any(agent => !agent.Finished || agent.Shells > 0
            || agent.CurrentTool is { Status: ToolStatus.Running }) == true;
}
