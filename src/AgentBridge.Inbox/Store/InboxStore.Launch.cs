namespace AgentBridge.Inbox.Store;

// Starting while Keeper is null; registered once an authenticated keeper identity is committed for the row's current nonce. Session: the
// session that keeper named (keeper.session, L3), once named. Both live in the keeper column as "<identity> <session>", inside its
// MaxNameBytes bound, so no schema change and no new rows (BootstrapDb unchanged); an identity never holds a space. Given up: an empty
// keeper column, which no identity can be (Register refuses an empty one): a row still starting when a host restarted and its keeper never
// registered within the grace. The row stays, so the request never starts again; the person relaunches under a new request.
// Suspended ("* <session>"): an app update stopped the keeper between turns, and the session is kept for a new keeper to load (Resume, then
// Register at the new nonce). Resume failed ("! <session>"): that load failed; the session stays the launch's and is not loaded again.
// Loading ("<identity>+ <session>"): the keeper registered on a suspended row and is loading the session; its keeper.session for that session
// commits it ("<identity> <session>"), so a row is only ever named by a keeper that loaded it (headless resume, Dec 15).
public sealed record LaunchRow(Guid Nonce, string? Keeper, DateTimeOffset StartedAt, string? Session = null)
{
    public const string GiveUpCode = "given-up", SuspendedCode = "suspended", ResumeFailedCode = "resume-failed";
    internal const string SuspendedMark = "*", FailedMark = "!", LoadingMark = "+";
    public bool Registered => Keeper is { Length: > 0 } and not (SuspendedMark or FailedMark);
    // Registered on a suspended row, its session not yet loaded and named (keeper.session).
    public bool Loading => Registered && Keeper!.EndsWith(LoadingMark, StringComparison.Ordinal);
    // The registered keeper's identity, without the loading mark.
    public string? Identity => !Registered ? null : Loading ? Keeper![..^LoadingMark.Length] : Keeper;
    public bool GivenUp => Keeper is "";
    public bool Suspended => Keeper is SuspendedMark;
    public bool ResumeFailed => Keeper is FailedMark;

    internal static LaunchRow Read(Guid nonce, string? column, DateTimeOffset started) => column?.Split(' ', 2) is [var keeper, var session]
        ? new(nonce, keeper, started, session) : new(nonce, column, started);
}

// f2 launch-once rows (§7.6, `launches`): one per request ID, never a second start. Rows are kept (no GC yet); MaxLaunches bounds them and
// BootstrapDb charges them.
public sealed partial class InboxStore
{
    internal const int MaxLaunches = 128;

    public LaunchRow? Launch(Guid requestId) => Rows("SELECT nonce, keeper, started FROM launches WHERE request = $0",
        r => LaunchRow.Read(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetString(1), new DateTimeOffset(r.GetInt64(2), TimeSpan.Zero)), requestId).SingleOrDefault();

    // The launch whose keeper named this session, if any.
    public Guid? LaunchOf(string session) => Guid.TryParseExact(session, "D", out var id) && id.ToString("D") == session
        ? Rows("SELECT request FROM launches WHERE keeper LIKE '% ' || $0", r => (Guid?)r.GetGuid(0), session).SingleOrDefault() : null;

