using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Host.Core.Discovery;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Core.Restore;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core;

// Discovers live Copilot, Claude and Codex sessions and keeps a contract Session for
// each, strictly read-only: it opens agent files for shared reading and never writes,
// locks, renames or deletes anything, and never lists agent-ha-bridge's hook spool.
public sealed class SessionSource : ISessionSource, IRestoreMarks
{
    static readonly TimeSpan TranscriptSearchCache = TimeSpan.FromSeconds(30);
    static readonly TimeSpan WakeDebounce = TimeSpan.FromMilliseconds(50);
    static readonly TimeSpan IdleRecovery = TimeSpan.FromSeconds(15);
    // #7705 (B9): settled discovery backs off from IdleRecovery to this; it bounds how late a session whose file event is lost is found.
    static readonly TimeSpan SettledCap = TimeSpan.FromMinutes(1);
    static readonly TimeSpan ActiveAfterEvent = TimeSpan.FromSeconds(30);

    readonly SessionSourceOptions _options;
    readonly AssistantMessageJournal? _assistantJournal;
    readonly string? _hostId;
    readonly IProcessInspector _processes;
    readonly TimeProvider _time;
    readonly SemaphoreSlim _pass = new(1, 1);
    readonly Lock _gate = new();
    readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    readonly List<SessionSubscription> _subscribers = [];
    readonly Channel<SessionChange> _changes = Channel.CreateUnbounded<SessionChange>(new UnboundedChannelOptions { SingleReader = true });
    readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    readonly Dictionary<string, (string? Path, bool Failed, DateTimeOffset At)> _transcriptSearch = new(StringComparer.Ordinal);
    // Under _pass: SearchAfreshAsync's pass, which trusts no cached "none".
    bool _searchAfresh;
    // Who holds each Codex thread lock, as the OS last said. Only touched under _pass.
    readonly Dictionary<string, CodexLockHolding> _codexLockHolders = new(StringComparer.OrdinalIgnoreCase);
    // Sessions the host is ending, and since when. Under _gate.
    readonly Dictionary<string, DateTimeOffset> _ending = new(StringComparer.Ordinal);
    readonly Dictionary<string, (DateTimeOffset ErrorAt, string Generation, RecoveryState State)> _recovery = new(StringComparer.Ordinal);
    // Sessions restored after a reboot or a crash (#780, RestoreRecorder), with their mark. Set before
    // the session registers, too: shown from its first upsert. Under _gate.
    readonly Dictionary<string, RestoreMarkState> _restoreMarks = new(StringComparer.Ordinal);
    // The mark each one replaced, kept as it was then, for a restore attempt that started nothing
    // (IRestoreMarks.Revert). Under _gate.
    readonly Dictionary<string, RestoreMarkState> _restoreMarksBefore = new(StringComparer.Ordinal);
    // Who drives each session (Session.Driver), shared with the Home Assistant connector; null for
    // a source that does not say.
    readonly SessionDrivers? _drivers;
    readonly Func<Session, bool>? _answerAttempted;
    readonly List<FileSystemWatcher> _watchers = [];
    readonly CancellationTokenSource _stop = new();
    readonly Task _dispatch;
    Task? _loop;
    long _revision;
    long _stopSafetyGeneration;
    bool _stopSafetyReady;
    volatile bool _discoverRequested;
    // Monotonic discovery and activity timestamps, under _gate.
    long? _lastDiscovery;
    TimeSpan _settledWait = IdleRecovery;
    long? _lastActivity;
    // Under _gate.
    DiscoveryHeld? _held;
    // Only on the pass, under _pass.
    readonly Unaccounted _unaccounted;
    // Codex registrations naming no process that no longer hold, by file and when it was written,
    // so each is said once (#437).
    readonly HashSet<(string Path, DateTimeOffset? Written)> _pidlessExcused = [];
    readonly HashSet<(string Path, DateTimeOffset? Written, int Pid)> _pidlessHeldSaid = [];
    // The process each such registration was bound to (BindToLaunches), by session id. Its hook goes on
    // writing the file with no process after the launch has stopped being followed, so the binding
    // is kept for as long as that process (pid and start) runs. Only on the pass, under _pass.
    readonly Dictionary<string, (int Pid, DateTimeOffset? Started)> _pidlessBound = new(StringComparer.Ordinal);
    // Why each launch still being followed has bound no registration, by launch and reason, so each is said once.
    readonly HashSet<(int Pid, DateTimeOffset? Started, string Reason)> _launchUnbound = [];

    // The Codex launches this host is still following, which a Codex registration that names no
    // process may be the session of (#3644). Null where nothing launches (a read-only command).
    public Func<IReadOnlyList<PendingCodexLaunch>>? PendingCodexLaunches { get; set; }
    public Func<IReadOnlyList<PendingCopilotLaunch>>? PendingCopilotLaunches { get; set; }
    // #9142: the Claude launches this host is still following, whose process (and its direct Claude children) holds nothing until
    // its session lists or the launch stops being followed.
    public Func<IReadOnlyList<PendingClaudeLaunch>>? PendingClaudeLaunches { get; set; }
    // #8665: the sessions headless keepers named, by the pid of the `copilot --acp` runtime running under each keeper. ACP session/load (a
    // resume) takes no lock and the runtime's command line names no session, so this is the only link from that runtime to its session.
    public Func<IReadOnlyList<AgentProcess>, IReadOnlyDictionary<int, string>>? HeadlessSessions { get; set; }
    public Func<string, QueueDeferral?>? QueueDeferral { get; set; }
    // The lane's stuck mailbox hold (session.mailboxStuck), read as it is on each commit, like QueueDeferral.
    public Func<string, MailboxStuck?>? MailboxStuck { get; set; }
    // The host's compaction cap (session.compactionCap, #10391), read as it is on each commit, like MailboxStuck.
    public Func<string, CompactionCap?>? CompactionCap { get; set; }
    public Func<string, (string? Text, DateTimeOffset At)?>? DisplayTitle { get; set; }
    // The host's fleet name for a session: its title while the agent itself names it nothing (a headless
    // session's ACP Copilot takes no --name), so it reads as its fleet name and not its first prompt.
    public Func<string, string?>? FleetTitle { get; set; }
    // Whether the inbox owns a session (headless). Its ACP prompt stays open while background agents work, so mail waits on
    // that turn: such a session reads Working from when its turn started, not idle as an interactive one (which can be typed to) does.
    public Func<string, bool>? Headless { get; set; }
    // A headless session's Error attention its keeper raised (keeper.attention): shown while the transcript names none of its own.
    public Func<string, Attention?>? KeeperAttention { get; set; }
    // N8 (#8288 row 8): whether a headless session's keeper reports the form with this tool call id open, and when that report came; null
    // when not known (no fresh report, an older keeper, or not headless), and then the event log's question stands. Only a report of it not
    // open that came after it was asked hides it (one before may not have seen it yet), and never an approval.
    public Func<string, string, (bool Open, DateTimeOffset At)?>? KeeperFormOpen { get; set; }
    // The most a Codex nothing accounts for keeps a registration naming no process held, from when
    // it was written: a backstop where what launched what cannot be read (macOS), so nothing
    // that only looks like a session holds discovery for good.
    public static readonly TimeSpan PidlessWriterLimit = TimeSpan.FromHours(1);
    string? _heldLogged;
    DateTimeOffset _heldLoggedAt;
    // Only on the pass: whether the first discovery pass has looked at StateFile (Restore), what it
    // read there (for that pass only), and what was last written to it.
    bool _restored;
    List<DiscoveredSession>? _remembered;
    // The shells an earlier run judged older than the stale limit, by session, as the state file says: handed to each session's
    // tracker when it is first made, so a restart does not start their watch again (#4571).
    Dictionary<string, List<KeyValuePair<string, DateTimeOffset>>>? _agedMemory;
    readonly HashSet<string> _omitted = new(StringComparer.Ordinal); // overflowed; saved with its guard, which holds even undated
    string? _saved;
    string? _saveProblem;

    // How often a hold that has not changed is said again in the log: it is a standing
    // condition, and a line written only when it began scrolls away long before anyone comes
    // looking for why nothing was resumed or reclaimed.
    static readonly TimeSpan HeldLogEvery = TimeSpan.FromMinutes(10);

    sealed class Entry(SessionTracker tracker)
    {
        public SessionTracker Tracker { get; } = tracker;
        public Session ListForm = null!;
        public Session GetForm = null!;
        public Session GuardForm = null!;
        // GetForm before SessionBudget.Fit (GetUnbudgeted), and its JSON when Fit changed it.
        public Session Unbudgeted = null!;
        public string? UnbudgetedJson;
        // What the transcript says, before the ending override; what SetEndingAsync shows
        // again when a stop fails.
        public Session Full = null!;
        public bool TranscriptRead;
        public bool TranscriptComplete;
        public bool TranscriptDropped;
        public bool TranscriptMissing;
        public long? TranscriptLength;
        public long? TranscriptConsumed;
        public byte[]? TranscriptAnchor;
        public DateTimeOffset? LastEventAt;
        // When the ending override last changed, which a client sees, so UpdatedAt never
        // goes back behind it.
        public DateTimeOffset? Touched;
        public string Json = "";
        public DateTimeOffset? LastEmit;
        public ITimer? Timer;
        // What hears its process end (WatchExit), and for which process it was asked; null when unheard.
        public IDisposable? ExitWatch;
        public (int Pid, DateTimeOffset? Started)? Watched;
        public bool Dirty;
        // The revision of the commit that made ListForm what it is, and of the first commit not yet
        // emitted (null when none waits): what a resumed subscription and its watermark go by.
        public long Committed;
        public long? Pending;
        // What the last commit was made from: Commit made again from the same is the same.
        public Session? CommittedFull;
        public QueueDeferral? CommittedDeferral;
        public MailboxStuck? CommittedStuck;
        public CompactionCap? CommittedCap;
        public (string? Text, DateTimeOffset At)? CommittedTitle;
        public string? CommittedFleetTitle;
        public bool CommittedHeldOpen;
        public Attention? CommittedKeeperAttention;
        public bool CommittedFormClosed;
        // #10017 review: the form first reported closed, and when; a session idle once it closed is idle from then, however often it is reported.
        public (string Form, DateTimeOffset At)? FormClosedSince;
        public (DateTimeOffset? Touched, DateTimeOffset? Ending, DriverKind? Driver, string? Principal, bool AgentsPrompt, string? AgentLabel, SessionRestored? Restored, DateTimeOffset? Boundary, bool Prompted, SessionStatus Turn, bool PhoneSignIn, bool Attempted) CommittedWith;
        // The turns whose prompt the host showed as an agent's (#489), newest last, as many as
        // history serves: the transcript does not mark them, and history shows them as live did.
        // Under the gate.
        public readonly Dictionary<string, string?> AgentTurns = new(StringComparer.Ordinal);
        public readonly Queue<string> AgentTurnOrder = new();

        public void AgentTurn(string turn, string? label)
        {
            if (!AgentTurns.TryAdd(turn, label)) { return; }
            AgentTurnOrder.Enqueue(turn);
            if (AgentTurnOrder.Count > HistoryLimits.Kept) { AgentTurns.Remove(AgentTurnOrder.Dequeue()); }
        }
    }

    public SessionSource(SessionSourceOptions options, IProcessInspector? processes = null, TimeProvider? time = null, SessionDrivers? drivers = null,
        Func<Session, bool>? answerAttempted = null, string? hostId = null)
    {
        _options = options;
        if (options.AssistantMessageJournalFile is { } journal) { _assistantJournal = new(journal, Log, time); }
        _hostId = hostId;
        _processes = processes ?? new SystemProcessInspector();
        _time = time ?? TimeProvider.System;
        _unaccounted = new Unaccounted(_time, Log);
        _drivers = drivers;
        _answerAttempted = answerAttempted;
        if (_drivers is not null)
        {
            _drivers.SourceObserves = true;
            _drivers.Changed += OnDriverChanged;
        }
        _dispatch = Task.Run(DispatchAsync);
    }

    void Log(string message) => _options.Log?.Invoke(message);

    public DiscoveryHeld? Held { get { lock (_gate) { return _held; } } }
    // When the current hold began, whatever its reasons since; null while none is held (the roster's discoveryHeld).
    public DateTimeOffset? HeldSince { get { lock (_gate) { return _heldSince; } } }
    DateTimeOffset? _heldSince;

    // The current user's sessions on the real machine, with default roots.
    public static SessionSource ForCurrentUser() => new(SessionSourceOptions.ForCurrentUser());

    public long Revision { get { lock (_gate) { return _revision; } } }

    public event EventHandler<SessionChange>? Changed;

    public IReadOnlyList<Session> Snapshot()
    {
        lock (_gate) { return [.. Sorted().Select(e => e.ListForm)]; }
    }

