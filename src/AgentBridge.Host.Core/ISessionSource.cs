using System.Threading.Channels;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core;

// The live agent sessions on this machine, read-only. Every Session it hands out is
// already within the contract's field limits and SessionBudget.
public interface ISessionSource : IAsyncDisposable
{
    // Goes up by one for every change to any session (an upsert or a removal).
    long Revision { get; }

    // Raised once per coalesced upsert (at most one per session per CoalesceInterval,
    // carrying the latest state) and once per removal. Sessions are in list form, without
    // history. Raised on a background thread, in order.
    event EventHandler<SessionChange>? Changed;

    // All live sessions in list form (no history), most recently updated first.
    IReadOnlyList<Session> Snapshot();

    // Snapshot() and the Revision it was taken at, read together: no change can commit between them.
    // This default retries until Revision holds still across the snapshot; after a few tries it gives
    // revision 0, which claims nothing, so a caller skips no change on it.
    (long Revision, IReadOnlyList<Session> Sessions) RevisedSnapshot()
    {
        IReadOnlyList<Session> sessions = [];
        for (var i = 0; i < 4; i++)
        {
            var before = Revision;
            sessions = Snapshot();
            if (Revision == before) { return (before, sessions); }
        }
        return (0, sessions);
    }

    // One sessions.list page: { sessions, revision, next? }. Pass the previous page's
    // Next to continue; null for the first page.
    SessionList List(string? cursor = null);

    // session.get: the full session with its tool history, or null once it has gone.
    Session? Get(string id);

    // The question as discovered, before a presentation-only attempt overlay.
    Session? GetForDelivery(string id) => Get(id);

    // Stop safety reads the discovered state, not its presentation-only Ending override.
    Session? GetForStop(string id) => GetForDelivery(id);

    // One coherent, untrimmed stop-safety read, including process bindings and transcript
    // read success. Unsupported, incomplete or in-progress acquisition is unknown.
    SessionStopSafetySnapshot? CaptureStopSafety() => null;
    // A discovery pass whose transcript searches look again rather than trust a cached "none": a switch's health report
    // runs one first, so every pass it reads proves a transcript's absence by a search made since it began (Q35 R1 on #10559).
    // A source that caches no search has nothing to bypass: its pass is RefreshAsync's.
    Task SearchAfreshAsync(CancellationToken cancellationToken = default) => RefreshAsync(cancellationToken);
    // Changes for every discovery/tailing pass, even when presentation Revision does not.
    // Null while a pass is in progress or after one failed.
    long? StopSafetyGeneration => null;

    // The same session before SessionBudget.Fit, within the field limits only, or null once it
    // has gone. For a consumer that sends it on under limits of its own (the HA connector): Fit
    // trims the fields older clients ignore first, activity.own among them, so the budgeted form
    // can have lost the main agent's own reply while keeping a delegate's (#175). Never for a
    // channel to a client, which the budget is for.
    Session? GetUnbudgeted(string id) => GetForms(id)?.Unbudgeted;

    // Both forms of one session, taken together, so they are of the same moment: what Get
    // returns, and what GetUnbudgeted does. Null once it has gone.
    (Session Budgeted, Session Unbudgeted)? GetForms(string id) => Get(id) is { } s ? (s, s) : null;

    // A session whose form before the budget changed while nothing Get or the list returns did
    // (a field Fit trims): no Changed and no upsert, as no client would see anything new, but a
    // consumer of GetUnbudgeted has. Raised with the session's id.
    event EventHandler<string>? UnbudgetedChanged { add { } remove { } }

    // Held began, ended or changed (#7697): what can be resumed follows it, and no session change marks it.
    event Action? HeldChanged { add { } remove { } }

    // session.get { id, agent }: one of the session's sub-agents with its own response,
    // reasoning and tool history, within the session budget. Null when the session has gone
    // or has no sub-agent by that id, or from a source that lists none.
    Task<Subagent?> GetAgentAsync(string id, string agent, CancellationToken cancellationToken = default) => Task.FromResult<Subagent?>(null);