    // L3 (keeper.session): the registered keeper of a request names its session. In one transaction the session's input becomes inbox-owned
    // (the r-0 sessions gate) and the launch row records the session, so the same keeper naming the same session again, after a host restart
    // too, is acked again while the session is still inbox-owned, and nothing else may claim it. A session one launch named stays that
    // launch's, also once its ownership is released (an end, or a move back to the console): a late replay is refused, never re-owned, and
    // no other launch names it, so LaunchOf finds one launch at most.
    public string? NameSession(Guid requestId, string keeper, string session)
    {
        if (!Guid.TryParseExact(session, "D", out var id) || id.ToString("D") != session) { return "bad-session"; }
        if (keeper.Contains(' ') || !Fits($"{keeper} {session}", MaxNameBytes)) { return "invalid-keeper"; }
        return Progress(() =>
        {
            using var t = Begin();
            if (Launch(requestId) is not { } row) { return "unknown-request"; }
            if (row.GivenUp) { return LaunchRow.GiveUpCode; }
            if (row.Suspended) { return LaunchRow.SuspendedCode; }
            if (row.ResumeFailed) { return LaunchRow.ResumeFailedCode; }
            if (row.Keeper is null) { return "not-registered"; }
            if (row.Identity != keeper) { return "wrong-keeper"; }
            if (row.Session is { } named)
            {
                if (named != session) { return "session-named"; }
                if (OwnerOf(session) != InputOwner.Inbox) { return "session-released"; }
                // A loading keeper names the session it loaded: the row is committed, and named from then on.
                if (row.Loading)
                {
                    Exec("UPDATE launches SET keeper = $1 WHERE request = $0 AND keeper = $2", requestId, $"{keeper} {session}", $"{row.Keeper} {session}");
                    Commit();
                }
                return (string?)null;
            }
            if (OwnerOf(session) == InputOwner.Inbox) { return "session-owned"; }
            if (Scalar<long>("SELECT count(*) FROM launches WHERE keeper LIKE '% ' || $0", session) > 0) { return "session-named-elsewhere"; }
            if (Scalar<long>("SELECT count(*) FROM sessions") >= MaxOwnedSessions) { return "backpressure: sessions"; }
            Exec("INSERT INTO sessions VALUES($0, $1)", session, clock().UtcTicks);
            Exec("UPDATE launches SET keeper = $1 WHERE request = $0 AND keeper = $2", requestId, $"{keeper} {session}", keeper);
            Commit();
            return (string?)null;
        });
    }

    public IReadOnlyList<(Guid Request, LaunchRow Row)> StartingLaunches() => Rows("SELECT request, nonce, started FROM launches WHERE keeper IS NULL",
        r => (r.GetGuid(0), new LaunchRow(r.GetGuid(1), null, new DateTimeOffset(r.GetInt64(2), TimeSpan.Zero))));

    // Persists `starting(request, nonce)` before any spawn; a known request keeps its row and nonce.
    public string? BeginLaunch(Guid requestId, Guid nonce) => Progress(() =>
    {
        using var t = Begin();
        if (Scalar<long>("SELECT count(*) FROM launches WHERE request = $0", requestId) > 0) { return "known-request"; }
        if (Scalar<long>("SELECT count(*) FROM launches") >= MaxLaunches) { return "backpressure: launches"; }
        // New custody, like an admission: it leaves the completion headroom above the admission threshold to accepted work (§4).
        if (Measure().Wal + LaunchWal > limits.WalBackpressure) { retry.Change(0, Timeout.Infinite); return "backpressure: wal"; }
        Exec("INSERT INTO launches VALUES($0, $1, NULL, $2)", requestId, nonce, clock().UtcTicks);
        Commit();
        return (string?)null;
    });

    // Registration compare-and-set: an unregistered row with this nonce commits the keeper identity before the caller acks. A registered row
    // acks again only for the same nonce and identity; a replaced nonce or another identity is refused. A suspended row at this nonce (its
    // Resume's) takes the new keeper with the session it keeps, so that keeper's keeper.session for it is acked again.
    public string? Register(Guid requestId, Guid nonce, string keeper)
    {
        // The row joins the keeper and its session with a space (NameSession), so an identity with one is never registered, nor a state mark.
        if (string.IsNullOrEmpty(keeper) || keeper.Contains(' ') || keeper is LaunchRow.SuspendedMark or LaunchRow.FailedMark
            || keeper.EndsWith(LaunchRow.LoadingMark, StringComparison.Ordinal) || !Fits(keeper + LaunchRow.LoadingMark, MaxNameBytes)) { return "invalid-keeper"; }
        return Progress(() =>
        {
            using var t = Begin();
            if (Launch(requestId) is not { } row) { return "unknown-request"; }
            if (row.GivenUp) { return LaunchRow.GiveUpCode; }
            if (row.Nonce != nonce) { return "stale-nonce"; }
            if (row.ResumeFailed) { return LaunchRow.ResumeFailedCode; }
            if (row.Suspended)
            {
                if (!Fits($"{keeper}{LaunchRow.LoadingMark} {row.Session}", MaxNameBytes)) { return "invalid-keeper"; }
                Exec("UPDATE launches SET keeper = $1 WHERE request = $0 AND keeper = $2", requestId, $"{keeper}{LaunchRow.LoadingMark} {row.Session}", $"{LaunchRow.SuspendedMark} {row.Session}");
                Commit();
                return (string?)null;
            }
            if (row.Keeper is not null) { return row.Identity == keeper ? null : "wrong-keeper"; }
            Exec("UPDATE launches SET keeper = $1 WHERE request = $0 AND keeper IS NULL", requestId, keeper);
            Commit();
            Fault?.Invoke("after-register");
            return (string?)null;
        });
    }

