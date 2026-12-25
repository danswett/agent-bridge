using AgentBridge.Host.Core;
using AgentBridge.Host.Reaping;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Supervision;

internal sealed class SessionHealthNativeEvidence(string profile, AgentCredentials? credentials)
{
    readonly Guid run = Guid.NewGuid();
    // Quiet working turns seen by the last accepted pass; the next pass must find the same process and transcript before marking.
    Dictionary<string, Stall> stalls = [];
    // Each pass gets its own revision, so a state change between passes is never held at the source's unchanged one.
    long revisions;
    // Covers the reaper's 15-minute safety pass when no session event nudges it sooner.
    static readonly TimeSpan Reconfirm = TimeSpan.FromMinutes(20);
    internal sealed record Stall(SessionProcess Process, DateTimeOffset? Answered, DateTimeOffset? Activity, DateTimeOffset? Event, DateTimeOffset At);

    public sealed class Pass
    {
        readonly SessionHealthNativeEvidence owner;
        readonly Dictionary<string, Stall> prior;
        readonly Dictionary<string, Stall> next = [];
        readonly Func<SessionStopSafety, DateTimeOffset, Dictionary<string, Stall>, Dictionary<string, Stall>, SessionReaperHealthFact> read;

        internal Pass(SessionHealthNativeEvidence owner, Dictionary<string, Stall> prior,
            Func<SessionStopSafety, DateTimeOffset, Dictionary<string, Stall>, Dictionary<string, Stall>, SessionReaperHealthFact> read)
            => (this.owner, this.prior, this.read) = (owner, prior, read);

        public SessionReaperHealthFact Read(SessionStopSafety row, DateTimeOffset at) => read(row, at, prior, next);

        // Only an accepted acquisition becomes the next pass's first observation.
        public void Commit() => Interlocked.CompareExchange(ref owner.stalls, next, prior);
    }

    public Pass Capture(SessionReaperSettings? config = null)
    {
        var live = credentials?.ObserveLiveLaunches();
        var revision = Interlocked.Increment(ref revisions);
        TimeSpan? quiet = config is { StalePolicy: true, UnresponsiveEvidence: true }
            ? TimeSpan.FromMinutes(config.UnresponsiveQuietMinutes) : null;
        return new(this, Volatile.Read(ref stalls), (row, at, prior, next) => Read(row, revision, at, live, quiet, prior, next));
    }

    SessionReaperHealthFact Read(SessionStopSafety row, long revision, DateTimeOffset at, IReadOnlySet<AgentCredential>? live,
        TimeSpan? quiet, Dictionary<string, Stall> prior, Dictionary<string, Stall> next)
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
        // No progress and no transcript record for the quiet period, seen twice on the same process: a notice, never a kill.
        DateTimeOffset? stalled = null;
        var exhausted = false;
        if (quiet is { } wait && session is { Status: SessionStatus.Working, AnsweredAt: { } answered, LastActivityAt: { } activity }
            && !question && !busy && error is null)
        {
            // Model and hook records advance only the native last-event time, and they are progress too.
            var last = answered > activity ? answered : activity;
            if (row.LastEventAt is { } evented && evented > last) last = evented;
            if (last >= process.StartedAt && at - last >= wait)
            {
                stalled = last;
                var seen = new Stall(process, answered, activity, row.LastEventAt, at);
                exhausted = prior.TryGetValue(session.Id, out var before) && before with { At = at } == seen
                    && at > before.At && at - before.At <= Reconfirm;
                next[session.Id] = seen;
            }
        }
        return new(identity, new(identity, run, revision, revision, at, at.AddMinutes(2))
        {
            Complete = true, Working = session.Status == SessionStatus.Working && !exhausted, BackgroundWork = busy,
            Question = question, Error = error, BoundedProbeExhausted = exhausted,
            Since = exhausted ? stalled
                : session.Attention?.Since is { } since && since > session.StatusSince ? since : session.StatusSince,
            VerifiedIdle = session.Status == SessionStatus.Idle && !question && !busy && session.Attention is null
                && session.StatusSince >= process.StartedAt,
        });
    }
}