    // Whether HistoryAsync reads anything: the sessions.history capability.
    bool ServesHistory => false;

    // session.history (docs/protocol/v1-history.md): a page of the session's turns before the
    // cursor, newest of them last; HistoryResult.Gone once the session is not listed, StaleCursor
    // for a before it cannot continue from, and NotAvailable when it keeps no history of it.
    Task<HistoryResult> HistoryAsync(string id, string? before, int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult(HistoryResult.NotAvailable("this machine keeps no history"));

    // A page a headless session's keeper kept (#8316), read as HistoryAsync reads: HistoryResult.Gone
    // once the session is not listed, and off the caller's thread, which may be the relay's dispatcher.
    // Null when the keeper kept nothing, for HistoryAsync to read the session's own transcript.
    Task<HistoryResult?> KeptHistoryAsync(string id, Func<HistoryResult?> kept, CancellationToken cancellationToken = default) =>
        Task.Run(kept, cancellationToken);

    // Whether WithReplies says anything: the sessions.history.replies capability (#9100).
    bool ServesReplies => false;

    // The newest page with the session's recorded reply count and the turn of it that holds the newest reply.
    HistoryResult WithReplies(string id, HistoryResult page) => page;

    // Where a live session's files are, for a host that types into it and then reads what
    // the agent recorded: its transcript and, for Claude and Codex, agent-ha-bridge's hook
    // registration. Null once it has gone, or from a source that does not know.
    SessionFiles? Files(string id) => null;

    // sessions.subscribe: the result to send, then on Events one session.upsert per live
    // session, sessions.synced (with what holds discovery, if anything does), and every live
    // change after that, discovery.changed included, in order. Dispose the
    // subscription when the channel closes. A second sessions.subscribe on a channel
    // replaces the first: dispose the old subscription and call this again, which sends
    // the whole snapshot and sessions.synced afresh. The channel, not this, numbers
    // events with its own continuing seq.
    SessionSubscription Subscribe();

    // The same, resuming from a revision of this source the client's whole list is at: only the
    // sessions whose state changed since are upserted, and sessions.synced names every live one
    // (Live), with the result's Resumed set. A revision this source cannot resume from, or a source
    // that never resumes, gives the whole snapshot. Live upserts and removals carry the revision
    // every change up to which has been written to the subscription (SessionEvent.Revision).
    SessionSubscription Subscribe(long? since) => Subscribe();

    // One discovery and tailing pass, now. The CLI's `sessions` command and tests use it;
    // StartAsync runs it in a loop.
    Task RefreshAsync(CancellationToken cancellationToken = default);

    // Starts watching: a pass now, then on every file change and every PollInterval.
    Task StartAsync(CancellationToken cancellationToken = default);

    // Shows a session as ending (status Ending) while the host ends it, or no longer, if
    // ending it failed. A session that has gone is removed as usual; a source that cannot
    // show it does nothing.
    Task SetEndingAsync(string id, bool ending) => Task.CompletedTask;
    Task DisplayTitleChangedAsync(string id) => throw new NotSupportedException("display titles are not available");

    // Host-owned recovery state, conditional on the same auth failure. A new generation
    // takes ownership; callbacks from an older flow cannot overwrite it or clear attention.
    Task SetSignInRecoveryAsync(string id, DateTimeOffset errorAt, string generation, RecoveryState state, bool begin = false, CancellationToken cancellationToken = default) => Task.CompletedTask;

    // Why the last discovery pass could not account for everything, and for which agents, or
    // null when it could. While an agent is held, its sessions are not removed for being
    // missing, and nothing may be decided from a session of it being absent: no resume of it is
    // offered or started, and no worktree is reclaimed (§6.3 invariants 6 and 10).
    DiscoveryHeld? Held => null;

    // The process discovery bound a session to: its id, and its start time, which is what
    // tells it from a later process given the same id before the next discovery pass
    // notices. Null when the session has gone or the source cannot say.
    SessionProcess? ProcessOf(string id) => null;

    // #10751: an end by the record proved this session's process gone (gone: the process it was bound to, if any), so its row
    // leaves the list, and the fleet roster, now. False while it is bound to any other process: a pass found it running again. commit is
    // given the removal and runs it only if the caller's own evidence still holds; its answer is the result.
    Task<bool> ForgetGoneAsync(string id, SessionProcess? gone, Func<Action, bool> commit) => Task.FromResult(Get(id) is null && commit(() => { }));

    // Convert to headless: why a Copilot runtime other than console (grown with its relaunch wrapper or child) may hold session id, read
    // afresh from every lock and command line rather than from the one process discovery shows; null when none does. A source that cannot
    // say fails closed.
    string? OtherHolder(string id, ISet<SessionProcess> console) => "holders-unknown";
}

public sealed record SessionProcess(int Id, DateTimeOffset? StartedAt)
{
    // Reads of one process's start differ by a rounding; a restarted Linux host re-estimates it up to about a second off (#8927).
    // A pid reused by another process inside this window of the original's start is the residual risk ancestry auth accepts.
    public static readonly TimeSpan StartSlack = TimeSpan.FromSeconds(1);

