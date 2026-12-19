using AgentBridge.Inbox.Launch;

namespace AgentBridge.Host;

// #8439 (part of #8397): a headless session's keeper is its own process, started from a runtime copy outside the installation, so it
// outlives every update and runs the release that started it for ever. On Dec 18 keepers one release behind their host were still
// running hours later, and every turn found never to end was on one of them: no fix to keeper or adapter code reached a session that
// was already running. Here the host puts that right itself: a connected keeper that runs another release than the host's (or one it
// could not read) is ended and its session resumed under a keeper of this release, by the suspend and resume an update already uses.
//
// When. At its next idle moment: no turn open by its own report over its present connection (never by its silence), and, in the very
// transaction that suspends it, nothing in its hands by the store's reading (InboxStore.SuspendQuiet). A session's questions are asked
// inside a turn and close with it, so no turn is also no open question. One at a time on a host, a refresh under way finished before
// the next begins and Spacing apart, so a machine of many sessions never restarts them together; not within Settle of the keeper's
// (re)connection; never while the host is stopping or an update's stop is under way. A keeper that never goes idle is refreshed anyway
// Limit after it registered with this host, over its turn, and what was cut is said.
//
// What cannot be lost. Suspended, no claim is made for the session (InboxStore.Transition), so mail that arrives during a refresh waits
// queued and is handed over once by the keeper that resumes it. A prompt a keeper holds behind an open turn is withdrawn with proven no
// effect when the keeper ends as asked, and goes once more. A keeper is never ended by its pid here: a held prompt is journaled as
// submitting for as long as it is held, so after a kill it stays reconciling and is never delivered (KeeperJournal), and a killed
// keeper can leave its runtime running for a new keeper to load the session beside. One that does not end when asked is left
// running, said, and asked again with a growing wait; its session is resumed only once that process (pid and start time) is gone.
// A turn's id is not what a refresh is known by (ids start again in every keeper): the keeper process is.
//
// A resume that does not come up is said and tried again with a backoff, for as long as the row stays suspended: never marked failed,
// never tight, and no other keeper is refreshed meanwhile, so a resume that cannot work on this machine stops at one session.
public sealed class KeeperRefresh(HeadlessLauncher headless, Func<Guid, CancellationToken, Task<string?>> resume, Func<DateTimeOffset> clock, Action<string> log)
{
    public const string Code = "[keeper-refresh]", FailedCode = "[keeper-refresh-failed]";
    // A keeper that never goes idle is refreshed over its turn this long after it registered with this host.
    public static readonly TimeSpan NeverIdleLimit = TimeSpan.FromMinutes(30);