    // Replaces the nonce of a still-starting, unregistered row; false means a registration (or another replacement) won.
    public bool ReplaceNonce(Guid requestId, Guid old, Guid fresh) => Progress(() =>
    {
        using var t = Begin();
        if (Exec("UPDATE launches SET nonce = $2 WHERE request = $0 AND nonce = $1 AND keeper IS NULL", requestId, old, fresh) != 1) { return false; }
        Commit();
        Fault?.Invoke("after-replace");
        return true;
    });

    // Gives up a still-starting, unregistered row at this nonce (the keeper reconnect, NATIVE Dec 14: a host restart lost the spawn
    // parameters, which are never persisted); false means a registration, a replacement or an earlier give-up won.
    public bool GiveUpStarting(Guid requestId, Guid nonce) => Progress(() =>
    {
        using var t = Begin();
        if (Exec("UPDATE launches SET keeper = '' WHERE request = $0 AND nonce = $1 AND keeper IS NULL", requestId, nonce) != 1) { return false; }
        Commit();
        Fault?.Invoke("after-give-up");
        return true;
    });

    // An app update suspends a registered keeper whose session is named (between turns: the caller asks the keeper first). The nonce turns
    // over, so the stopping keeper never registers again; the session stays inbox-owned, and what arrives for it waits for the resume.
    public bool Suspend(Guid requestId, string keeper) => Progress(() =>
    {
        using var t = Begin();
        if (Launch(requestId) is not { Registered: true, Loading: false, Session: { } session } row || row.Keeper != keeper) { return false; }
        Exec("UPDATE launches SET keeper = $1, nonce = $2 WHERE request = $0 AND keeper = $3", requestId, $"{LaunchRow.SuspendedMark} {session}", Guid.NewGuid(),
            $"{keeper} {session}");
        Commit();
        return true;
    });

    public IReadOnlyList<(Guid Request, string Session)> SuspendedLaunches() => Rows($"SELECT request, keeper FROM launches WHERE keeper LIKE '{LaunchRow.SuspendedMark} %'",
        r => (r.GetGuid(0), r.GetString(1)[(LaunchRow.SuspendedMark.Length + 1)..]));

    // Convert to headless: a typed session (its console still running, between turns) becomes a launch born suspended at this nonce, its
    // input inbox-owned, in one transaction. The caller then stops the console and resumes the row like an update's (Resume, then the new
    // keeper's Register). Refused when any launch named the session or it is inbox-owned already, so one session has one launch at most.
    public string? Adopt(Guid requestId, Guid nonce, string session)
    {
        if (!Guid.TryParseExact(session, "D", out var id) || id.ToString("D") != session) { return "bad-session"; }
        return Progress(() =>
        {
            using var t = Begin();
            if (Scalar<long>("SELECT count(*) FROM launches WHERE request = $0", requestId) > 0) { return "known-request"; }
            if (Scalar<long>("SELECT count(*) FROM launches WHERE keeper LIKE '% ' || $0", session) > 0) { return "session-named-elsewhere"; }
            if (OwnerOf(session) == InputOwner.Inbox) { return "session-owned"; }
            if (Scalar<long>("SELECT count(*) FROM launches") >= MaxLaunches) { return "backpressure: launches"; }
            if (Scalar<long>("SELECT count(*) FROM sessions") >= MaxOwnedSessions) { return "backpressure: sessions"; }
            if (Measure().Wal + LaunchWal > limits.WalBackpressure) { retry.Change(0, Timeout.Infinite); return "backpressure: wal"; }
            Exec("INSERT INTO launches VALUES($0, $1, $2, $3)", requestId, nonce, $"{LaunchRow.SuspendedMark} {session}", clock().UtcTicks);
            Exec("INSERT INTO sessions VALUES($0, $1)", session, clock().UtcTicks);
            Commit();
            return (string?)null;
        });
    }

    // The console did not stop: an adopted row still at its adopt nonce (never resumed) is given up, and the session's input is the console's
    // again. The request never starts; converting again takes a new request. False once a resume turned the nonce over, or another state won.
    public bool Unadopt(Guid requestId, Guid nonce) => Progress(() =>
    {
        using var t = Begin();
        if (Launch(requestId) is not { Suspended: true, Session: { } session } row || row.Nonce != nonce) { return false; }
        Exec("UPDATE launches SET keeper = '' WHERE request = $0 AND nonce = $1", requestId, nonce);
        Exec("DELETE FROM sessions WHERE session = $0", session);
        Commit();
        return true;
    });