    // Both starts must be DateTime ticks; a damaged journal's out-of-range value is never this process and must not overflow (#9654).
    public static bool SameStart(long startedTicks, long otherTicks) => startedTicks is >= 0 and <= MaxTicks && otherTicks is >= 0 and <= MaxTicks
        && Math.Abs(startedTicks - otherTicks) <= StartSlack.Ticks;

    const long MaxTicks = 3155378975999999999; // DateTime.MaxValue.Ticks

    // A stored incarnation (pid, start ticks) is this process: an equal pid and an equal start, or both starts known and within StartSlack.
    public bool Is(int? pid, long? startedTicks) => pid == Id && (startedTicks == StartedAt?.UtcTicks
        || StartedAt is { } started && startedTicks is { } ticks && SameStart(started.UtcTicks, ticks));
}

// LastEventAt: the transcript's last record of any kind, including model and hook records that show no activity.
// TranscriptDropped: part of the transcript was not applied: a record dropped or malformed, or skimmed or skipped by a bounded cold read
// (failed closed until #10563).
public sealed record SessionStopSafety(Session Session, SessionProcess? Process, bool TranscriptRead, bool TranscriptComplete,
    DateTimeOffset? LastEventAt = null)
{
    public bool TranscriptDropped { get; init; }
    public bool TranscriptMissing { get; init; }
    // How far the transcript was read (just past its last complete line); null when this pass did not read one.
    public long? TranscriptLength { get; init; }
}
public sealed record SessionStopSafetySnapshot(long Generation, DiscoveryHeld? Held, IReadOnlyList<SessionStopSafety> Sessions);

public enum SessionChangeKind { Upserted, Removed }

public sealed record SessionChange(SessionChangeKind Kind, string Id, Session? Session, long Revision);

public sealed record SessionFiles(AgentKind Agent, string? Transcript, string? Registration);

// One event for a subscriber, named as on the wire (Events.SessionUpsert and so on), with
// its data record: Session, SessionRemoved, SessionsSynced or DiscoveryChanged. Revision, on a
// live upsert or removal: every change up to it has been written to the subscription by now, so a
// client that has read this far may resume from it. Null where the source cannot say.
public sealed record SessionEvent(string Name, object Data, long? Revision = null);

public sealed class SessionSubscription : IDisposable
{
    readonly Action<SessionSubscription> _onDispose;
    // One reader (the feed), but not declared so: a single-reader channel cannot say how many events wait
    // in it, and a test that moves a fake clock waits for none to (WireBytesTests, #2343).
    internal readonly Channel<SessionEvent> Channel = System.Threading.Channels.Channel.CreateUnbounded<SessionEvent>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });

    internal SessionSubscription(SubscribeResult result, Action<SessionSubscription> onDispose)
    {
        Result = result;
        _onDispose = onDispose;
    }

    public SubscribeResult Result { get; }

    public ChannelReader<SessionEvent> Events => Channel.Reader;

    public void Dispose()
    {
        _onDispose(this);
        Channel.Writer.TryComplete();
    }
}