    public TimeSpan Limit { get; init; } = NeverIdleLimit;
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan Spacing { get; init; } = TimeSpan.FromSeconds(10);
    // How long a keeper asked to end has to exit before a person is told it has not, and it is asked again (then with FirstRetry's backoff).
    public TimeSpan EndWait { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan FirstRetry { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan LongestRetry { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan Every { get; init; } = TimeSpan.FromSeconds(5);
    // The person's switch (agents.headless.refreshKeepers): off, no refresh begins; one under way is still finished.
    public Func<bool> Enabled { get; init; } = () => true;
    public Func<bool> Stopping { get; init; } = () => false;
    // What a person must hear (session, in the host's words): a session restarted over its turn, and a resume that has not come up.
    public Action<string, string>? Said { get; set; }

    sealed class Under(Guid request, string session, KeeperProcess old, string was, string? cut, int held)
    {
        public Guid Request => request;
        public string Session => session;
        public KeeperProcess Old => old;
        public string Was => was;
        public string? Cut => cut;
        public int Held => held;
        public bool Over, Stuck;
        public int Tries, Asked;
        public DateTimeOffset EndBy, NextTry;
    }

    Under? under;
    DateTimeOffset next;
    readonly HashSet<Guid> unresumable = [];

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                try { await PassAsync(ct); }
                catch (Exception e) when (e is not OutOfMemoryException && !ct.IsCancellationRequested) { log($"{Code} a pass failed ({e.GetType().Name}); the next one runs in {Every.TotalSeconds:0} s"); }
                await Task.Delay(Every, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    // One look: the refresh under way is moved on, or one keeper's is begun. Nothing is remembered but the one under way; everything
    // else is read again each time from the keepers connected now and the store.
    public async Task PassAsync(CancellationToken ct)
    {
        if (Stopping() || headless.UpdateStopping) { return; }
        if (under is { } going) { await ContinueAsync(going, ct); return; }
        var now = clock();
        if (!Enabled() || now < next) { return; }
        foreach (var (request, session, keeper) in headless.OlderKeepers().OrderBy(k => k.Keeper.Since).ThenBy(k => k.Request))
        {
            if (now - keeper.At < Settle) { continue; }
            var forced = now - keeper.Since >= Limit;
            var idle = headless.Channels.InTurn(request) == false;
            if (!idle && !forced) { continue; }
            // A launch made before spawn settings were kept cannot be resumed, so its keeper is never ended for this: said once.
            if (!headless.Resumable(request, session))
            {
                if (unresumable.Add(request)) { log($"{Code} session {Short(session)}: its keeper runs release {keeper.Release ?? "unknown"} and cannot be refreshed (its launch settings were not kept); it runs on as it is"); }
                continue;
            }
            var turn = headless.Channels.Reported(request);
            // Idle by its report is tried quiet first: the store has the last word, in the transaction that suspends it. Past the limit, over its turn.
            var old = idle ? await headless.SuspendForRefreshAsync(request, keeper.Keeper, quiet: true) : null;
            var over = old is null && forced;
            if (over) { old = await headless.SuspendForRefreshAsync(request, keeper.Keeper, quiet: false); }
            if (old is null) { continue; }
            under = new(request, session, old, keeper.Release ?? "an unknown release", over ? turn?.Turn : null, over ? turn?.Held ?? 0 : 0) { Over = over, EndBy = now + EndWait };
            log($"{Code} session {Short(session)}: its keeper (pid {old.Pid}) runs {under.Was}, this host {headless.Release}; "
                + (over ? $"it has not gone idle in {Limit.TotalMinutes:0} min, so it is ended over {(turn is null ? "what it is doing" : $"its turn {turn.Turn}")}" : "it is idle and is ended")
                + ", and the session is resumed under a new keeper");
            await ContinueAsync(under, ct);
            return;
        }
    }

    async Task ContinueAsync(Under u, CancellationToken ct)
    {
        var now = clock();
        // A keeper holds its session's drain until it exits, so nothing is resumed beside it.
        if (headless.Running(u.Old))
        {
            if (now < u.EndBy) { return; }
            // Never ended by its pid (above): asked again, the wait growing, and said once.
            u.EndBy = now + Backoff(++u.Asked);
            var reached = await headless.AskToEndAsync(u.Request);
            var stuck = $"its keeper (pid {u.Old.Pid}) was asked to end so the session could run release {headless.Release}, and has not exited; it is left running and asked again ({(reached ? "asked" : "not reached")}, next in {(u.EndBy - now).TotalSeconds:0} s). The session is resumed once it has exited, and its messages wait meanwhile";
            if (!u.Stuck) { u.Stuck = true; Say(u, FailedCode, stuck); } else { log($"{FailedCode} session {Short(u.Session)}: {stuck}"); }
            return;
        }
        // Resumed or ended some other way meanwhile (from Launch, by the next host's start): nothing is left to do here.
        if (!headless.AwaitsResume(u.Request)) { Done(u, null); return; }
        if (now < u.NextTry) { return; }
        string? failed;
        try { failed = await resume(u.Request, ct); }
        catch (Exception e) when (e is not OutOfMemoryException && !ct.IsCancellationRequested) { failed = $"its resume stopped ({e.GetType().Name})"; }
        if (failed is null)
        {
            Done(u, !u.Over ? $"it was idle; its keeper ran {u.Was} and was ended, and the session was resumed under a keeper of release {headless.Release}"
                : $"it was restarted to run release {headless.Release}: its keeper ran {u.Was} and had not gone idle in {Limit.TotalMinutes:0} min. "
                    + (u.Cut is null ? "What it was doing was cut" : $"Its turn {u.Cut} was cut, and that turn's outcome is unknown")
                    + (u.Held == 0 ? "" : $"; the {u.Held} message(s) held behind that turn go to the resumed session")
                    + ". The session was resumed and takes new messages");
            return;
        }
        u.Tries++;
        var wait = Backoff(u.Tries);
        u.NextTry = clock() + wait;
        var what = $"its keeper was ended so it could run release {headless.Release}, and the session has not come back ({failed}; try {u.Tries}); it is tried again in {wait.TotalSeconds:0} s, and its messages wait meanwhile";
        // Every failure is logged; a person is told at the first, and the notice of its return closes it.
        if (u.Tries == 1) { Say(u, FailedCode, what); } else { log($"{FailedCode} session {Short(u.Session)}: {what}"); }
    }

    void Done(Under u, string? what)
    {
        headless.Refreshed(u.Request);
        (under, next) = (null, clock() + Spacing);
        if (what is null) { log($"{Code} session {Short(u.Session)}: it no longer waits for this refresh's resume (resumed or ended otherwise)"); return; }
        if (u.Tries > 0) { what += $" (after {u.Tries} failed {(u.Tries == 1 ? "try" : "tries")})"; }
        // An idle refresh interrupts nothing, so it is only logged.
        if (u.Over || u.Tries > 0 || u.Stuck) { Say(u, Code, what); } else { log($"{Code} session {Short(u.Session)}: {what}"); }
    }

    void Say(Under u, string code, string what)
    {
        log($"{code} session {Short(u.Session)}: {what}");
        try { Said?.Invoke(u.Session, what); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"{Code} session {Short(u.Session)}: its notice could not be sent ({e.GetType().Name})"); }
    }

    TimeSpan Backoff(int tries) => TimeSpan.FromTicks(Math.Min(LongestRetry.Ticks, FirstRetry.Ticks * (1L << Math.Min(tries - 1, 20))));

    static string Short(string session) => session[..Math.Min(8, session.Length)];
}