    // Each session (committed and unbudgeted, so no budget drops a working sub-agent) with whether its transcript has been read cleanly:
    // the whole transcript, read in the same committed pass of a settled
    // stop-safety generation, with no line the parser could not use (TranscriptConsumed is null for those), and still ending where that pass
    // stopped (a trailing unfinished line, such as a turn starting, is unread). The file is checked outside the lock.
    public IReadOnlyList<(Session Session, bool Read)> ReadSnapshot()
    {
        List<(Session Session, long? Consumed, string? Path, byte[]? Anchor)> taken;
        lock (_gate)
        {
            var settled = _stopSafetyReady && _stopSafetyGeneration % 2 == 0;
            taken = [.. Sorted().Select(e => (e.Full, settled && e.TranscriptRead && e.TranscriptComplete ? e.TranscriptConsumed : null,
                e.Tracker.Discovered.TranscriptPath, e.TranscriptAnchor))];
        }
        return [.. taken.Select(t => (t.Session, t.Consumed is { } c && EndsAt(t.Path, c, t.Anchor)))];
    }

    static bool EndsAt(string? path, long consumed, byte[]? anchor)
    {
        if (path is null) { return false; }
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length != consumed) { return false; }
            if (anchor is not { Length: > 0 }) { return true; }
            if (consumed < anchor.Length) { return false; }
            file.Position = consumed - anchor.Length;
            var tail = new byte[anchor.Length];
            file.ReadExactly(tail);
            return tail.AsSpan().SequenceEqual(anchor);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    public (long Revision, IReadOnlyList<Session> Sessions) RevisedSnapshot()
    {
        lock (_gate) { return (_revision, [.. Sorted().Select(e => e.ListForm)]); }
    }

    public SessionList List(string? cursor = null)
    {
        var start = 0;
        if (cursor is not null && (!int.TryParse(cursor, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out start) || start < 0))
        {
            throw new ArgumentException("Unknown cursor.", nameof(cursor));
        }
        List<Session> sessions;
        long revision;
        DiscoveryHeld? held;
        lock (_gate)
        {
            sessions = [.. Sorted().Select(e => e.ListForm)];
            revision = _revision;
            held = _held;
        }
        if (start >= sessions.Count) { return new SessionList([], revision, null, held); }
        var page = Paging.Pages(sessions.Skip(start)).First();
        var next = start + page.Count < sessions.Count ? (start + page.Count).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        return new SessionList(page, revision, next, held);
    }

    public Session? Get(string id)
    {
        lock (_gate) { return _entries.TryGetValue(id, out var e) ? e.GetForm : null; }
    }

    public Session? GetForDelivery(string id)
    {
        lock (_gate) { return _entries.TryGetValue(id, out var e) ? e.GuardForm : null; }
    }

    public Session? GetForStop(string id)
    {
        Session? full;
        lock (_gate) { full = _entries.TryGetValue(id, out var e) ? e.Full : null; }
        // Read the lane live, outside the source lock; clearing it must fence recovery immediately.
        return full is null ? null : full with { QueueDeferral = QueueDeferral?.Invoke(id) };
    }

    public long? StopSafetyGeneration
    {
        get { lock (_gate) { return _stopSafetyReady && _stopSafetyGeneration % 2 == 0 ? _stopSafetyGeneration : null; } }
    }

    public SessionStopSafetySnapshot? CaptureStopSafety()
    {
        lock (_gate)
        {
            if (!_stopSafetyReady || _stopSafetyGeneration % 2 != 0) { return null; }
            return new(_stopSafetyGeneration, _held, [.. Sorted().Select(e =>
                new SessionStopSafety(e.Full, e.Tracker.Discovered is { ProcessId: { } pid } d
                    ? new SessionProcess(pid, d.ProcessStartedAt) : null, e.TranscriptRead, e.TranscriptComplete, e.LastEventAt) { TranscriptDropped = e.TranscriptDropped, TranscriptMissing = e.TranscriptMissing, TranscriptLength = e.TranscriptLength })]);
        }
    }

    public void AnswerAttemptsChanged() => Wake(activity: true);

    void Wake(bool activity)
    {
        // Record activity before coalescing: a queued reschedule must not hide a data wake.
        if (activity) { lock (_gate) { _lastActivity = _time.GetTimestamp(); } }
        _wake.Writer.TryWrite(activity);
    }

    public Session? GetUnbudgeted(string id)
    {
        lock (_gate) { return _entries.TryGetValue(id, out var e) ? e.Unbudgeted : null; }
    }

    public (Session Budgeted, Session Unbudgeted)? GetForms(string id)
    {
        lock (_gate) { return _entries.TryGetValue(id, out var e) ? (e.GetForm, e.Unbudgeted) : null; }
    }

    public event EventHandler<string>? UnbudgetedChanged;
    // A member only the fleet roster publishes moved with nothing a client sees (lastActivityAt, a person's NamedTitle): no upsert
    // and no revision, so the roster's publisher is told here, or it waits for its heartbeat.
    public event Action? RosterOnlyChanged;

    // Tests: how many times a session was fitted and serialised (Commit), and built (its tracker).
    internal int Commits { get; private set; }

    internal int Builds
    {
        get { lock (_gate) { return _entries.Values.Sum(e => e.Tracker.Builds); } }
    }