    // Before a suspended row's keeper is spawned again: the nonce that keeper is given (only it can register). False when the row is not suspended.
    public bool Resume(Guid requestId, Guid fresh) => Progress(() =>
    {
        using var t = Begin();
        if (Exec($"UPDATE launches SET nonce = $1 WHERE request = $0 AND keeper LIKE '{LaunchRow.SuspendedMark} %'", requestId, fresh) != 1) { return false; }
        Commit();
        return true;
    });

    // Headless resume (ruling A, Eng's conditions, Dec 15): an ended headless session moves to a new launch, born suspended at this nonce, so
    // only the keeper spawned with it registers and its keeper.session must name this same session (Register keeps it; NameSession refuses any
    // other). One transaction, a compare-and-set on the source row exactly as the caller read it (`from`: its keeper column, which the caller
    // proved holds no live keeper): the source is given up, so a late keeper of it is refused and one launch names the session at most; the
    // input stays inbox-owned throughout, so no console takes it. A replay of the same request is "known-request" (the caller turns its nonce
    // over with Resume). Refusals are named: a session no launch named (a typed one: adopt it instead), one released to the console, a source
    // marked resume-failed, or a source that changed meanwhile.
    public string? ResumeEnded(Guid requestId, Guid nonce, string session, Guid fromRequest, string from)
    {
        if (!Guid.TryParseExact(session, "D", out var id) || id.ToString("D") != session) { return "bad-session"; }
        return Progress(() =>
        {
            using var t = Begin();
            if (Scalar<long>("SELECT count(*) FROM launches WHERE request = $0", requestId) > 0) { return "known-request"; }
            if (LaunchOf(session) is not { } source) { return "not-headless"; }
            if (OwnerOf(session) != InputOwner.Inbox) { return "session-released"; }
            if (Launch(source) is not { } row || source != fromRequest || row.Keeper is null || $"{row.Keeper} {session}" != from) { return "stale-source"; }
            if (row.ResumeFailed) { return LaunchRow.ResumeFailedCode; }
            if (Scalar<long>("SELECT count(*) FROM launches") >= MaxLaunches) { return "backpressure: launches"; }
            if (Measure().Wal + LaunchWal > limits.WalBackpressure) { retry.Change(0, Timeout.Infinite); return "backpressure: wal"; }
            if (Exec("UPDATE launches SET keeper = '' WHERE request = $0 AND keeper = $1", source, from) != 1) { return "stale-source"; }
            Exec("INSERT INTO launches VALUES($0, $1, $2, $3)", requestId, nonce, $"{LaunchRow.SuspendedMark} {session}", clock().UtcTicks);
            Commit();
            Fault?.Invoke("after-resume-ended");
            return (string?)null;
        });
    }

    // A loading keeper (registered on a suspended row) found gone before naming its session: marked failed only while the row still holds
    // exactly that loading keeper, so a keeper that named its session meanwhile is never taken for one that could not load it.
    public bool FailLoading(Guid requestId, string identity)
    {
        if (string.IsNullOrEmpty(identity) || identity.Contains(' ')) { return false; }
        return Progress(() =>
        {
            using var t = Begin();
            if (Launch(requestId) is not { Loading: true, Session: { } session } row || row.Identity != identity) { return false; }
            if (Exec("UPDATE launches SET keeper = $1 WHERE request = $0 AND keeper = $2", requestId, $"{LaunchRow.FailedMark} {session}", $"{row.Keeper} {session}") != 1) { return false; }
            Commit();
            return true;
        });
    }

    // The resumed keeper could not load its session (or never registered): the row keeps the session, marked failed, so it is not loaded again.
    // From the resume's nonce only, suspended or registered by that resume's keeper; false when another state won.
    public bool FailResume(Guid requestId, Guid nonce) => Progress(() =>
    {
        using var t = Begin();
        if (Launch(requestId) is not { Session: { } session } row || row.Nonce != nonce || row.ResumeFailed || row.GivenUp) { return false; }
        Exec("UPDATE launches SET keeper = $1 WHERE request = $0 AND nonce = $2", requestId, $"{LaunchRow.FailedMark} {session}", nonce);
        Commit();
        return true;
    });
}
