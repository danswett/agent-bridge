using AgentBridge.Host.Core;
using AgentBridge.Host.Reaping;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Supervision;

internal sealed class SessionHealthNativeEvidence(string profile, AgentCredentials? credentials)
{
    readonly Guid run = Guid.NewGuid();

    public Func<SessionStopSafety, long, DateTimeOffset, SessionReaperHealthFact> Capture()
    {
        var live = credentials?.ObserveLiveLaunches();
        return (row, revision, at) => Read(row, revision, at, live);
    }

    SessionReaperHealthFact Read(SessionStopSafety row, long revision, DateTimeOffset at, IReadOnlySet<AgentCredential>? live)
    {
        var process = row.Process ?? new(0, null);
        var launch = live is null ? null : credentials?.ObserveLaunch(row.Session.Id, process, at, live);
        var identity = new SessionHealthIdentity(profile, run, row.Session.Id, launch ?? Guid.Empty, process);
        if (launch is null || !row.TranscriptRead || !row.TranscriptComplete
            || row.Session.Agent is not (AgentKind.Copilot or AgentKind.Claude or AgentKind.Codex))
            return new(identity, null);
        var session = row.Session;
        var question = session.Question is not null || session.WaitingOn is not null || session.Status == SessionStatus.Waiting;
        var busy = SessionReaperNativeEvidence.Busy(session);
        var error = session.Attention is { Kind: AttentionKind.Error, Failure: { } failure } attention
            && attention.Since >= process.StartedAt && attention.Since <= at ? failure : null;
        return new(identity, new(identity, run, revision, revision, at, at.AddMinutes(2))
        {
            Complete = true, Working = session.Status == SessionStatus.Working, BackgroundWork = busy,
            Question = question, Error = error,
            Since = session.Attention?.Since is { } since && since > session.StatusSince ? since : session.StatusSince,
            VerifiedIdle = session.Status == SessionStatus.Idle && !question && !busy && session.Attention is null
                && session.StatusSince >= process.StartedAt,
        });
    }
}