    // Read between passes, as a pass is what changes a tracker's state.
    public async Task<Subagent?> GetAgentAsync(string id, string agent, CancellationToken cancellationToken = default)
    {
        await _pass.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Entry? entry;
            lock (_gate) { entry = _entries.GetValueOrDefault(id); }
            return entry?.Tracker.Agent(agent);
        }
        finally { _pass.Release(); }
    }

    public SessionProcess? ProcessOf(string id)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(id, out var e) && e.Tracker.Discovered is { ProcessId: { } pid } d ? new SessionProcess(pid, d.ProcessStartedAt) : null;
        }
    }

    // Under _pass, so a pass that read the row before cannot commit it again after. #10752 review: a fresh discovery pass runs first, so a
    // console resume since the caller's check binds its new process now (and refuses), and commit decides from the launch records while
    // they cannot change, running the removal it is given only if they still prove the session gone.
    public async Task<bool> ForgetGoneAsync(string id, SessionProcess? gone, Func<Action, bool> commit)
    {
        await _pass.WaitAsync().ConfigureAwait(false);
        try
        {
            try { Pass(discover: true); }
            catch (Exception e) when (e is not OutOfMemoryException) { return false; }
            lock (_gate)
            {
                // A pass that held or failed leaves discovery incomplete; only whole discovery proves a row gone.
                if (_held is not null || !_stopSafetyReady) { return false; }
                if (_entries.TryGetValue(id, out var e) && e.Tracker.Discovered is var d
                    && (d.ProcessId != gone?.Id || d.ProcessStartedAt != gone?.StartedAt)) { return false; }
            }
            return commit(() => Remove(id));
        }
        finally { _pass.Release(); }
    }

    public string? OtherHolder(string id, ISet<SessionProcess> console) =>
        CopilotDiscovery.OtherHolder(_options.CopilotHome, id, _processes.Observe(AgentKind.Copilot), console);

    public SessionFiles? Files(string id)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var e)) { return null; }
            var d = e.Tracker.Discovered;
            return new SessionFiles(d.Agent, d.TranscriptPath, d.Registration?.Path);
        }
    }

    // Q8's read of #8458 (P1-1): the session together with how far the same committed pass parsed its transcript
    // (KeeperTurnWatch.Current), taken under the stop-safety fence so both come from one pass. Null while a pass is running, or when that
    // pass did not read the whole transcript successfully. The session is the committed, unbudgeted one (#8458 HsmcQ): the listed form's budget
    // can drop running sub-agents.
    public (Session Session, long Consumed, string? Transcript, byte[]? Anchor)? TurnReading(string id)
    {
        lock (_gate)
        {
            if (!_stopSafetyReady || _stopSafetyGeneration % 2 != 0 || !_entries.TryGetValue(id, out var e)) { return null; }
            if (!e.TranscriptRead || !e.TranscriptComplete || e.TranscriptConsumed is not { } consumed) { return null; }
            return (e.Full, consumed, e.Tracker.Discovered.TranscriptPath, e.TranscriptAnchor);
        }
    }

    public bool ServesHistory => true;

    // Reads of history at once: each is bounded (HistoryBudgets), and a client asks for the next
    // page only as its reader scrolls, so more than this waiting is a client asking too much.
    readonly SemaphoreSlim _historyReads = new(2, 2);
    readonly object _historyStart = new();
    Conversation.HistoryReader? _history;

    // Made once, by one caller: two first requests at once each loading the key could have one
    // fall back to a key for this run only, and its cursors go stale at the next restart.
    Conversation.HistoryReader HistoryReader()
    {
        lock (_historyStart)
        {
            return _history ??= new Conversation.HistoryReader(_options.HistoryBudgets with { MaxLineBytes = _options.MaxLineBytes }, Conversation.HistoryKey.Load(_options.HistoryKeyFile, Log));
        }
    }

    // Off the pass and its lock: it reads only the transcript, which the agent keeps writing, and
    // the main agent's delegates as of the session's last update.
    public async Task<HistoryResult> HistoryAsync(string id, string? before, int limit, CancellationToken cancellationToken = default)
    {
        AgentKind agent;
        string? transcript;
        Conversation.HistorySeed seed;
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var e)) { return HistoryResult.Gone; }
            agent = e.Tracker.Discovered.Agent;
            transcript = e.Tracker.Discovered.TranscriptPath;
            seed = e.Tracker.MainDelegates with { AgentTurns = new Dictionary<string, string?>(e.AgentTurns, StringComparer.Ordinal) };
        }
        var reader = HistoryReader();
        await _historyReads.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(() => reader.Read(id, agent, transcript, before, limit, seed, _options.CopilotRemoteApproval, cancellationToken), cancellationToken).ConfigureAwait(false); }
        finally { _historyReads.Release(); }
    }

    // Through the same membership check and the same two-read gate as HistoryAsync (#8316 review).
    public async Task<HistoryResult?> KeptHistoryAsync(string id, Func<HistoryResult?> kept, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_entries.ContainsKey(id)) { return HistoryResult.Gone; }
        }
        await _historyReads.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(kept, cancellationToken).ConfigureAwait(false); }
        finally { _historyReads.Release(); }
    }

    public bool ServesReplies => _assistantJournal is not null;

    // The newest page is told how many replies with words the session holds and which record is the newest's,
    // once the host has read the transcript whole; the turn here holding a part of it, if any (#9100).
    public HistoryResult WithReplies(string id, HistoryResult page)
    {
        if (_assistantJournal?.Latest(id) is not { } mark || page.Turns is not { } turns) { return page; }
        string? found = null;
        if (mark.Line is { } line)
        {
            var parts = line + ".";
            found = turns.LastOrDefault(t => t.Parts.Any(p => p.Kind == HistoryPartKind.Response && p.Id.StartsWith(parts, StringComparison.Ordinal)))?.Id;
        }
        return page with { ReplyCount = mark.Count, LastReply = mark.Line, LastReplyTurn = found };
    }

    public SessionSubscription Subscribe() => Subscribe(null);

    // A run's revisions only go up and every live session is in memory, so resuming needs no
    // history: a session whose ListForm changed since has a later Committed, and one that ended is
    // missing from Live.
    public SessionSubscription Subscribe(long? since)
    {
        lock (_gate)
        {
            var sorted = Sorted();
            List<string>? live = null;
            if (since is { } from && from >= 0 && from <= _revision)
            {
                live = [.. sorted.Select(e => e.ListForm.Id)];
                if (ProtocolJson.ByteCount(live) > SessionsSynced.MaxLiveBytes) { live = null; }
            }
            var sent = live is null ? sorted : [.. sorted.Where(e => e.Committed > since)];
            var subscription = new SessionSubscription(new SubscribeResult(_revision, sent.Count, live is null ? null : true), Unsubscribe);
            foreach (var e in sent) { subscription.Channel.Writer.TryWrite(new SessionEvent(Events.SessionUpsert, e.ListForm)); }
            subscription.Channel.Writer.TryWrite(new SessionEvent(Events.SessionsSynced, new SessionsSynced(_revision, _held, live)));
            _subscribers.Add(subscription);
            return subscription;
        }
    }

    // Under _gate. Every change up to this revision has been written to every subscription: the
    // host's revision, less while a session's change waits out CoalesceInterval. Taking the plain
    // revision, a client that resumed from it after a drop would never be sent the change still
    // waiting then, of another session than the one whose upsert carried it.
    long Watermark()
    {
        var mark = _revision;
        foreach (var e in _entries.Values)
        {
            if (e.Pending is { } p && p - 1 < mark) { mark = p - 1; }
        }
        return mark;
    }

    void Unsubscribe(SessionSubscription subscription)
    {
        lock (_gate) { _subscribers.Remove(subscription); }
    }

    List<Entry> Sorted() =>
        [.. _entries.Values.OrderByDescending(e => e.ListForm.UpdatedAt).ThenBy(e => e.ListForm.Id, StringComparer.Ordinal)];

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _pass.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var before = DiscoveryDelay();
            // #7705 E1: an explicit refresh is a wake, so the settled wait starts again at 15 s.
            lock (_gate) { _settledWait = IdleRecovery; }
            Pass(discover: true);
            if (_loop is not null && DiscoveryDelay() < before) { Wake(activity: false); }
        }
        finally { _pass.Release(); }
    }

    public async Task SearchAfreshAsync(CancellationToken cancellationToken = default)
    {
        await _pass.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _searchAfresh = true;
            Pass(discover: true);
        }
        finally
        {
            _searchAfresh = false;
            _pass.Release();
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_loop is not null) { return; }
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        if (_options.UseFileSystemWatcher) { StartWatchers(); }
        _loop = Task.Run(() => LoopAsync(_stop.Token), CancellationToken.None);
    }

    async Task LoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var woke = false;
            using (var timeout = new CancellationTokenSource(DiscoveryDelay(), _time))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token))
            {
                try
                {
                    woke = await _wake.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                catch (OperationCanceledException) { return; }
            }
            try
            {
                // A burst of writes arrives as many notifications; one pass covers them.
                if (woke) { await Task.Delay(WakeDebounce, _time, token).ConfigureAwait(false); }
                // Discovery lists processes, which costs more than tailing: a file change
                // only re-reads the transcripts unless it was a lock or registration.
                await _pass.WaitAsync(token).ConfigureAwait(false);
                try { Pass(DiscoveryDue(woke)); }
                finally { _pass.Release(); }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // A bug in one pass must not end watching for good; the next pass retries.
            }
        }
    }

    TimeSpan DiscoveryDelay()
    {
        lock (_gate) { return DiscoveryDelay(_time.GetTimestamp()); }
    }

    // Under _gate. File wakes never postpone reconciliation, even when events keep arriving.
    TimeSpan DiscoveryDelay(long now)
    {
        if (_lastDiscovery is not { } last) { return TimeSpan.Zero; }
        var active = Active(now);
        if (active) { _settledWait = IdleRecovery; }
        var remaining = (active ? _options.PollInterval : _settledWait) - _time.GetElapsedTime(last, now);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    // Under _gate. A hold, a session not settled (SL's ending rows among them), or a file event within ActiveAfterEvent.
    bool Active(long now) => _held is not null || _entries.Values.Any(e => !Settled(e)) ||
        (_lastActivity is { } activity && _time.GetElapsedTime(activity, now) < ActiveAfterEvent);

    // Under _gate. A session nothing changes without a file event or its process's exit, both of
    // which wake the loop: one working (Not responding comes from the clock) or with background
    // work (a shell ages out), or one whose files or exit go unheard, is polled as before.
    bool Settled(Entry e) =>
        _watchers.Count > 0 && e.ExitWatch is not null && !_ending.ContainsKey(e.ListForm.Id) && !_recovery.ContainsKey(e.ListForm.Id) &&
        e.ListForm is { Status: SessionStatus.Idle or SessionStatus.Waiting, Activity.Background: null };

    // On the pass, after discovery: each session's process watched for its exit, once per process.
    void WatchExits()
    {
        if (_options.WatchExit is not { } watch) { return; }
        List<(Entry Entry, int Pid, DateTimeOffset? Started)> wanted;
        lock (_gate)
        {
            wanted = [.. _entries.Values
                .Where(e => e.Tracker.Discovered is { ProcessId: { } pid } d && e.Watched != (pid, d.ProcessStartedAt))
                .Select(e => (e, e.Tracker.Discovered.ProcessId!.Value, e.Tracker.Discovered.ProcessStartedAt))];
        }
        foreach (var (entry, pid, started) in wanted)
        {
            IDisposable? handle = null;
            try { handle = watch(pid, started, OnProcessExit); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            IDisposable? old;
            lock (_gate)
            {
                // Removed, or the source disposed, while it was asked: nothing keeps it.
                if (_stop.IsCancellationRequested || !_entries.TryGetValue(entry.ListForm.Id, out var current) || current != entry) { old = handle; }
                else
                {
                    old = entry.ExitWatch;
                    (entry.ExitWatch, entry.Watched) = (handle, (pid, started));
                }
            }
            old?.Dispose();
        }
    }

    void OnProcessExit()
    {
        _discoverRequested = true;
        Wake(activity: false);
    }

    internal bool DiscoveryDue(bool woke)
    {
        lock (_gate)
        {
            var now = _time.GetTimestamp();
            if (woke) { _lastActivity = now; }
            var requested = _discoverRequested;
            var due = requested || DiscoveryDelay(now) == TimeSpan.Zero;
            _discoverRequested = false;
            // #7705: a settled pass nothing asked for doubles the next settled wait, up to SettledCap; any wake starts it again.
            if (woke || requested) { _settledWait = IdleRecovery; }
            else if (due && !Active(now)) { _settledWait = _settledWait * 2 < SettledCap ? _settledWait * 2 : SettledCap; }
            if (due) { _lastDiscovery = now; }
            return due;
        }
    }

    void Pass(bool discover)
    {
        // Tracker.Update mutates discovery before it commits the session, outside _gate.
        // Fence the entire pass, including changes to rows already acquired by a reader.
        lock (_gate) { _stopSafetyGeneration++; _stopSafetyReady = false; }
        try
        {
            PassCore(discover);
            lock (_gate) { _stopSafetyReady = true; }
        }
        finally { lock (_gate) { _stopSafetyGeneration++; } }
    }

    void PassCore(bool discover)
    {
        List<DiscoveredSession> found;
        var release = false;
        DiscoveryHeld? held = null;
        var replaced = new HashSet<string>(StringComparer.Ordinal);
        if (discover)
        {
            lock (_gate) { _lastDiscovery = _time.GetTimestamp(); }
            // Host-bound sources keep these process guards across passes, but never restore rows.
            if (!_restored && _options.StateFile is { } state) { _remembered = Load(state); }
            var observed = Discover();
            if (_hostId is not null)
            {
                _remembered?.RemoveAll(s => !observed.Any(o => o.Agent == s.Agent && (!o.Observed.Listed ||
                    o.Observed.Processes.Concat(o.Observed.Unidentified).Any(p => s.ProcessId is { } pid &&
                        SameProcess(new AgentProcess(pid, s.ProcessStartedAt, null), p)))));
                _omitted.IntersectWith(_remembered?.Select(s => s.Id) ?? []);
            }
            found = [.. observed.SelectMany(o => o.Sessions)];
            var live = found.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
            var holding = observed.Where(o => o.Holds.Count > 0).Select(o => o.Agent).ToHashSet();
            if (!_restored)
            {
                _restored = true;
                found.AddRange(Restore(observed, found));
                if (_hostId is null) { _remembered = null; }
            }
            List<string> gone;
            bool Ended(Entry e) => observed.Any(o => o.Agent == e.Tracker.Discovered.Agent &&
                o.Ended is { } ended && ended.TryGetValue(e.ListForm.Id, out var r) && !Successor(e.Tracker.Discovered, r));
            lock (_gate)
            {
                // An agent whose pass was incomplete keeps every session it had: one it could
                // not see this time is not one that has ended. Positive ended evidence wins.
                foreach (var e in _entries.Values.Where(e => !live.Contains(e.ListForm.Id) && holding.Contains(e.Tracker.Discovered.Agent) && !Ended(e)))
                {
                    found.Add(e.Tracker.Discovered);
                }
                gone = [.. _entries.Keys.Where(id => Ended(_entries[id]) || (!live.Contains(id) && !holding.Contains(_entries[id].Tracker.Discovered.Agent)))];
                // An ended generation with a proven successor keeps its row until the successor's commit: removed
                // first, a reader saw it neither listed nor held, and a resume started a second CLI on its transcript.
                replaced.UnionWith(gone.Where(live.Contains));
                gone.RemoveAll(replaced.Contains);
                var admitted = new List<DiscoveredSession>();
                foreach (var candidate in found.DistinctBy(f => f.Id))
                {
                    admitted.Add(candidate);
                }
                found = admitted;
            }
            held = HeldBy(observed);
            // A hold that begins is said at once. One that ends, or lets an agent go, waits until
            // the sessions this pass found are listed: a session the hold kept unseen (its
            // registration unreadable until now) is otherwise neither listed nor held for a
            // moment, and a resume of it in that moment starts a second CLI on its transcript.
            // Both at once (Copilot clears as Codex is held) says the new one now, with the old
            // agents kept until then.
            release = Releases(held);
            if (!release) { SetHeld(held); }
            else if (held is not null) { SetHeld(Widened(held)); }
            foreach (var id in gone) { Remove(id); }
            foreach (var id in replaced) { Remove(id, keepRow: true); }
        }
        else
        {
            lock (_gate) { found = [.. _entries.Values.Select(e => e.Tracker.Discovered)]; }
        }

        var unread = new List<AgentKind>();
        foreach (var discovered in found.DistinctBy(f => f.Id))
        {
            Entry? entry;
            lock (_gate) { entry = replaced.Contains(discovered.Id) ? null : _entries.GetValueOrDefault(discovered.Id); }
            var tracker = entry?.Tracker ?? NewTracker(discovered);
            // What a pass read is this pass's alone: one whose read fails keeps none of the last pass's (Copilot on #7279).
            if (entry is not null) { (entry.TranscriptRead, entry.TranscriptMissing, entry.TranscriptDropped, entry.TranscriptLength) = (false, false, false, null); }
            // A restored session's boundary, before the transcript is read: what the interrupted run
            // left asking is set aside before the status and its times are worked out (#780).
            lock (_gate)
            {
                var restoreMark = _restoreMarks.GetValueOrDefault(discovered.Id);
                tracker.SetQuestionsFrom(restoreMark?.Given.At, restoreMark?.Known);
            }
            Session full;
            try
            {
                _options.BeforeTrackerUpdate?.Invoke(discovered.Id);
                full = tracker.Update(discovered);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
            {
                // One unreadable session must not stall every other; it is tried again
                // next pass. One found live but never listed holds its agent meanwhile: it is
                // running, and must not be offered for resume.
                if (discover && entry is null) { unread.Add(discovered.Agent); }
                continue;
            }
            // What it set aside, for the recorder to keep with the boundary (IRestoreMarks.Interrupted).
            lock (_gate)
            {
                if (_restoreMarks.TryGetValue(discovered.Id, out var read) && tracker.QuestionsFrom == read.Given.At) { read.Interrupted = tracker.InterruptedQuestions; }
            }
            entry ??= new Entry(tracker);
            Commit(entry, full, (tracker.TranscriptRead, tracker.TranscriptComplete, tracker.TranscriptConsumed, tracker.TranscriptAnchor, tracker.LastEventAt,
                tracker.TranscriptDropped, tracker.TranscriptMissing && !SearchFailed(discovered), tracker.TranscriptLength));
        }
        if (unread.Count > 0) { (held, release) = (WithUnread(held, unread), true); }
        if (release) { SetHeld(held); }
        if (discover) { WatchExits(); Save(); }
    }

    SessionTracker NewTracker(DiscoveredSession discovered)
    {
        var tracker = new SessionTracker(discovered, _options, _time, _hostId, assistantJournal: _assistantJournal);
        if (_agedMemory?.GetValueOrDefault(discovered.Id) is { } aged) { tracker.RestoreAgedShells(aged); }
        return tracker;
    }

    // What the state file says an earlier run judged: capped and checked, since it is read back from disk. A list that is not
    // one, or an entry that is not whole, is skipped.
    static List<KeyValuePair<string, DateTimeOffset>> ReadAged(JsonElement list)
    {
        var aged = new List<KeyValuePair<string, DateTimeOffset>>();
        foreach (var item in list.EnumerateArray())
        {
            if (aged.Count >= Parsing.BackgroundWork.KeepAged) { break; }
            if (item.ValueKind != JsonValueKind.Object || Json.Str(item, "shell") is not { Length: > 0 and <= Parsing.BackgroundWork.MaxAgedId } shell || Json.Time(item, "mark") is not { } mark) { continue; }
            aged.Add(new(shell, mark));
        }
        return aged;
    }

    static DiscoveryHeld WithUnread(DiscoveryHeld? held, List<AgentKind> unread, string? reason = null)
    {
        var reasons = unread.Distinct().Select(a => reason ?? $"a {a.ToString().ToLowerInvariant()} session that could not be read").Distinct();
        var text = Limits.KeepStart(string.Join(", ", held is null ? reasons : reasons.Prepend(held.Reason)), DiscoveryHeld.MaxReasonBytes)!;
        return new DiscoveryHeld(text, [.. (held?.Agents ?? []).Union(unread).Order()]);
    }

    bool Releases(DiscoveryHeld? next)
    {
        lock (_gate) { return _held is { } now && (next is null || now.Agents.Except(next.Agents).Any()); }
    }

    // The next hold, still covering every agent the current one does.
    DiscoveryHeld Widened(DiscoveryHeld next)
    {
        lock (_gate) { return next with { Agents = [.. (_held?.Agents ?? []).Union(next.Agents).Order()] }; }
    }

    // One agent's part of a discovery pass: what it found, and anything that kept it from
    // being sure that is all (none when complete). Observed and Ended are what a restart's
    // first pass checks a remembered session against (Restore).
    sealed record AgentDiscovery(AgentKind Agent, IReadOnlyList<DiscoveredSession> Sessions, IReadOnlyList<string> Holds,
        AgentProcessObservation Observed, IReadOnlyDictionary<string, Registration>? Ended = null);

    static bool Successor(DiscoveredSession session, Registration ended) =>
        session.ProcessStartedAt is { } started && ended.Updated is { } at && started > at + TimeSpan.FromSeconds(1);

    List<AgentDiscovery> Discover()
    {
        Dictionary<AgentKind, List<AgentProcess>> previous;
        lock (_gate)
        {
            previous = _entries.Values.Where(e => e.Tracker.Discovered.ProcessId is not null)
                .GroupBy(e => e.Tracker.Discovered.Agent)
                .ToDictionary(g => g.Key, g => g.Select(e => new AgentProcess(e.Tracker.Discovered.ProcessId!.Value, e.Tracker.Discovered.ProcessStartedAt, null)).ToList());
        }
        // A host that has just started knew no session's process, so a runtime that cannot be read
        // now held nothing, and a session only its own unreadable runtime still showed was dropped
        // (found in review of #147). What it listed when it last ran counts as known, dated only:
        // an undated one could be any process given its pid.
        foreach (var s in _remembered ?? [])
        {
            if (s.ProcessId is not { } pid || (s.ProcessStartedAt is null && !_omitted.Contains(s.Id))) { continue; }
            if (!previous.TryGetValue(s.Agent, out var list)) { previous[s.Agent] = list = []; }
            list.Add(new AgentProcess(pid, s.ProcessStartedAt, null));
        }
        var result = new List<AgentDiscovery>();

        {
            var observed = _processes.Observe(AgentKind.Copilot);
            // Read after observing: an identity-less reservation hides a suspended startup.
            var starting = PendingCopilotLaunches?.Invoke() ?? [];
            var preparing = observed.Processes.Where(p => starting.Any(l => l.ProcessId == 0 && l.SessionId == CommandLine.CopilotSessionId(p.CommandLine)
                && p.StartedAt >= l.StartedAt && _time.GetUtcNow() < l.Until)).Select(p => p.Id).ToHashSet();
            var holds = new List<string>();
            var relaunchWrappers = new HashSet<int>();
            var listed = observed.Processes.Where(p => !preparing.Contains(p.Id)).ToList();
            var runtimes = listed.Where(p => CommandLine.CopilotSessionId(p.CommandLine) is null && CommandLine.IsCopilotAcp(p.CommandLine)).ToList();
            var keeperNamed = runtimes.Count > 0 ? HeadlessSessions?.Invoke(runtimes) : null;
            // #919: a /restart (a shared --log-dir) is accounted like a self-relaunch here; only convert to headless tells them apart.
            var hops = observed.CopilotRelaunchOf.Concat(observed.CopilotRestartOf).GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.First().Value);
            var sessions = CopilotDiscovery.Find(_options.CopilotHome, listed, holds, observed.Unidentified,
                hops, relaunchWrappers, keeperNamed);
            var accounted = sessions.Where(s => s.ProcessId is not null).Select(s => s.ProcessId!.Value).ToHashSet();
            // #7432: a CLI's self-relaunch wrapper is its session's once the child it waits on is accounted for (a chain of them, each in turn).
            for (var more = true; more;)
            {
                more = false;
                foreach (var (child, wrapper) in hops)
                {
                    if (relaunchWrappers.Contains(wrapper) && accounted.Contains(child) && accounted.Add(wrapper)) { more = true; }
                }
            }
            accounted.UnionWith(preparing);
            // Scout's embedded `copilot --headless` is nobody's session and never will be.
            accounted.UnionWith(observed.Processes.Where(p => CommandLine.IsEmbedded(p.CommandLine)).Select(p => p.Id));
            // Nor is one that only prints information or runs a management command (#3933 option c).
            accounted.UnionWith(observed.Processes.Where(p => CommandLine.IsNonSessionInvocation(AgentKind.Copilot, p.CommandLine)).Select(p => p.Id));
            foreach (var process in observed.Processes)
            {
                var root = observed.CopilotLauncherOf.GetValueOrDefault(process.Id) ?? process;
                if (root.StartedAt is { } born && starting.Any(l => l.ProcessId == root.Id && l.StartedAt == born
                    && _time.GetUtcNow() < l.Until && !sessions.Any(s => s.Id == l.SessionId)))
                { accounted.Add(process.Id); }
            }
            Account(AgentKind.Copilot, observed, accounted, previous, holds);
            result.Add(new(AgentKind.Copilot, sessions, holds, observed));
        }
        // Listing processes is the expensive part; without a registration folder or Claude's
        // own sessions folder there is nothing it could match, and an agent that was never
        // installed is absence, not doubt.
        var claudeSessions = Installed(Path.Combine(_options.ClaudeHome, "sessions"));
        if (claudeSessions || _options.ClaudeRegistrationRoots.Any(Installed))
        {
            result.Add(Registrations(AgentKind.Claude, _options.ClaudeRegistrationRoots, FindClaudeTranscript, previous, claudeSessions));
        }
        var codexLocks = Installed(Path.Combine(_options.CodexHome, "thread-writer-locks"));
        if (codexLocks || _options.CodexRegistrationRoots.Any(Installed))
        {
            result.Add(Registrations(AgentKind.Codex, _options.CodexRegistrationRoots, FindCodexTranscript, previous, codexLocks: codexLocks));
        }
        return result;
    }

    // A root that cannot be read is not one that is missing: that agent is asked, and holds.
    static bool Installed(string root) => CopilotDiscovery.ProbeFolder(root) != CopilotDiscovery.Folder.Absent;

    AgentDiscovery Registrations(AgentKind agent, IReadOnlyList<string> roots, Func<string, string?> findTranscript, Dictionary<AgentKind, List<AgentProcess>> previous,
        bool claudeSessions = false, bool codexLocks = false)
    {
        var observed = _processes.Observe(agent);
        var holds = new List<string>();
        var accounted = new HashSet<int>();
        // An invocation that only prints information or runs a management command cannot open a session, so nothing is
        // held for it (#3933 option c). Not for what it merely resembles: see CommandLine.IsNonSessionInvocation.
        accounted.UnionWith(observed.Processes.Where(p => CommandLine.IsNonSessionInvocation(agent, p.CommandLine)).Select(p => p.Id));
        var ended = new Dictionary<string, Registration>(StringComparer.Ordinal);
        var pidless = agent == AgentKind.Codex ? new List<Registration>() : null;
        IReadOnlyList<DiscoveredSession> sessions = RegistrationDiscovery.Find(agent, roots, observed.Processes, findTranscript, holds, accounted, _options.AfterRegistrationRead, observed.Unidentified, ended, pidless);
        var ids = sessions.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var pids = sessions.Select(s => s.ProcessId).ToHashSet();
        bool AdmitNative(DiscoveredSession s)
        {
            if (ids.Contains(s.Id) || pids.Contains(s.ProcessId)) { return false; }
            if (ended.TryGetValue(s.Id, out var r) && !Successor(s, r))
            {
                // Native discovery may already account for this process. Rejection alone then
                // leaves it neither listed nor held once the ended generation is removed.
                if (s.ProcessStartedAt is null || r.Updated is null)
                {
                    holds.Add($"a {agent.ToString().ToLowerInvariant()} native session could not be proved newer than its ended registration (pid {s.ProcessId})");
                }
                return false;
            }
            ids.Add(s.Id);
            pids.Add(s.ProcessId);
            return true;
        }
        if (codexLocks)
        {
            // agent-ha-bridge's registration, where there is one, carries what its hooks saw
            // (status, the approval marker) and wins unless a successor is proven. One CLI owns one
            // session. A terminal a thread lock binds to a session is accounted for by it.
            var locked = CodexLockDiscovery.Find(_options.CodexHome, observed.Processes, _processes.FileHolders, _codexLockHolders, findTranscript, _time.GetUtcNow(), holds, _processes.CodexHelperAncestors)
                .Where(AdmitNative).ToList();
            accounted.UnionWith(locked.Where(s => s.ProcessId is not null).Select(s => s.ProcessId!.Value));
            sessions = [.. sessions, .. locked];
        }
        if (pidless is not null)
        {
            // After the thread locks: a session they already list, and every terminal they account for, are not this launch's.
            var bound = BindToLaunches(observed, accounted, pidless, findTranscript, ids);
            foreach (var s in bound) { ids.Add(s.Id); pids.Add(s.ProcessId); }
            sessions = [.. sessions, .. bound];
        }
        if (claudeSessions)
        {
            // agent-ha-bridge's registration, where there is one, carries what its hooks saw
            // (status, permission prompts) and wins unless a successor is proven. One CLI owns one session.
            var own = ClaudeSessionDiscovery.Find(_options.ClaudeHome, observed.Processes, findTranscript, holds, accounted, observed.Unidentified, _options.UsageProbeRoots);
            sessions = [.. sessions, .. own.Where(AdmitNative)];
        }
        if (agent == AgentKind.Codex)
        {
            accounted.UnionWith(observed.Processes.Where(p => CommandLine.IsCodexAppServer(p.CommandLine)).Select(p => p.Id));
            HoldForPidless(observed, accounted, pidless!, holds);
        }
        // Nor is what the classifier takes for a listed parent's search (Claude only; see Classify).
        accounted.UnionWith(observed.SearchHelpers);
        // #9142: and a helper a session's own Claude process started directly (Claude Code's `rg --ant-search-server`), unless it is a session itself.
        accounted.UnionWith(observed.ClaudeChildOf.Where(c => pids.Contains(c.Value) && !pids.Contains(c.Key)).Select(c => c.Key));
        // #9142: a Claude this host launched holds nothing while the launch is followed (pid and start, before Until, its session not yet
        // listed), nor do its direct Claude children; read after observing, as Copilot's. An expired or unknown launch claims nothing.
        if (agent == AgentKind.Claude && PendingClaudeLaunches?.Invoke() is { Count: > 0 } starting)
        {
            var now = _time.GetUtcNow();
            var launched = observed.Processes.Where(p => p.StartedAt is { } born && starting.Any(l => l.ProcessId == p.Id && l.StartedAt == born
                && now < l.Until && !sessions.Any(s => s.Id == l.SessionId))).Select(p => p.Id).ToHashSet();
            accounted.UnionWith(launched);
            accounted.UnionWith(observed.ClaudeChildOf.Where(c => launched.Contains(c.Value) && !pids.Contains(c.Key)).Select(c => c.Key));
        }
        // The host's own usage probe is nobody's session (#200), and nor is the `claude auth status`
        // it asks before one, though only when this host started it: a person's own run of it holds
        // as any Claude process does.
        if (agent == AgentKind.Claude)
        {
            accounted.UnionWith(observed.Processes.Where(p => CommandLine.IsClaudeUsageProbe(p.CommandLine)
                || (CommandLine.IsClaudeAuthStatus(p.CommandLine) && _processes.IsOwnChild(p))).Select(p => p.Id));
        }
        Account(agent, observed, accounted, previous, holds);
        return new(agent, sessions, holds, observed, ended);
    }

    // A Codex registration that names no process (0.172's hooks do not say which Codex ran them, and
    // one waiting on its hooks-trust question fires them earlier still, #437) is the session of a
    // Codex this host launched when that launch alone fits it: the launch's process runs, started when
    // the launch says, is no server; the registration was written no earlier than the launch started
    // (a second of slack, as for a registration's own process) and for the folder it was started in;
    // and no other launch fits the registration, nor other registration the launch. Otherwise it is
    // left to HoldForPidless, which only holds or carries on and could never list it: a Codex launched
    // here never appeared (#3644). The binding is kept while that process runs, since the launch stops
    // being followed once it has confirmed and the hook goes on writing the file with no process.
    // Bound registrations leave `pidless`; their sessions carry the registration (status, approvals).
    List<DiscoveredSession> BindToLaunches(AgentProcessObservation observed, HashSet<int> accounted, List<Registration> pidless, Func<string, string?> findTranscript, HashSet<string> listed)
    {
        var bound = new List<DiscoveredSession>();
        // The same session registered under both roots: the one written last.
        var newest = pidless.GroupBy(r => r.SessionId, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(r => Written(r) ?? DateTimeOffset.MinValue).First()).ToList();
        foreach (var gone in _pidlessBound.Keys.Where(k => newest.All(r => r.SessionId != k)).ToList()) { _pidlessBound.Remove(gone); }
        if (newest.Count == 0) { return bound; }

        var running = observed.Processes.GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First());
        var taken = new HashSet<int>();
        void Bind(Registration r, AgentProcess process)
        {
            taken.Add(process.Id);
            accounted.Add(process.Id);
            pidless.RemoveAll(x => x.SessionId == r.SessionId);
            var transcript = string.IsNullOrWhiteSpace(r.TranscriptPath) ? findTranscript(r.SessionId) : r.TranscriptPath;
            bound.Add(new DiscoveredSession(r.SessionId, AgentKind.Codex, transcript, null, process.Id, r, process.StartedAt));
        }

        // A host that has just started: what it listed when it last ran, if that process (pid and start) still runs
        // as a terminal with a readable command line and start: a server or an unreadable one is refused, but a same-user state file can still name another running interactive Codex.
        foreach (var s in _remembered ?? [])
        {
            if (s.Agent == AgentKind.Codex && s.ProcessId is { } pid && s.ProcessStartedAt is not null && newest.Any(r => r.SessionId == s.Id)
                && running.TryGetValue(pid, out var known) && known.StartedAt is not null && CodexLockDiscovery.IsTerminal(known.CommandLine)) { _pidlessBound.TryAdd(s.Id, (pid, s.ProcessStartedAt)); }
        }
        var unbound = new List<Registration>();
        foreach (var r in newest)
        {
            // Never re-point a session already listed, with its true process.
            if (listed.Contains(r.SessionId)) { _pidlessBound.Remove(r.SessionId); continue; }
            if (_pidlessBound.TryGetValue(r.SessionId, out var was))
            {
                if (running.TryGetValue(was.Pid, out var process) && SameProcess(new AgentProcess(was.Pid, was.Started, null), process) && !taken.Contains(was.Pid) && !accounted.Contains(was.Pid)) { Bind(r, process); continue; }
                _pidlessBound.Remove(r.SessionId);
            }
            unbound.Add(r);
        }

        var launches = PendingCodexLaunches?.Invoke() ?? [];
        _launchUnbound.RemoveWhere(k => !launches.Any(l => l.ProcessId == k.Pid && l.StartedAt == k.Started));
        var fits = new List<(Registration R, PendingCodexLaunch L, AgentProcess P)>();
        foreach (var l in launches)
        {
            if (UnboundLaunch(l, running, accounted, taken) is { } why) { Unbound(l, why); continue; }
            var process = running[l.ProcessId];
            var launchStart = l.StartedAt!.Value;
            // The reason of the registration that came closest to fitting: each check below is a step further.
            string? closest = null;
            var fitted = false;
            foreach (var r in unbound)
            {
                if (Written(r) is not { } at || at < launchStart - TimeSpan.FromSeconds(1)) { closest ??= $"registration {r.SessionId} was not written after the launch started"; continue; }
                if (!SameFolder(l.Folder, r.WorkingDirectory)) { closest = $"registration {r.SessionId} is for folder '{r.WorkingDirectory}', not '{l.Folder}'"; continue; }
                // Nothing authenticates the registration, so the launch's process must be the only Codex that could have written it.
                if (observed.Processes.FirstOrDefault(o => o.Id != process.Id && ExcludedWriter(observed, accounted, o, at) is null) is { } rival)
                {
                    closest = $"codex process {rival.Id} could also have written registration {r.SessionId}";
                    continue;
                }
                fits.Add((r, l, process));
                fitted = true;
            }
            if (!fitted && closest is not null) { Unbound(l, closest); }
        }
        foreach (var (r, l, process) in fits)
        {
            if (fits.Count(x => x.R.SessionId == r.SessionId) != 1 || fits.Count(x => x.L.ProcessId == l.ProcessId) != 1)
            {
                Unbound(l, $"registration {r.SessionId} fits more than one launch, or the launch more than one registration");
                continue;
            }
            _pidlessBound[r.SessionId] = (process.Id, process.StartedAt);
            Log($"codex registration {r.SessionId} names no process: bound to codex process {process.Id}, which this host launched in {l.Folder}");
            Bind(r, process);
        }
        return bound;
    }

    // Why a launch cannot be bound whatever registration is waiting: the first of what it needs that it lacks.
    static string? UnboundLaunch(PendingCodexLaunch l, Dictionary<int, AgentProcess> running, HashSet<int> accounted, HashSet<int> taken)
    {
        if (l.StartedAt is not { } launchStart || string.IsNullOrWhiteSpace(l.Folder)) { return "the launch records no start time or folder"; }
        if (!running.TryGetValue(l.ProcessId, out var process)) { return "it is not among the running codex processes (exited, or its image is not one the host lists)"; }
        if (process.StartedAt is not { } processStart) { return "its process start time cannot be read"; }
        if ((processStart - launchStart).Duration() > TimeSpan.FromSeconds(2)) { return $"the process started {(processStart - launchStart).TotalSeconds:0.#} s from the launch, over the 2 s allowed (another process has its pid)"; }
        if (accounted.Contains(process.Id) || taken.Contains(process.Id)) { return "another session already accounts for its process"; }
        if (!string.IsNullOrEmpty(process.CommandLine) && !CodexLockDiscovery.IsTerminal(process.CommandLine)) { return "its command line is not an interactive terminal's"; }
        return null;
    }

    void Unbound(PendingCodexLaunch l, string why)
    {
        if (_launchUnbound.Add((l.ProcessId, l.StartedAt, why))) { Log($"codex launch {l.ProcessId} in {l.Folder} is not bound to a registration: {why}"); }
    }

    // The same folder as a launch was asked for and Codex's hook recorded: Windows paths differ in
    // case, separators, the extended-length prefix and a trailing separator, and only a launch on
    // Windows is ever bound.
    static bool SameFolder(string? launched, string? registered)
    {
        static string Plain(string? path)
        {
            var p = (path ?? "").Trim().Replace('/', '\\');
            if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) { p = p[4..]; }
            return p.Length > 3 ? p.TrimEnd('\\') : p;
        }
        var a = Plain(launched);
        return a.Length > 0 && string.Equals(a, Plain(registered), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    // A Codex registration naming no process: its hooks fired before they could tell which Codex
    // was theirs (one waiting on its hooks-trust question, #437). It may be a live session's that
    // cannot be seen, so it holds for Unaccounted.Grace after it was written, as a process nothing
    // accounts for does, and while the processes cannot be listed. Past that, it holds only while
    // a Codex nothing accounts for could be that session and have written it, and for at most
    // PidlessWriterLimit after it was written. Such a process:
    //   - is interactive by its subcommand, or its command line could not be read: a server or
    //     `exec` run is no session (#144), and counted, an IDE's `codex mcp-server` held for as
    //     long as the IDE ran;
    //   - is no launcher (npx, bunx, pnpm dlx, a version manager's shim) of an interactive Codex
    //     below it, which is the session if any is, and is found as such;
    //   - started no later than a second after it was written (the slack OfGeneration allows for
    //     rounded start times), or its start is unknown.
    // Past both, no running Codex is taken for its session: one that exited before its SessionEnd
    // left the file behind, which held discovery for 4.5 hours with nothing to rewrite it. It is
    // carried on without, and that is said once; so is a process keeping it held past the grace,
    // since Unaccounted has said it carries on without that process. Claude's rule is unchanged.
    void HoldForPidless(AgentProcessObservation observed, HashSet<int> accounted, List<Registration> pidless, List<string> holds)
    {
        const string Reason = "a codex registration names no process";
        var now = _time.GetUtcNow();
        var current = new HashSet<(string, DateTimeOffset?)>();
        foreach (var r in pidless)
        {
            var written = Written(r);
            // Kept while the file is unchanged, held or not, so a pass that could not list the
            // processes does not have it said again after.
            current.Add((r.Path, written));
            // Unlisted, the processes' own hold says so.
            if (!observed.Listed || written is not { } at || now - at < Unaccounted.Grace) { holds.Add(Reason); continue; }
            var waited = now - at;
            var writer = observed.Processes.Where(p => ExcludedWriter(observed, accounted, p, at) is null)
                .OrderBy(p => p.Id).FirstOrDefault();
            if (writer is not null && waited < PidlessWriterLimit)
            {
                holds.Add($"{Reason} (codex pid {writer.Id} could have written it)");
                if (_pidlessHeldSaid.Add((r.Path, written, writer.Id)))
                {
                    Log($"holding for codex registration {r.SessionId}: it names no process, and codex process {writer.Id}, which nothing accounts for, could have written it, so may be a session waiting on a question; it holds for at most {(int)PidlessWriterLimit.TotalMinutes} min after it was written");
                }
                continue;
            }
            if (_pidlessExcused.Add((r.Path, written)))
            {
                Log(writer is null
                    ? $"carrying on without codex registration {r.SessionId}: it names no process, was written {(int)waited.TotalMinutes} min ago, and no running codex could have written it ({Excluded(observed, accounted, at)})"
                    : $"carrying on without codex registration {r.SessionId}: it names no process, and codex process {writer.Id}, which could have written it, has held it the most it may, {(int)PidlessWriterLimit.TotalMinutes} min");
            }
        }
        _pidlessExcused.IntersectWith(current);
        _pidlessHeldSaid.RemoveWhere(k => !current.Contains((k.Path, k.Written)));
    }

    // Why a Codex could not have written a registration naming no process, or null when it could: something accounts for it, it is
    // the launcher of an interactive Codex below it, it started over a second after the write, or it is no terminal (interactive by
    // its subcommand, or its command line unread).
    static string? ExcludedWriter(AgentProcessObservation observed, HashSet<int> accounted, AgentProcess p, DateTimeOffset at) =>
        accounted.Contains(p.Id) ? "accounted for by a session or as a server"
        : observed.Launchers.Contains(p.Id) ? "a launcher of an interactive codex below it"
        : p.StartedAt is { } started && started > at + TimeSpan.FromSeconds(1) ? "started after the write"
        : !string.IsNullOrEmpty(p.CommandLine) && !CodexLockDiscovery.IsInteractive(p.CommandLine) ? "not interactive (a server or a subcommand)"
        : null;

    // What the log says when every running Codex is excluded: each pid and why, the first few only.
    static string Excluded(AgentProcessObservation observed, HashSet<int> accounted, DateTimeOffset at)
    {
        if (observed.Processes.Count == 0) { return "no codex process is running"; }
        var each = observed.Processes.OrderBy(p => p.Id).Select(p => $"pid {p.Id}: {ExcludedWriter(observed, accounted, p, at)}").ToList();
        return string.Join("; ", each.Take(6)) + (each.Count > 6 ? $"; and {each.Count - 6} more" : "");
    }

    // When it was last written: its own Updated (the hook writes it on this machine, by this
    // clock), or the file's when it has none.
    static DateTimeOffset? Written(Registration r)
    {
        if (r.Updated is { } updated) { return updated; }
        try
        {
            var info = new FileInfo(r.Path);
            return info.Exists ? new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // What makes an agent's pass incomplete beyond what it could not read: agent-ha-bridge's
    // Known false, as Read-DaemonAdapterRegistrations and Select-DaemonHoldingProcesses set it.
    void Account(AgentKind agent, AgentProcessObservation observed, HashSet<int> accounted, Dictionary<AgentKind, List<AgentProcess>> previous, List<string> holds)
    {
        var name = agent.ToString().ToLowerInvariant();
        // Not Known, which an unrelated unreadable runtime also clears (see AgentProcessObservation).
        if (!observed.Listed) { holds.Add($"the {name} processes could not be listed"); }
        // A runtime whose command line could not be read this time, that was a session's own
        // process last time: a failed read, not a session that ended. Every other user's node
        // is unreadable too, so only those discovery already knew are held for - by start time as
        // well as id, since a pid the session's process left behind can be reused by any runtime.
        if (previous.TryGetValue(agent, out var had) && observed.Unidentified.FirstOrDefault(p => had.Any(h => SameProcess(h, p))) is { } unread)
        {
            holds.Add($"a {name} process that could not be read (pid {unread.Id})");
        }
        var unaccounted = observed.Processes.Where(p => !accounted.Contains(p.Id)).ToList();
        var present = observed.Processes.Where(p => accounted.Contains(p.Id)).ToList();
        foreach (var p in _unaccounted.Holding(agent, unaccounted, present))
        {
            holds.Add($"an unrecognised {name} process (pid {p.Id})");
        }
    }

    // Unknown start times cannot tell two generations of a pid apart, so they are taken to match:
    // holding for a stranger costs a pass of retirement, retiring a live session costs the session.
    static bool SameProcess(AgentProcess known, AgentProcess seen) =>
        known.Id == seen.Id && (known.StartedAt is not { } a || seen.StartedAt is not { } b || (a - b).Duration() <= TimeSpan.FromSeconds(1));

    // Publishes the hold when it changes: on the source, to subscribers as discovery.changed,
    // and to the log, which also says it again now and then while it stands.
    static DiscoveryHeld? HeldBy(List<AgentDiscovery> observed)
    {
        var reasons = observed.SelectMany(o => o.Holds).Distinct(StringComparer.Ordinal).ToList();
        if (reasons.Count == 0) { return null; }
        var text = Limits.KeepStart(string.Join(", ", reasons), DiscoveryHeld.MaxReasonBytes)!;
        return new DiscoveryHeld(text, [.. observed.Where(o => o.Holds.Count > 0).Select(o => o.Agent)]);
    }

    void SetHeld(DiscoveryHeld? held)
    {
        var now = _time.GetUtcNow();
        var summary = held?.Reason;
        if (summary != _heldLogged || (summary is not null && now - _heldLoggedAt >= HeldLogEvery))
        {
            if (summary is not null) { Log($"session discovery held ({summary}); sessions of {string.Join(", ", held!.Agents.Select(a => a.ToString().ToLowerInvariant()))} are kept, and no resume of them or worktree reclaim is done until it clears"); }
            else if (_heldLogged is not null) { Log("session discovery complete again"); }
            _heldLogged = summary;
            _heldLoggedAt = now;
        }
        lock (_gate)
        {
            if (Same(_held, held)) { return; }
            _heldSince = held is null ? null : _held is null ? now : _heldSince ?? now;
            _held = held;
            foreach (var s in _subscribers) { s.Channel.Writer.TryWrite(new SessionEvent(Events.DiscoveryChanged, new DiscoveryChanged(held))); }
        }
        HeldChanged?.Invoke();
    }

    public event Action? HeldChanged;

    static bool Same(DiscoveryHeld? a, DiscoveryHeld? b) =>
        a is null ? b is null : b is not null && a.Reason == b.Reason && a.Agents.SequenceEqual(b.Agents);

    // A hold keeps every session an agent had, so one its pass could not see stays listed. But a
    // host that has just started had none: a session only the hold was keeping was dropped by a
    // restart, and the Home Assistant connector retired its entities, while it ran on (#147). So
    // the first discovery pass of a host that keeps StateFile brings back each session it listed
    // when it last ran, of an agent that pass holds, whose own process is still running (the same
    // pid, started at the same time) and is no other session's now. It is then kept, read and
    // judged like any other session a hold keeps: removed only by a complete pass that does not
    // find it. A complete pass is believed as ever, and a registration that says the session
    // ended is too.
    List<DiscoveredSession> Restore(List<AgentDiscovery> observed, List<DiscoveredSession> found)
    {
        var restored = new List<DiscoveredSession>();
        if (_hostId is not null || _remembered is not { Count: > 0 } remembered || !observed.Any(o => o.Holds.Count > 0)) { return restored; }
        var ids = found.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var pids = found.Where(f => f.ProcessId is not null).Select(f => (f.Agent, f.ProcessId!.Value)).ToHashSet();
        foreach (var o in observed.Where(o => o.Holds.Count > 0))
        {
            var running = o.Observed.Processes.Concat(o.Observed.Unidentified).ToList();
            foreach (var s in remembered.Where(s => s.Agent == o.Agent))
            {
                if (ids.Contains(s.Id) || o.Ended?.ContainsKey(s.Id) == true) { continue; }
                // Only a process that can be told from a later one given its pid: a session is
                // never put back on a stranger.
                if (s.ProcessId is not { } pid || s.ProcessStartedAt is not { } started || pids.Contains((s.Agent, pid))) { continue; }
                if (!running.Any(p => p.Id == pid && p.StartedAt is { } at && (at - started).Duration() <= TimeSpan.FromSeconds(1)
                    && (s.Agent != AgentKind.Codex || CodexLockDiscovery.IsTerminal(p.CommandLine)))) { continue; }
                restored.Add(Located(s));
                ids.Add(s.Id);
                pids.Add((s.Agent, pid));
            }
        }
        if (restored.Count > 0)
        {
            Log($"kept {restored.Count} session(s) listed across the restart while discovery is held: {string.Join(", ", restored.Select(s => $"{s.Agent.ToString().ToLowerInvariant()} {s.Id[..Math.Min(8, s.Id.Length)]} (pid {s.ProcessId})"))}");
        }
        return restored;
    }

    // A remembered session with its files found as discovery finds them. Only a session's identity
    // is kept across a restart, never a path: what the file says is not trusted to say where to read.
    DiscoveredSession Located(DiscoveredSession s) => s.Agent switch
    {
        AgentKind.Copilot when Path.Combine(_options.CopilotHome, "session-state", s.Id) is var dir =>
            s with { StateDirectory = dir, TranscriptPath = Path.Combine(dir, "events.jsonl") },
        AgentKind.Claude => s with { TranscriptPath = FindClaudeTranscript(s.Id) },
        _ => s with { TranscriptPath = FindCodexTranscript(s.Id) },
    };

    // What StateFile says was listed, as identities alone; nothing when it cannot be read whole.
    List<DiscoveredSession> Load(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxStateBytes) { return []; }
            using var doc = JsonDocument.Parse(stream);
            if (Json.Arr(doc.RootElement, "sessions") is not { } list) { return []; }
            var sessions = new List<DiscoveredSession>();
            _agedMemory = null;
            foreach (var e in list.EnumerateArray())
            {
                var id = Json.Str(e, "id");
                if (string.IsNullOrWhiteSpace(id) || RegistrationDiscovery.SafeKey(id) != id) { continue; }
                var agent = Json.Str(e, "agent") switch { "copilot" => AgentKind.Copilot, "claude" => AgentKind.Claude, "codex" => AgentKind.Codex, _ => (AgentKind?)null };
                if (agent is null) { continue; }
                if (Json.Arr(e, "agedShells") is { } aged && ReadAged(aged) is { Count: > 0 } kept) { (_agedMemory ??= new(StringComparer.Ordinal))[id] = kept; }
                sessions.Add(new DiscoveredSession(id, agent.Value, null, null, Json.Int(e, "pid"), ProcessStartedAt: Json.Time(e, "processStartedAt")));
                if (_hostId is not null && Json.Bool(e, "omitted") == true) { _omitted.Add(id); }
            }
            return sessions;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log($"could not read the sessions listed when the host last ran ({e.Message}); none is kept across the restart");
            return [];
        }
    }

    const long MaxStateBytes = 4 * 1024 * 1024;

    // Restart guards (host-bound: never roster rows), written whole and renamed into place. Only on the pass.
    void Save()
    {
        if (_options.StateFile is not { } path) { return; }
        List<DiscoveredSession> sessions;
        Dictionary<string, List<KeyValuePair<string, DateTimeOffset>>> aged;
        lock (_gate)
        {
            sessions = [.. _entries.Values.Select(e => e.Tracker.Discovered)
                .Concat(_hostId is null ? [] : _remembered ?? []).DistinctBy(d => d.Id).OrderBy(d => d.Id, StringComparer.Ordinal)];
            // The newest kept: what the next start reads is capped, and an old mark is the one least likely to matter.
            aged = _entries.Values.Where(e => e.Tracker.AgedShells.Count > 0).ToDictionary(e => e.Tracker.Discovered.Id,
                e => e.Tracker.AgedShells.Where(p => p.Key.Length <= Parsing.BackgroundWork.MaxAgedId).OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal)
                    .Take(Parsing.BackgroundWork.KeepAged).ToList(), StringComparer.Ordinal);
        }
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteStartArray("sessions");
            foreach (var d in sessions)
            {
                w.WriteStartObject();
                w.WriteString("id", d.Id);
                w.WriteString("agent", d.Agent.ToString().ToLowerInvariant());
                if (d.ProcessId is { } pid) { w.WriteNumber("pid", pid); }
                if (d.ProcessStartedAt is { } started) { w.WriteString("processStartedAt", started.ToString("o", CultureInfo.InvariantCulture)); }
                if (_omitted.Contains(d.Id)) { w.WriteBoolean("omitted", true); }
                if (aged.TryGetValue(d.Id, out var shells) && shells.Count > 0)
                {
                    w.WriteStartArray("agedShells");
                    foreach (var (shell, mark) in shells)
                    {
                        w.WriteStartObject();
                        w.WriteString("shell", shell);
                        w.WriteString("mark", mark.ToString("o", CultureInfo.InvariantCulture));
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        var json = Encoding.UTF8.GetString(buffer.WrittenSpan);
        if (json == _saved) { return; }
        // Never more than the next start would read.
        if (buffer.WrittenCount > MaxStateBytes)
        {
            if (_saveProblem != "too large") { Log($"not keeping the listed sessions for the next start: {sessions.Count} would take more than {MaxStateBytes / 1024 / 1024} MiB"); }
            _saveProblem = "too large";
            return;
        }
        var partial = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(partial, json);
            File.Move(partial, path, overwrite: true);
            _saved = json;
            _saveProblem = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (_saveProblem != e.Message) { Log($"could not keep the listed sessions for the next start ({e.Message}); trying again"); }
            _saveProblem = e.Message;
        }
        finally
        {
            try { File.Delete(partial); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // A registration written before the agent reported its transcript: Claude's is
    // projects/<slug>/<id>.jsonl, Codex's sessions/<y>/<m>/<d>/rollout-*-<id>.jsonl. Failed is a search
    // that could not look everywhere (denied, unreadable, not a file): its null proves no absence.
    string? FindClaudeTranscript(string id) => Search("claude:" + id, () =>
    {
        var projects = Path.Combine(_options.ClaudeHome, "projects");
        var name = RegistrationDiscovery.SafeKey(id) + ".jsonl";
        if (CopilotDiscovery.ProbeFolder(projects) is var folder && folder is CopilotDiscovery.Folder.Absent) { return (null, false); }
        if (folder is CopilotDiscovery.Folder.Unreadable || !CopilotDiscovery.TryEnumerateDirectories(projects, out var dirs)) { return (null, true); }
        var failed = false;
        foreach (var path in dirs.Select(d => Path.Combine(d, name)))
        {
            try
            {
                if (CopilotDiscovery.Attributes(path) is not { } attributes) { continue; }
                if (!attributes.HasFlag(FileAttributes.Directory)) { return (path, false); }
                failed = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = true; }
        }
        return (null, failed);
    });

    string? FindCodexTranscript(string id) => Search("codex:" + id, () =>
    {
        var sessions = Path.Combine(_options.CodexHome, "sessions");
        if (CopilotDiscovery.ProbeFolder(sessions) is var folder && folder is CopilotDiscovery.Folder.Absent) { return (null, false); }
        if (folder is CopilotDiscovery.Folder.Unreadable) { return (null, true); }
        try { return (Directory.EnumerateFiles(sessions, $"rollout-*-{RegistrationDiscovery.SafeKey(id)}.jsonl", SearchOption.AllDirectories).FirstOrDefault(), false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, true); }
    });

    string? Search(string key, Func<(string? Path, bool Failed)> search)
    {
        var now = _time.GetUtcNow();
        if (_transcriptSearch.TryGetValue(key, out var known) && (known.Path is not null || (!_searchAfresh && now - known.At < TranscriptSearchCache))) { return known.Path; }
        var (path, failed) = search();
        _transcriptSearch[key] = (path, failed, now);
        return path;
    }

    // A session with no transcript path whose last search could not look: not "none written yet" (Q35 R1 on #10559).
    bool SearchFailed(DiscoveredSession d) => d.TranscriptPath is null
        && _transcriptSearch.TryGetValue((d.Agent == AgentKind.Claude ? "claude:" : "codex:") + d.Id, out var known) && known.Failed;

    // Under _pass, like every Commit, so a pass that read the transcript before the override
    // changed cannot commit after it and undo it.
    public async Task SetEndingAsync(string id, bool ending)
    {
        await _pass.WaitAsync().ConfigureAwait(false);
        try
        {
            Entry? entry;
            lock (_gate)
            {
                if (!_entries.TryGetValue(id, out entry)) { return; }
                var now = _time.GetUtcNow();
                if (ending ? !_ending.TryAdd(id, now) : !_ending.Remove(id)) { return; }
                entry.Touched = now;
            }
            Commit(entry, entry.Full);
            // Polled again at once if it was settled (Settled): the loop may be in its longer wait.
            Wake(activity: false);
        }
        finally { _pass.Release(); }
    }

    // A press armed a session's driver: shown at once, as the ending override is, and dated, since
    // it is something a client shows.
    void OnDriverChanged(string id) => _ = RecommitDriverAsync(id);
    public Task DisplayTitleChangedAsync(string id) => RecommitDriverAsync(id);
    public Task KeeperAttentionChangedAsync(string id) => RecommitDriverAsync(id);
    // N8: a keeper's report of its session's open form changed.
    public Task KeeperQuestionChangedAsync(string id) => RecommitDriverAsync(id);
    public Task CompactionCapChangedAsync(string id) => RecommitDriverAsync(id);

    public async Task SetSignInRecoveryAsync(string id, DateTimeOffset errorAt, string generation, RecoveryState state, bool begin = false, CancellationToken cancellationToken = default)
    {
        await _pass.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Entry? entry;
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_entries.TryGetValue(id, out entry)
                    || entry.Full.Attention is not { Kind: AttentionKind.SignInNeeded } attention || attention.Since != errorAt) { return; }
                if (!begin && (!_recovery.TryGetValue(id, out var previous) || previous.Generation != generation || previous.ErrorAt != errorAt)) { return; }
                _recovery[id] = (errorAt, generation, state);
                entry.Touched = _time.GetUtcNow();
            }
            Commit(entry, entry.Full);
            // Polled again at once if it was settled (Settled): the loop may be in its longer wait.
            Wake(activity: false);
        }
        finally { _pass.Release(); }
    }

    // IRestoreMarks: shown at once, off the caller's thread (the recorder calls under its own lock).
    public void Mark(string id, SessionRestored? mark)
    {
        lock (_gate)
        {
            if (mark is null)
            {
                // The badge goes, the boundary stays: the session is still the restored one.
                _restoreMarksBefore.Remove(id);
                if (!_restoreMarks.TryGetValue(id, out var showing) || !showing.Shown) { return; }
                showing.Shown = false;
            }
            else if (!SetMark(id, mark, shown: true)) { return; }
            if (!_entries.ContainsKey(id)) { return; }
        }
        _ = Task.Run(() => RecommitDriverAsync(id));
    }

    public void Hold(string id, SessionRestored mark)
    {
        lock (_gate)
        {
            if (!SetMark(id, mark, shown: false) || !_entries.ContainsKey(id)) { return; }
        }
        _ = Task.Run(() => RecommitDriverAsync(id));
    }

    // A boundary an earlier host run kept (RestoreRecorder.HoldBoundaries), with the interrupted run's
    // questions as that run found them, told by identity from then on.
    public void Hold(string id, SessionRestored mark, IReadOnlyCollection<string>? interrupted)
    {
        lock (_gate)
        {
            var changed = SetMark(id, mark, shown: false);
            if (interrupted is not null && _restoreMarks.TryGetValue(id, out var state) && state.Given == mark)
            {
                state.Known = interrupted.ToHashSet(StringComparer.Ordinal);
                state.Interrupted ??= [.. interrupted];
            }
            if (!changed || !_entries.ContainsKey(id)) { return; }
        }
        _ = Task.Run(() => RecommitDriverAsync(id));
    }

    public IReadOnlyList<string>? Interrupted(string id)
    {
        lock (_gate) { return _restoreMarks.TryGetValue(id, out var state) ? state.Interrupted : null; }
    }

    // Under _gate. The same mark held earlier is shown in place, keeping what it has seen since (its
    // prompt baseline, Continue gone); another replaces it, kept for Revert. Whether anything changed.
    bool SetMark(string id, SessionRestored mark, bool shown)
    {
        if (_restoreMarks.TryGetValue(id, out var was) && was.Given == mark)
        {
            if (was.Shown || !shown) { return false; }
            was.Shown = true;
            return true;
        }
        if (was is not null) { _restoreMarksBefore[id] = was; } else { _restoreMarksBefore.Remove(id); }
        _restoreMarks[id] = new RestoreMarkState(mark) { Shown = shown };
        return true;
    }

    public void Revert(string id, SessionRestored mark)
    {
        lock (_gate)
        {
            if (!_restoreMarks.TryGetValue(id, out var now) || now.Given != mark) { return; }
            if (_restoreMarksBefore.Remove(id, out var before)) { _restoreMarks[id] = before; } else { _restoreMarks.Remove(id); }
            if (!_entries.ContainsKey(id)) { return; }
        }
        _ = Task.Run(() => RecommitDriverAsync(id));
    }

    async Task RecommitDriverAsync(string id)
    {
        try
        {
            await _pass.WaitAsync(_stop.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
        try
        {
            Entry? entry;
            lock (_gate)
            {
                if (!_entries.TryGetValue(id, out entry)) { return; }
                entry.Touched = _time.GetUtcNow();
            }
            Commit(entry, entry.Full);
        }
        finally
        {
            // The source may have been disposed meanwhile; nothing waits on the pass then.
            try { _pass.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    bool PhoneSignInPinned()
    {
        try { return _options.PhoneSignInPinned(); }
        catch (Exception) { return false; }
    }

    // A headless session idle between its own turns while background agents work: its ACP prompt is still open.
    bool HeldOpen(Session full) => full.Status == SessionStatus.Idle && full.Activity.Background is { Agents: > 0 } && Headless?.Invoke(full.Id) == true;

    // The transcript flags are published under _gate with the snapshot, so no reader pairs a new flag with an old snapshot.
    static void ApplyTranscript(Entry entry, (bool Read, bool Complete, long? Consumed, byte[]? Anchor, DateTimeOffset? LastEventAt, bool Dropped, bool Missing, long? Length)? transcript)
    {
        if (transcript is not { } t) { return; }
        entry.TranscriptRead = t.Read;
        entry.TranscriptComplete = t.Complete;
        entry.TranscriptConsumed = t.Consumed;
        entry.TranscriptAnchor = t.Anchor;
        entry.LastEventAt = t.LastEventAt;
        entry.TranscriptDropped = t.Dropped;
        entry.TranscriptMissing = t.Missing;
        entry.TranscriptLength = t.Length;
    }

    void Commit(Entry entry, Session full, (bool Read, bool Complete, long? Consumed, byte[]? Anchor, DateTimeOffset? LastEventAt, bool Dropped, bool Missing, long? Length)? transcript = null)
    {
        entry.Full = full;
        DateTimeOffset? endingSince;
        SessionRestored? restored;
        DateTimeOffset? boundary = null;
        var prompted = false;
        var turn = SessionStatus.Idle;
        var setAside = false;
        var crashed = false;
        lock (_gate)
        {
            endingSince = _ending.TryGetValue(full.Id, out var at) ? at : null;
            // Continue is for a session that went mid-turn and has not been given a turn since:
            // once a prompt arrives after the restore (Continue pressed, any reply, or typed at the
            // machine), it goes, whether that turn is still running when this looks or has already
            // ended or come to a question. A prompt is after the restore by its own time, so one
            // whose whole turn ran before the first read after the launch still counts; and by the
            // count the transcript held when the mark was first read, for one with no time.
            restored = null;
            if (_restoreMarks.TryGetValue(full.Id, out var state))
            {
                state.Prompts ??= entry.Tracker.Prompts;
                prompted = entry.Tracker.Prompts > state.Prompts || entry.Tracker.LastPromptAt > state.Mark.At;
                if (state.Mark.MidTurn == true && (prompted || (full.Status == SessionStatus.Working && full.StatusSince > state.Mark.At)))
                {
                    state.Mark = state.Mark with { MidTurn = null, Continue = null };
                }
                // A crash restore needs the person (session.class, #913) until they act on it: a
                // prompt since the restore, or a turn started after it. Once, for that restore.
                if (prompted || (full.Status == SessionStatus.Working && full.StatusSince > state.Mark.At)) { state.Acted = true; }
                boundary = state.Mark.At;
                restored = state.Shown ? state.Mark : null;
                crashed = restored is { Cause: RestoreCause.Crash } && !state.Acted;
                turn = entry.Tracker.TurnStatus;
                // Built with this boundary, the session already has the interrupted run's questions
                // set aside, by transcript position: a question it shows is a new one, though a clock
                // set back may date it before the restore (Copilot on #837).
                setAside = entry.Tracker.BuiltFrom == state.Mark.At;
            }
        }
        (DriverKind? Kind, string? Principal) driver = (null, null);
        var agentsPrompt = false;
        string? agentLabel = null;
        if (_drivers is not null)
        {
            // From what the transcript says, not the ending override: a new turn decides who drives it.
            // Every pass, changed or not: an arm runs out with time.
            _drivers.For(full.Id).Observe(full, _time.GetUtcNow(), _drivers.Arm, entry.Tracker.PromptKey, entry.Tracker.Prompts);
            driver = _drivers.Shown(full.Id);
            (agentsPrompt, agentLabel) = _drivers.For(full.Id).PromptSender;
        }
        // The restore mark too (#780), and what its boundary decides below: the mark is held, cleared
        // and taken away apart from the transcript, so an unchanged session with a changed mark is
        // shown again, its status not left as the interrupted run's.
        // Whether its sign-in is the phone's: held apart from the transcript, in the roster (#972).
        var phoneSignIn = full.Attention is { Kind: AttentionKind.SignInNeeded, SignIn: null } failing
            && _options.PhoneSignIn.Contains(failing.Agent ?? full.Agent) && PhoneSignInPinned();
        var attempted = _answerAttempted?.Invoke(full) == true;
        var deferral = QueueDeferral?.Invoke(full.Id);
        var stuck = MailboxStuck?.Invoke(full.Id);
        var cap = CompactionCap?.Invoke(full.Id);
        var title = DisplayTitle?.Invoke(full.Id);
        var fleetTitle = full.NamedTitle is null ? FleetTitle?.Invoke(full.Id) : null;
        var closedAt = full.Question is { Kind: QuestionKind.Form } form && KeeperFormOpen?.Invoke(full.Id, form.Id) is { Open: false } report
            && report.At > form.AskedAt ? report.At : (DateTimeOffset?)null;
        var formClosed = closedAt is not null;
        entry.FormClosedSince = closedAt is { } closing ? entry.FormClosedSince is { } first && first.Form == full.Question!.Id ? first : (full.Question!.Id, closing) : null;
        var beside = formClosed ? entry.Tracker.BesideForm : null;
        var turnStatus = formClosed && beside is null ? entry.Tracker.TurnStatus : full.Status;
        var heldOpen = HeldOpen(formClosed ? full with { Status = turnStatus } : full);
        var keeperAttention = KeeperAttention?.Invoke(full.Id);
        var inputs = (entry.Touched, endingSince, driver.Kind, driver.Principal, agentsPrompt, agentLabel, restored, boundary, prompted, turn, phoneSignIn, attempted);
        // The tracker hands back the very session it built last when nothing it reads changed.
        // Fitting and serialising it again (about 37 MB/min, #608) found the same JSON every time.
        // Never while a sign-in recovery overlay is held (#800): each step of it (Checking, then
        // Pending), and the clearing of one gone stale, is decided below and nowhere else, often
        // with the same session and the same time (#634 review, H2). It is held only while a
        // sign-in is under way.
        if (ReferenceEquals(full, entry.CommittedFull) && inputs == entry.CommittedWith && deferral == entry.CommittedDeferral && stuck == entry.CommittedStuck && cap == entry.CommittedCap && title == entry.CommittedTitle && fleetTitle == entry.CommittedFleetTitle && heldOpen == entry.CommittedHeldOpen && keeperAttention == entry.CommittedKeeperAttention && formClosed == entry.CommittedFormClosed)
        {
            lock (_gate)
            {
                ApplyTranscript(entry, transcript);
                if (_entries.TryGetValue(full.Id, out var current) && current == entry && !_recovery.ContainsKey(full.Id)) { return; }
            }
        }
        var shown = entry.Touched is { } touched && touched > full.UpdatedAt ? full with { UpdatedAt = touched } : full;
        shown = shown with { StartedAt = null };
        if (fleetTitle is not null) { shown = shown with { Title = fleetTitle }; }
        if (formClosed && beside is not null) { shown = shown with { Question = beside, WaitingOn = beside.Agent }; }
        else if (formClosed)
        {
            shown = shown with { Question = null, WaitingOn = null, Status = turnStatus,
                StatusSince = turnStatus == SessionStatus.Working ? shown.TurnStartedAt ?? shown.StatusSince
                    : (entry.FormClosedSince?.At is { } closedSince && entry.Tracker.TurnStatusSince is { } ended && ended > closedSince ? ended : entry.FormClosedSince?.At) ?? shown.StatusSince };
            // The Waiting build left the turn uncounted (SessionTracker.Build); Idle counts it (#10017 CCR).
            if (turnStatus == SessionStatus.Idle && !entry.Tracker.TurnUncounted && shown.Activity.TurnCount is { } counted && counted < entry.Tracker.Prompts)
            {
                shown = shown with { Activity = shown.Activity with { TurnCount = counted + 1 } };
            }
        }
        entry.CommittedFormClosed = formClosed;
        entry.CommittedFleetTitle = fleetTitle;
        if (heldOpen) { shown = shown with { Status = SessionStatus.Working, StatusSince = shown.TurnStartedAt ?? shown.StatusSince }; }
        entry.CommittedHeldOpen = heldOpen;
        if (title is { } display) { shown = shown with { DisplayTitle = display.Text, UpdatedAt = display.At > shown.UpdatedAt ? display.At : shown.UpdatedAt }; }
        entry.CommittedTitle = title;
        if (keeperAttention is not null && shown.Attention is null) { shown = shown with { Attention = keeperAttention }; }
        entry.CommittedKeeperAttention = keeperAttention;
        lock (_gate)
        {
            if (_recovery.TryGetValue(full.Id, out var recovery))
            {
                if (shown.Attention is { Kind: AttentionKind.SignInNeeded } attention && attention.Since == recovery.ErrorAt)
                {
                    shown = shown with { Attention = attention with { Recovery = recovery.State } };
                }
                else { _recovery.Remove(full.Id); }
            }
        }
        if (phoneSignIn && shown.Attention is { Kind: AttentionKind.SignInNeeded, SignIn: null } needed)
        {
            shown = shown with { Attention = needed with { SignIn = SignInWhere.Phone } };
        }
        if (endingSince is { } since) { shown = shown with { Status = SessionStatus.Ending, StatusSince = since }; }
        if (restored is not null) { shown = shown with { Restored = restored }; }
        // Badge or not (it goes after a day; the restore stays):
        if (boundary is { } restoredAt)
        {
            // A question or approval the interrupted run left waiting went with it (questionLost says
            // so): the resumed agent is not asking it, so it is not shown as asked. One asked after
            // the restore is. Replies still read the transcript first, and refuse while it holds an
            // unanswered ask: typing into a question the agent may still show would answer it.
            if (!setAside && shown.Status == SessionStatus.Waiting && shown.StatusSince < restoredAt && (shown.Question is null || shown.Question.AskedAt < restoredAt))
            {
                // Set aside, the status is the turn's own: a prompt since the restore that started
                // work (the old question still without its result) is shown working, not idle
                // (Copilot on #837). Replies still read the transcript first, as above.
                var working = prompted && turn == SessionStatus.Working;
                shown = shown with { Question = null, WaitingOn = null, Status = working ? SessionStatus.Working : SessionStatus.Idle, StatusSince = restoredAt };
            }
            // Nor is the turn the interrupted run was in: resumed with no prompt, the agent is idle
            // until a prompt arrives after the restore, whatever its transcript last said.
            else if (shown.Status == SessionStatus.Working && shown.StatusSince < restoredAt && !prompted)
            {
                shown = shown with { Status = SessionStatus.Idle, StatusSince = restoredAt };
            }
        }
        if (_drivers is not null)
        {
            shown = shown with { Driver = driver.Kind, DriverPrincipal = driver.Principal };
            // A prompt an agent sent through the host carries no mark of it in the transcript:
            // the host knows it from the turn the agent's reply or launch started (#489).
            if (shown.Activity is { UserMessage: not null, UserMessageFrom: null or UserMessageFrom.Agent } activity && agentsPrompt)
            {
                shown = shown with { Activity = activity with { UserMessageFrom = UserMessageFrom.Agent, UserMessageLabel = agentLabel } };
                if (activity.Turn is { } agentTurn) { lock (_gate) { entry.AgentTurn(agentTurn, agentLabel); } }
            }
        }
        Commits++;
        entry.CommittedFull = full;
        entry.CommittedDeferral = deferral;
        entry.CommittedStuck = stuck;
        entry.CommittedCap = cap;
        entry.CommittedWith = inputs;
        // Last, from the session as clients are shown it, the ending override included (#913).
        // classSince carries over from what was last sent while the tier is unchanged (an episode).
        var tier = NotificationClasses.Of(shown, crashed);
        shown = shown with { Class = tier, ClassSince = NotificationClasses.Since(shown, tier, entry.Unbudgeted, crashed) };
        var guardForm = SessionBudget.Fit(shown);
        // A parked lane is delivery evidence, not proof that the session failed (#6566).
        shown = shown with { QueueDeferral = deferral, MailboxStuck = stuck, CompactionCap = cap };
        tier = NotificationClasses.Of(shown, crashed);
        shown = shown with { Class = tier, ClassSince = NotificationClasses.Since(shown, tier, entry.Unbudgeted, crashed) };
        if (attempted && shown.Question is { } question)
        {
            shown = shown with { Question = question with { AnswerAtMachine = true } };
        }
        var getForm = SessionBudget.Fit(shown);
        var listForm = SessionBudget.Fit(shown.WithoutHistory());
        var json = JsonSerializer.Serialize(getForm, ProtocolJson.Options);
        // Only a session Fit trimmed has another form to tell apart.
        var unbudgetedJson = ReferenceEquals(getForm, shown) ? null : JsonSerializer.Serialize(shown, ProtocolJson.Options);
        bool rosterMoved = false, unbudgetedMoved = false;
        lock (_gate)
        {
            ApplyTranscript(entry, transcript);
            entry.GuardForm = guardForm;
            if (json == entry.Json && _entries.ContainsKey(full.Id))
            {
                // A host-only member (never sent) can change with nothing a client sees: the model answering in a tool-only
                // message moves AnsweredAt, the durable-error recovery observation (#6398). Kept current, with no revision.
                // So can the title a person gave it (NamedTitle, which the fleet roster publishes) when the shown title does not move,
                // and the roster's lastActivityAt (#5728): a tool result whose call the tracker does not hold moves it alone.
                // TurnStartedAt (the roster's turn.startedAt) and AnsweredAt (its lastProgressAt) are checked too: a client's own JSON
                // cannot tell a time that moved alone, and the publisher must still be woken for it (#7589 review).
                // BackgroundUnaged too: the last aged-out shell ending moves it alone, and the stuck-turn quiet timer reads it (#8174 review).
                if (entry.ListForm?.AnsweredAt != shown.AnsweredAt || entry.ListForm?.NamedTitle != shown.NamedTitle
                    || entry.ListForm?.LastActivityAt != shown.LastActivityAt || entry.ListForm?.TurnStartedAt != shown.TurnStartedAt
                    || entry.Unbudgeted?.BackgroundUnaged != shown.BackgroundUnaged)
                {
                    rosterMoved = entry.ListForm?.NamedTitle != shown.NamedTitle || entry.ListForm?.LastActivityAt != shown.LastActivityAt
                        || entry.ListForm?.AnsweredAt != shown.AnsweredAt || entry.ListForm?.TurnStartedAt != shown.TurnStartedAt;
                    entry.GetForm = getForm;
                    entry.ListForm = listForm;
                    entry.Unbudgeted = shown;
                }
                // Only what Fit trimmed changed: no client is sent anything new, so no revision and
                // no upsert (each up to 40 KiB, a byte-identical repeat; found in review). Kept for
                // GetUnbudgeted, and said to its readers below.
                if (unbudgetedJson != entry.UnbudgetedJson)
                {
                    entry.Unbudgeted = shown;
                    entry.UnbudgetedJson = unbudgetedJson;
                    unbudgetedMoved = true;
                }
            }
            else
            {
                entry.GetForm = getForm;
                entry.ListForm = listForm;
                entry.Unbudgeted = shown;
                entry.UnbudgetedJson = unbudgetedJson;
                entry.Json = json;
                _entries[full.Id] = entry;
                _revision++;
                entry.Committed = _revision;
                entry.Pending ??= _revision;
                entry.Dirty = true;
                ScheduleEmit(entry);
                return;
            }
        }
        if (rosterMoved) { try { RosterOnlyChanged?.Invoke(); } catch (Exception) { } }
        if (!unbudgetedMoved || UnbudgetedChanged is not { } handlers) { return; }
        // Each on its own, as Changed's are: one that throws must not keep the rest from hearing.
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<string>>())
        {
            try { handler(this, full.Id); }
            catch (Exception) { }
        }
    }

    // At most one upsert per session per CoalesceInterval: the first change goes out at
    // once, later ones within the interval wait for its end and go out as one, carrying
    // the latest state.
    void ScheduleEmit(Entry entry)
    {
        var now = _time.GetUtcNow();
        if (entry.LastEmit is not { } last || now - last >= _options.CoalesceInterval)
        {
            Emit(entry, now);
            return;
        }
        entry.Timer ??= _time.CreateTimer(_ => OnTimer(entry), null, last + _options.CoalesceInterval - now, Timeout.InfiniteTimeSpan);
    }

    void OnTimer(Entry entry)
    {
        lock (_gate)
        {
            entry.Timer?.Dispose();
            entry.Timer = null;
            if (!entry.Dirty || !_entries.TryGetValue(entry.ListForm.Id, out var current) || current != entry) { return; }
            Emit(entry, _time.GetUtcNow());
        }
    }

    void Emit(Entry entry, DateTimeOffset now)
    {
        entry.Dirty = false;
        entry.Pending = null;
        entry.LastEmit = now;
        var session = entry.ListForm;
        var mark = Watermark();
        foreach (var s in _subscribers) { s.Channel.Writer.TryWrite(new SessionEvent(Events.SessionUpsert, session, mark)); }
        _changes.Writer.TryWrite(new SessionChange(SessionChangeKind.Upserted, session.Id, session, _revision));
    }

    // keepRow: a replaced generation's state goes, but its row stays until its successor's commit (Pass).
    void Remove(string id, bool keepRow = false)
    {
        lock (_gate)
        {
            if (!(keepRow ? _entries.TryGetValue(id, out var entry) : _entries.Remove(id, out entry))) { return; }
            _lastActivity = _time.GetTimestamp();
            _ending.Remove(id);
            _recovery.Remove(id);
            // Restore marks outlive the row: the recorder owns them (Unmark, undo, prune), so a dropped
            // and rediscovered session keeps its held boundary.
            _drivers?.Forget(id);
            entry.Timer?.Dispose();
            entry.Timer = null;
            entry.ExitWatch?.Dispose();
            (entry.ExitWatch, entry.Watched) = (null, null);
            if (keepRow) { return; }
            _revision++;
            var mark = Watermark();
            foreach (var s in _subscribers) { s.Channel.Writer.TryWrite(new SessionEvent(Events.SessionRemove, new SessionRemoved(id), mark)); }
            _changes.Writer.TryWrite(new SessionChange(SessionChangeKind.Removed, id, null, _revision));
        }
    }

    async Task DispatchAsync()
    {
        await foreach (var change in _changes.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (Changed is not { } handlers) { continue; }
            // Each handler on its own: one that throws must not keep the handlers after it
            // (or later changes) from being heard.
            foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<SessionChange>>())
            {
                try { handler(this, change); }
                catch (Exception) { }
            }
        }
    }

    void StartWatchers()
    {
        Watch(Path.Combine(_options.CopilotHome, "session-state"), recursive: true);
        Watch(Path.Combine(_options.ClaudeHome, "projects"), recursive: true);
        Watch(Path.Combine(_options.ClaudeHome, "sessions"), recursive: false);
        Watch(Path.Combine(_options.CodexHome, "sessions"), recursive: true);
        Watch(Path.Combine(_options.CodexHome, "thread-writer-locks"), recursive: false);
        foreach (var root in _options.ClaudeRegistrationRoots.Concat(_options.CodexRegistrationRoots)) { Watch(root, recursive: false); }
    }

    // A watcher only shortens the wait. It may miss events (buffer overflow, network
    // drives, inotify limits), which polling catches, so its failures are ignored.
    void Watch(string directory, bool recursive)
    {
        if (!Directory.Exists(directory)) { return; }
        try
        {
            var watcher = new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = recursive,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Changed += OnFileEvent;
            watcher.Created += OnFileEvent;
            watcher.Deleted += OnFileEvent;
            watcher.Renamed += OnFileEvent;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            lock (_gate) { _watchers.Add(watcher); }
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException) { }
    }

    // A lost event (buffer overflow) asks for discovery at once, which also resets the settled backoff.
    void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _discoverRequested = true;
        Wake(activity: true);
    }

    void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        // A transcript can be the first evidence of a newly started session.
        lock (_gate) { if (_entries.Count == 0) { _discoverRequested = true; } }
        // Appends to a transcript need only a re-read; anything else (a lock appearing, a
        // registration written, a folder made) can mean a session started or ended.
        if (!e.FullPath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) { _discoverRequested = true; }
        else
        {
            // Raised on the watcher's thread; a handler that throws must not stop the wake.
            try { TranscriptWritten?.Invoke(e.FullPath); }
            catch (Exception) { }
        }
        Wake(activity: true);
    }

    // A transcript (a .jsonl under the agents' folders) was written to, as the file watcher heard
    // it, with its full path: a delivery confirming a prompt looks again at once (TranscriptWrites).
    // Never raised without UseFileSystemWatcher, and a watcher can miss writes.
    public event Action<string>? TranscriptWritten;

    public async ValueTask DisposeAsync()
    {
        if (_drivers is not null) { _drivers.Changed -= OnDriverChanged; }
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null) { await _loop.ConfigureAwait(false); }
        List<SessionSubscription> subscribers;
        lock (_gate)
        {
            foreach (var w in _watchers) { w.Dispose(); }
            _watchers.Clear();
            foreach (var e in _entries.Values) { e.Timer?.Dispose(); e.Timer = null; e.ExitWatch?.Dispose(); e.ExitWatch = null; }
            subscribers = [.. _subscribers];
        }
        foreach (var s in subscribers) { s.Dispose(); }
        _changes.Writer.TryComplete();
        await _dispatch.ConfigureAwait(false);
        _assistantJournal?.Dispose();
        _stop.Dispose();
        _pass.Dispose();
    }
}

// A restored session's mark (#780), and how many prompts its transcript held when the mark was first
// shown: Continue goes once there is one more.
sealed class RestoreMarkState(SessionRestored mark)
{
    // As the recorder gave it; Mark loses midTurn and Continue once a turn starts.
    public SessionRestored Given { get; } = mark;
    public SessionRestored Mark { get; set; } = mark;
    // The badge (Session.restored): false once the recorder has taken it away. The boundary stays.
    public bool Shown { get; set; } = true;
    public int? Prompts { get; set; }
    // A person has acted on this restore (a prompt since it, or a turn started after it): a crash
    // restore no longer makes the session needsYou.
    public bool Acted { get; set; }
    // The interrupted run's questions as an earlier host run found them, given with a boundary it
    // kept; and as this run found them, once read with the boundary (SessionState.Known, Interrupted).
    public IReadOnlySet<string>? Known { get; set; }
    public IReadOnlyList<string>? Interrupted { get; set; }
}
