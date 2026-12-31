using Microsoft.Data.Sqlite;

namespace AgentBridge.Inbox.Store;

// Starting while Keeper is null; registered once an authenticated keeper identity is committed for the row's current nonce. Session: the
// session that keeper named (keeper.session, L3), once named. Both live in the keeper column as "<identity> <session>", inside its
// MaxNameBytes bound, so no schema change and no new rows (BootstrapDb unchanged); an identity never holds a space. Given up: an empty
// keeper column, which no identity can be (Register refuses an empty one): a row still starting when a host restarted and its keeper never
// registered within the grace. The row stays, so the request never starts again (until a full store prunes it, below); the person
// relaunches under a new request.
// Suspended ("* <session>"): an app update stopped the keeper between turns, and the session is kept for a new keeper to load (Resume, then
// Register at the new nonce). Resume failed ("! <session>"): that load failed; the session stays the launch's and is not loaded again.
// Loading ("+<identity> <session>"): a resumed keeper registered and has not yet confirmed its session loaded (its keeper.session); it is
// persisted, so after a host restart the row is neither reported running nor resumed again, and recovery fails it once its keeper is gone.
// Ended ("- <session>", #7791): its keeper is gone; the session is no longer inbox-owned and stays the launch's, so nothing re-owns it.
public sealed record LaunchRow(Guid Nonce, string? Keeper, DateTimeOffset StartedAt, string? Session = null, bool Loading = false)
{
    public const string GiveUpCode = "given-up", SuspendedCode = "suspended", ResumeFailedCode = "resume-failed", EndedCode = "ended";
    internal const string SuspendedMark = "*", FailedMark = "!", EndedMark = "-", LoadingMark = "+";
    public bool Registered => Keeper is { Length: > 0 } and not (SuspendedMark or FailedMark or EndedMark) && !Loading;
    public bool GivenUp => Keeper is "";
    public bool Suspended => Keeper is SuspendedMark;
    public bool ResumeFailed => Keeper is FailedMark;
    public bool Ended => Keeper is EndedMark;

    internal static LaunchRow Read(Guid nonce, string? column, DateTimeOffset started) => column?.Split(' ', 2) is [var keeper, var session]
        ? keeper.Length > 1 && keeper.StartsWith(LoadingMark, StringComparison.Ordinal)
            ? new(nonce, keeper[1..], started, session, Loading: true) : new(nonce, keeper, started, session)
        : new(nonce, column, started);
}

// The launch an ended headless session is adopted from (InboxStore.Adopt): its request and its keeper column ("<identity> <session>") as read.
public readonly record struct AdoptSource(Guid Request, string Keeper);
// A keeper suspended for a person's update (SuspendIdle): its row's keeper and nonce before, and the nonce it was suspended at.
public sealed record KeeperHold(Guid Request, string Keeper, string Session, Guid Nonce, Guid Held);

// f2 launch-once rows (§7.6, `launches`): one per request ID, never a second start. MaxLaunches bounds them and BootstrapDb charges them.
// A launch is never refused for this bookkeeping (owner, Dec 15): at the cap the oldest finished row (given up, or its named session no
// longer inbox-owned: ended, or moved back to the console) is pruned to make room. Only a store whose every row is live (starting,
// registered, suspended, or its session still inbox-owned) refuses.
public sealed partial class InboxStore
{
    internal const int MaxLaunches = 128;

    // What BeginLaunch would refuse a new request for now (its cap, or the WAL threshold for new custody), read without writing or waiting:
    // a caller with another way to start the session (a defaulted headless launch goes typed) chooses it before anything is persisted.
    public string? LaunchRoom()
    {
        using (new HostGate(host))
        lock (gate)
        {
            return Scalar<long>("SELECT count(*) FROM launches") >= MaxLaunches && Finished() is null ? "backpressure: launches"
                : Measure().Wal + LaunchWal > limits.WalBackpressure ? "backpressure: wal" : null;
        }
    }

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
            if (row.Ended) { return row.Session == session ? "session-released" : "session-named"; }
            if (row.Keeper is not { } registered) { return "not-registered"; }
            if (registered != keeper) { return "wrong-keeper"; }
            if (row.Session is { } named)
            {
                if (named != session) { return "session-named"; }
                if (OwnerOf(session) != InputOwner.Inbox) { return "session-released"; }
                // A resumed keeper's keeper.session confirms its load: the loading mark clears, and the row is registered again.
                if (row.Loading)
                {
                    Exec("UPDATE launches SET keeper = $1 WHERE request = $0 AND keeper = $2", requestId, $"{keeper} {session}", $"{LaunchRow.LoadingMark}{keeper} {session}");
                    Commit();
                }
                return null;
            }
            if (OwnerOf(session) == InputOwner.Inbox) { return "session-owned"; }
            if (Scalar<long>("SELECT count(*) FROM launches WHERE keeper LIKE '% ' || $0", session) > 0) { return "session-named-elsewhere"; }
            if (Scalar<long>("SELECT count(*) FROM sessions") >= MaxOwnedSessions) { return "backpressure: sessions"; }
            Exec("DELETE FROM ended WHERE session = $0", session);
            Exec("INSERT INTO sessions VALUES($0, $1)", session, clock().UtcTicks);
            Exec("UPDATE launches SET keeper = $1 WHERE request = $0 AND keeper = $2", requestId, $"{keeper} {session}", keeper);
            Commit();
            return (string?)null;
        });
    }

    // The oldest finished row, if any (by start, then request id). Read under the store's lock; at most MaxLaunches rows.
    Guid? Finished() => Rows("SELECT request, nonce, keeper, started FROM launches WHERE keeper IS NOT NULL ORDER BY started, request",
            r => (Request: r.GetGuid(0), Row: LaunchRow.Read(r.GetGuid(1), r.GetString(2), new DateTimeOffset(r.GetInt64(3), TimeSpan.Zero))))
        .Where(x => x.Row.GivenUp || x.Row is { Suspended: false, Session: { } session } && OwnerOf(session) != InputOwner.Inbox)
        .Select(x => (Guid?)x.Request).FirstOrDefault();

    // At the cap, prunes the oldest finished row (false when none is), in the caller's transaction.
    bool MakeRoom()
    {
        if (Scalar<long>("SELECT count(*) FROM launches") < MaxLaunches) { return true; }
        if (Finished() is not { } old) { return false; }
        // #8306: a pruned ended row still fences late appends (Admit); the memory is bounded like the rows it outlives.
        if (Launch(old) is { Ended: true, Session: { } gone })
        {
            Exec("INSERT OR IGNORE INTO ended VALUES($0, (SELECT coalesce(max(at), 0) + 1 FROM ended))", gone);
            Exec("DELETE FROM ended WHERE at <= (SELECT max(at) FROM ended) - $0", MaxLaunches);
        }
        Exec("DELETE FROM launches WHERE request = $0", old);
        return true;
    }

    public IReadOnlyList<(Guid Request, LaunchRow Row)> StartingLaunches() => Rows("SELECT request, nonce, started FROM launches WHERE keeper IS NULL",
        r => (r.GetGuid(0), new LaunchRow(r.GetGuid(1), null, new DateTimeOffset(r.GetInt64(2), TimeSpan.Zero))));

    // #8665: each registered keeper that named its session, as (request, keeper identity, session); discovery links the keeper's runtime by it.
    public IReadOnlyList<(Guid Request, string Keeper, string Session)> NamedKeepers() => [.. Rows("SELECT keeper, request FROM launches WHERE keeper LIKE '% %'",
            r => (Row: LaunchRow.Read(Guid.Empty, r.GetString(0), default), Request: r.GetGuid(1)))
        .Where(x => x.Row is { Registered: true, Keeper: not null, Session: not null }).Select(x => (x.Request, x.Row.Keeper!, x.Row.Session!))];

    // Persists `starting(request, nonce)` before any spawn; a known request keeps its row and nonce.
    public string? BeginLaunch(Guid requestId, Guid nonce) => Progress(() =>
    {
        using var t = Begin();
        if (Scalar<long>("SELECT count(*) FROM launches WHERE request = $0", requestId) > 0) { return "known-request"; }
        if (!MakeRoom()) { return "backpressure: launches"; }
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
        if (string.IsNullOrEmpty(keeper) || keeper.Contains(' ') || keeper is LaunchRow.SuspendedMark or LaunchRow.FailedMark or LaunchRow.EndedMark
            || keeper.StartsWith(LaunchRow.LoadingMark, StringComparison.Ordinal) || !Fits(keeper, MaxNameBytes)) { return "invalid-keeper"; }
        return Progress(() =>
        {
            using var t = Begin();
            if (Launch(requestId) is not { } row) { return "unknown-request"; }
            if (row.GivenUp) { return LaunchRow.GiveUpCode; }
            if (row.Nonce != nonce) { return "stale-nonce"; }
            if (row.ResumeFailed) { return LaunchRow.ResumeFailedCode; }
            if (row.Ended) { return LaunchRow.EndedCode; }
            if (row.Suspended)
            {
                if (!Fits($"{LaunchRow.LoadingMark}{keeper} {row.Session}", MaxNameBytes)) { return "invalid-keeper"; }
                Exec("UPDATE launches SET keeper = $1 WHERE request = $0 AND keeper = $2", requestId, $"{LaunchRow.LoadingMark}{keeper} {row.Session}",
                    $"{LaunchRow.SuspendedMark} {row.Session}");
                Commit();
                return (string?)null;
            }
            if (row.Keeper is { } registered) { return registered == keeper ? null : "wrong-keeper"; }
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

    // Gives up a still-starting, unregistered row at this nonce (the keeper reconnect, NATIVE Dec 14: after a host restart, the spawn
    // parameters are not used for a row that never registered); false means a registration, a replacement or an earlier give-up won.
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
    public bool Suspend(Guid requestId, string keeper) => Suspend(requestId, keeper, out _);

    // Suspended: the fresh nonce it was suspended at, which an Unsuspend must still find (a resume meanwhile turns it over).
    public bool Suspend(Guid requestId, string keeper, out Guid suspended)
    {
        var fresh = suspended = Guid.NewGuid();
        return Progress(() =>
        {
            using var t = Begin();
            if (Launch(requestId) is not { Registered: true, Session: { } session } row || row.Keeper != keeper) { return false; }
            Exec("UPDATE launches SET keeper = $1, nonce = $2 WHERE request = $0 AND keeper = $3", requestId, $"{LaunchRow.SuspendedMark} {session}", fresh,
                $"{keeper} {session}");
            Commit();
            return true;
        });
    }

    // A stuck turn's suspension undone because its keeper could not be asked to end (Eng R5): registered again to the same keeper at the nonce
    // it was registered with, so it goes on as before. False when the row is no longer that session's suspension (a resume, a give-up).
    public bool Unsuspend(Guid requestId, string keeper, Guid nonce, Guid suspended) => Progress(() =>
    {
        using var t = Begin();
        if (Launch(requestId) is not { Suspended: true, Session: { } session }) { return false; }
        if (Exec("UPDATE launches SET keeper = $1, nonce = $2 WHERE request = $0 AND keeper = $3 AND nonce = $4", requestId, $"{keeper} {session}", nonce,
            $"{LaunchRow.SuspendedMark} {session}", suspended) != 1) { return false; }
        Commit();
        return true;
    });

    // An app update's stop: every given keeper still registered to its named session is suspended in one transaction, or none is. Busy: the
    // first of those sessions with a turn in flight (a live dispatch claim, or an operation admitted to its runtime and not yet processed);
    // the update then waits. Once suspended no claim is made for the session (Transition), so no turn starts before its keeper ends. Each is
    // held as SuspendIdle holds it, so one whose keeper then finds a turn open (#9148) is given back (Unsuspend).
    // overTurns (owner, Dec 18: an update goes over a running turn): a turn in flight holds nothing back. Its receipt is left exactly as it
    // is, for the resumed keeper to reconcile; it is never settled or sent again here.
    public (string? Busy, IReadOnlyList<KeeperHold> Suspended) SuspendAll(IReadOnlyCollection<(Guid Request, string Keeper)> keepers, bool overTurns = false) => Progress(() =>
    {
        using var t = Begin();
        var named = keepers.Select(k => Launch(k.Request) is { Registered: true, Session: { } session } row && row.Keeper == k.Keeper
            ? new KeeperHold(k.Request, k.Keeper, session, row.Nonce, Guid.NewGuid()) : null).OfType<KeeperHold>().ToList();
        if (!overTurns && named.FirstOrDefault(k => InFlight(k.Session)) is { } busy) { return (busy.Session, (IReadOnlyList<KeeperHold>)[]); }
        foreach (var h in named)
        {
            Exec("UPDATE launches SET keeper = $1, nonce = $2 WHERE request = $0 AND keeper = $3", h.Request, $"{LaunchRow.SuspendedMark} {h.Session}", h.Held,
                $"{h.Keeper} {h.Session}");
        }
        Commit();
        return ((string?)null, (IReadOnlyList<KeeperHold>)named);
    });

    // #8864, a person's update waiting out turns: each given keeper registered to its named session and between turns is suspended now (so
    // no turn starts there) and the rest are named busy; called again until none is. Keepers dispatch on their own, so all-or-none might never
    // find every session idle at once. A hold given back (Unsuspend) restores the keeper at its old nonce.
    // #10714 (F2): one of between (its keeper says it is between turns) whose work in flight has not moved since stillSince is held as idle
    // and named Stale; its receipts are left exactly as they are.
    public (IReadOnlyList<string> Busy, IReadOnlyList<KeeperHold> Held, IReadOnlyList<string> Stale) SuspendIdle(IReadOnlyCollection<(Guid Request, string Keeper)> keepers,
        IReadOnlySet<string>? between = null, DateTimeOffset stillSince = default) => Progress(() =>
    {
        using var t = Begin();
        var (busy, held, stale) = (new List<string>(), new List<KeeperHold>(), new List<string>());
        foreach (var (request, keeper) in keepers)
        {
            if (Launch(request) is not { Registered: true, Session: { } session } row || row.Keeper != keeper) { continue; }
            if (InFlight(session))
            {
                if (between?.Contains(session) != true || InFlight(session, stillSince)) { busy.Add(session); continue; }
                stale.Add(session);
            }
            var hold = new KeeperHold(request, keeper, session, row.Nonce, Guid.NewGuid());
            Exec("UPDATE launches SET keeper = $1, nonce = $2 WHERE request = $0 AND keeper = $3", request, $"{LaunchRow.SuspendedMark} {session}", hold.Held,
                $"{keeper} {session}");
            held.Add(hold);
        }
        Commit();
        return ((IReadOnlyList<string>)busy, (IReadOnlyList<KeeperHold>)held, (IReadOnlyList<string>)stale);
    });

    // A hold given back while still exactly as taken (nothing resumed or gave it up meanwhile): false otherwise, and the row is left as it is.
    public bool Unsuspend(KeeperHold hold) => Progress(() =>
    {
        using var t = Begin();
        if (Exec("UPDATE launches SET keeper = $1, nonce = $2 WHERE request = $0 AND keeper = $3 AND nonce = $4", hold.Request, $"{hold.Keeper} {hold.Session}",
            hold.Nonce, $"{LaunchRow.SuspendedMark} {hold.Session}", hold.Held) != 1) { return false; }
        Commit();
        return true;
    });

    // movedSince (#10714): only work whose receipt last moved then or later (none recorded counts as moved).
    bool InFlight(string session, DateTimeOffset movedSince = default) => Scalar<long>("SELECT count(*) FROM receipts r JOIN operations o ON o.id = r.op WHERE o.session = $0 AND" +
        " ((r.state IN ($1, $2, $3) AND NOT (r.state = $1 AND r.reconciling = 0 AND IFNULL(r.reason, '') IN ($6, $8, $9, $10))" +
        " AND NOT (r.state = $2 AND r.reconciling = 0 AND IFNULL(r.reason, '') IN ($7, $8, $9)) AND IFNULL(r.reason, '') <> $11) OR (r.state = $4 AND r.reconciling = 1 AND r.reason = $5))" +
        " AND IFNULL((SELECT max(h.at) FROM receipt_history h WHERE h.op = r.op), $12) >= $12",
        session, (int)Contract.ReceiptState.ProviderAdmitted, (int)Contract.ReceiptState.RuntimeIngested, (int)Contract.ReceiptState.Applied,
        (int)Contract.ReceiptState.Queued, Host.InboxHost.Dispatching, Host.InboxHost.SteerSettled, Contract.Receipt.IdleSettled,
        Contract.Receipt.TurnSettled, Contract.Receipt.RuntimeGone, Contract.Receipt.SteerUnconfirmed, TurnClosedByHost, movedSince.UtcTicks) > 0;

    // The reason a receipt is marked with when the host itself closed the turn its runtime took it in (CloseTurnByHost).
    public const string TurnClosedByHost = "turn-closed-by-host:idle-unanswered";
    static readonly TimeSpan CloseSlack = TimeSpan.FromSeconds(5);

    // Keeper-turn-never-ends (Eng R5, Fable): the host closed the session's turn. What its runtime ingested or applied since the turn began
    // (keeper clock; CloseSlack) is ended, outcome unknown, marked with this reason, so nothing redispatches or re-sends it and it stops
    // holding an update; admitted, held, older, reconciling and final (LiveRow) receipts are untouched. The count marked.
    // The WAL it needs is reserved up front, one history row per receipt it marks, as EndSession does (#10271 review).
    public int CloseTurnByHost(string session, DateTimeOffset since) => CloseTurnByHost(ClosedByHost(session, since));

    static (string Where, object?[] Args) ClosedByHost(string session, DateTimeOffset since) =>
        (" FROM receipts r JOIN operations o ON o.id = r.op WHERE o.session = $0" +
            " AND r.state IN ($1, $2) AND r.reconciling = 0 AND (r.reason IS NULL OR r.reason <> $3) AND " + LiveRow() +
            " AND (SELECT min(h.at) FROM receipt_history h WHERE h.op = r.op AND h.state IN ($1, $2)) >= $4",
        [session, (int)Contract.ReceiptState.RuntimeIngested, (int)Contract.ReceiptState.Applied, TurnClosedByHost, (since - CloseSlack).UtcTicks]);

    int CloseTurnByHost((string Where, object?[] Args) q) => Progress(() =>
    {
        using var t = Begin();
        var open = Rows("SELECT r.op, r.state, r.revision" + q.Where,
            r => (Op: r.GetGuid(0), State: (Contract.ReceiptState)r.GetInt32(1), Revision: r.GetInt64(2)), q.Args);
        var closed = 0;
        foreach (var (op, state, revision) in open.Where(o => o.Revision + 1 < MaxRevisions)) // the last revision stays free for a terminal move
        {
            Record(op, new(state, false, TurnClosedByHost), revision + 1);
            closed++;
        }
        Commit();
        return closed;
    }, () => EndWalFor(Rows("SELECT count(*)" + q.Where, r => r.GetInt64(0), q.Args)[0]));

    // Transition: a dispatch claim (queued, made reconciling) on a session whose launch is suspended or failed to resume.
    bool ClaimHeld(Guid operationId) => Scalar<long>("SELECT count(*) FROM operations o JOIN launches l ON l.keeper IN ($1 || ' ' || o.session, $2 || ' ' || o.session)" +
        " WHERE o.id = $0", operationId, LaunchRow.SuspendedMark, LaunchRow.FailedMark) > 0;

    // #10374: mail a session has not been given yet, or a turn of it still running. A keeper an update gave back is held again only once
    // this is false, so the update's next try cannot deafen it again before its mail is read.
    public bool Undrained(string session)
    {
        lock (gate)
        {
            return InFlight(session) || Scalar<long>("SELECT count(*) FROM receipts r JOIN operations o ON o.id = r.op WHERE o.session = $0 AND r.state = $1",
                session, (int)Contract.ReceiptState.Queued) > 0;
        }
    }

    public IReadOnlyList<(Guid Request, string Session)> SuspendedLaunches() => Rows($"SELECT request, keeper FROM launches WHERE keeper LIKE '{LaunchRow.SuspendedMark} %'",
        r => (r.GetGuid(0), r.GetString(1)[(LaunchRow.SuspendedMark.Length + 1)..]));

    // #8257 review: each resume whose keeper registered but never confirmed its session loaded (its host may have restarted meanwhile).
    public IReadOnlyList<(Guid Request, LaunchRow Row)> LoadingLaunches() => [.. Rows($"SELECT request, nonce, keeper, started FROM launches WHERE keeper LIKE '{LaunchRow.LoadingMark}%'",
            r => (Request: r.GetGuid(0), Row: LaunchRow.Read(r.GetGuid(1), r.GetString(2), new DateTimeOffset(r.GetInt64(3), TimeSpan.Zero))))
        .Where(x => x.Row.Loading)];

    // #6230: the sessions a store's launches keep suspended or failed to resume, and (#8170 read) every session the inbox owns, held from
    // its keeper's Register until the end releases it, read like HasSessionRow (read-only by path, any account's store, nothing given up).
    // A store from before launches (user_version 1-2) keeps none, one before the ownership gate (3-4) only its launches' rows;
    // an unknown schema or anything unreadable throws.
    public static IReadOnlyList<string> SuspendedSessions(string file)
    {
        if (!File.Exists(file)) { throw new FileNotFoundException("no inbox store file", file); }
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA query_only=1";
        command.ExecuteNonQuery();
        command.CommandText = "PRAGMA user_version";
        var version = (long)command.ExecuteScalar()!;
        if (version is 1 or 2) { return []; }
        if (version is not (>= 3 and <= 6)) { throw new InvalidDataException($"Inbox store schema {version} is not supported."); }
        command.CommandText = $"SELECT keeper FROM launches WHERE keeper LIKE '{LaunchRow.SuspendedMark} %' OR keeper LIKE '{LaunchRow.FailedMark} %'";
        var found = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) { found.Add(reader.GetString(0)[2..]); }
        reader.Close();
        if (version >= 5)
        {
            command.CommandText = "SELECT session FROM sessions";
            using var owned = command.ExecuteReader();
            while (owned.Read()) { found.Add(owned.GetString(0)); }
        }
        return [.. found.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    // Convert to headless: a typed session, once its console has exited between turns, becomes a launch born suspended at this nonce, its
    // input inbox-owned, in one transaction. The caller then resumes the row like an update's (Resume, then the new keeper's Register).
    // Refused when any launch named the session or it is inbox-owned already, so one session has one launch at most.
    // from (headless resume of an ended headless session, ruling A): the session is already inbox-owned and named by from's launch, whose
    // keeper the caller proved gone. In the same transaction that launch is given up, compared with its keeper column exactly as the caller
    // read it, and the new row is born suspended with the session: one launch names it before and after, and the input never leaves the
    // inbox. A crash before the commit leaves the old row as it was (still resumable); after it, the new row holds the session.
    public string? Adopt(Guid requestId, Guid nonce, string session, AdoptSource? from = null, Func<string?>? holder = null)
    {
        if (!Guid.TryParseExact(session, "D", out var id) || id.ToString("D") != session) { return "bad-session"; }
        return Progress(() =>
        {
            using var t = Begin();
            if (Scalar<long>("SELECT count(*) FROM launches WHERE request = $0", requestId) > 0) { return "known-request"; }
            if (from is { } source)
            {
                if (OwnerOf(session) != InputOwner.Inbox) { return "session-released"; }
                // A suspended source (#10372 review): a reopen left unfinished, its keeper proven never started or gone by the caller.
                if (LaunchOf(session) != source.Request || Launch(source.Request) is not { Keeper: { } k, Session: { } named } row || !(row.Registered || row.Suspended)
                    || named != session || source.Keeper != $"{k} {named}")
                { return "stale-source"; }
            }
            else
            {
                if (Scalar<long>("SELECT count(*) FROM launches WHERE keeper LIKE '% ' || $0", session) > 0) { return "session-named-elsewhere"; }
                if (OwnerOf(session) == InputOwner.Inbox) { return "session-owned"; }
            }
            // At the cap, like BeginLaunch: the oldest finished row makes room (never from's, whose session is still inbox-owned).
            if (!MakeRoom()) { return "backpressure: launches"; }
            if (from is null && Scalar<long>("SELECT count(*) FROM sessions") >= MaxOwnedSessions) { return "backpressure: sessions"; }
            if (Measure().Wal + LaunchWal > limits.WalBackpressure) { retry.Change(0, Timeout.Infinite); return "backpressure: wal"; }
            // #8257 review: the session's holders read once more after every store wait, last before the handover commits; a refusal leaves
            // the source as it was and no row.
            if (holder?.Invoke() is { } held) { return held; }
            if (from is { } given && Exec("UPDATE launches SET keeper = '' WHERE request = $0 AND keeper = $1", given.Request, given.Keeper) != 1) { return "stale-source"; }
            Exec("INSERT INTO launches VALUES($0, $1, $2, $3)", requestId, nonce, $"{LaunchRow.SuspendedMark} {session}", clock().UtcTicks);
            Exec("DELETE FROM ended WHERE session = $0", session);
            if (from is null) { Exec("INSERT INTO sessions VALUES($0, $1)", session, clock().UtcTicks); }
            Fault?.Invoke("before-adopt-commit");
            Commit();
            Fault?.Invoke("after-adopt");
            return (string?)null;
        });
    }

    // Before a suspended row's keeper is spawned again: the nonce that keeper is given (only it can register). False when the row is not suspended.
    // holder (#8257 review): a replayed handover's holders read after the store wait; a refusal leaves the row suspended at its nonce.
    public string? Resume(Guid requestId, Guid fresh, Func<string?> holder) => Progress(() =>
    {
        using var t = Begin();
        if (Launch(requestId) is not { Suspended: true }) { return "not-suspended"; }
        if (holder() is { } held) { return held; }
        if (Exec($"UPDATE launches SET nonce = $1 WHERE request = $0 AND keeper LIKE '{LaunchRow.SuspendedMark} %'", requestId, fresh) != 1) { return "not-suspended"; }
        Commit();
        return (string?)null;
    });

    public bool Resume(Guid requestId, Guid fresh) => Progress(() =>
    {
        using var t = Begin();
        if (Exec($"UPDATE launches SET nonce = $1 WHERE request = $0 AND keeper LIKE '{LaunchRow.SuspendedMark} %'", requestId, fresh) != 1) { return false; }
        Commit();
        return true;
    });

    // #10271 review: from expected only (checked in the transaction), so a cleanup never overwrites a newer attempt's nonce.
    public bool Resume(Guid requestId, Guid expected, Guid fresh) => Progress(() =>
    {
        using var t = Begin();
        if (Exec($"UPDATE launches SET nonce = $1 WHERE request = $0 AND nonce = $2 AND keeper LIKE '{LaunchRow.SuspendedMark} %'", requestId, fresh, expected) != 1) { return false; }
        Commit();
        return true;
    });

    // Q8 (#8458 P1-2): a retryable resume whose keeper registered at its nonce but never loaded is suspended again at a fresh nonce, so the
    // next try can resume it and that keeper can never name it again. From that nonce only, while loading (#8257); false when another state won.
    public bool Resuspend(Guid requestId, Guid nonce, Guid fresh) => Progress(() =>
    {
        using var t = Begin();
        if (Launch(requestId) is not { Loading: true, Keeper: { } keeper, Session: { } session } row || row.Nonce != nonce) { return false; }
        if (Exec("UPDATE launches SET keeper = $1, nonce = $2 WHERE request = $0 AND nonce = $3 AND keeper = $4", requestId,
            $"{LaunchRow.SuspendedMark} {session}", fresh, nonce, $"{LaunchRow.LoadingMark}{keeper} {session}") != 1) { return false; }
        Commit();
        return true;
    });

    // The resumed keeper could not load its session (or never registered): the row keeps the session, marked failed, so it is not loaded again.
    // From the resume's nonce only, suspended or registered by that resume's keeper; false when another state won.
    public bool FailResume(Guid requestId, Guid nonce) => Progress(() =>
    {
        using var t = Begin();
        if (Launch(requestId) is not { Session: { } session } row || row.Nonce != nonce || row.ResumeFailed || row.GivenUp || row.Ended) { return false; }
        // #8257 review: only a row still resuming (suspended, or registered and loading); a confirmed or first-launch row is never failed.
        if (!row.Suspended && !row.Loading) { return false; }
        Exec("UPDATE launches SET keeper = $1 WHERE request = $0 AND nonce = $2", requestId, $"{LaunchRow.FailedMark} {session}", nonce);
        Commit();
        return true;
    });

    // Registered keepers that named their session: the ones whose exit ends it (EndSession).
    public IReadOnlyList<(Guid Request, string Keeper)> NamedLaunches() => [.. Rows("SELECT request, nonce, keeper, started FROM launches WHERE keeper LIKE '% %'",
        r => (r.GetGuid(0), LaunchRow.Read(r.GetGuid(1), r.GetString(2), new DateTimeOffset(r.GetInt64(3), TimeSpan.Zero))))
        .Where(l => l.Item2.Registered).Select(l => (l.Item1, l.Item2.Keeper!))];

    // #7791: the named session of a keeper that is gone ends, in one transaction: its never-dispatched work (queued or a cancel, not
    // reconciling) settles TargetEnded as ReferenceInbox.EndTarget does, its input is no longer inbox-owned (a send is then refused, never
    // queued for good), and the row keeps the session marked ended. Only from this keeper's registered, named row: a suspended (update) or
    // failed row keeps its session. Null when refused; otherwise how much work it settled.
    public int? EndSession(Guid requestId, string keeper) => Progress(() =>
    {
        using var t = Begin();
        if (Launch(requestId) is not { Registered: true, Session: { } session } row || row.Keeper != keeper) { return (int?)null; }
        var open = Rows("SELECT r.op, r.revision FROM receipts r JOIN operations o ON o.id = r.op WHERE o.session = $0 AND r.reconciling = 0 AND r.state IN ($1, $2)",
            r => (r.GetGuid(0), r.GetInt64(1)), session, (int)Contract.ReceiptState.Queued, (int)Contract.ReceiptState.CancelRequested);
        foreach (var (op, revision) in open)
        {
            Record(op, new(Contract.ReceiptState.TargetEnded, false, LaunchRow.EndedCode), revision + 1);
            Exec("DELETE FROM bodies WHERE op = $0; UPDATE operations SET payload_bytes = 0 WHERE id = $0", op);
        }
        Fault?.Invoke("after-end-settle");
        Exec("DELETE FROM sessions WHERE session = $0", session);
        Exec("UPDATE launches SET keeper = $1 WHERE request = $0 AND keeper = $2", requestId, $"{LaunchRow.EndedMark} {session}", $"{keeper} {session}");
        Commit();
        return (int?)open.Count;
    }, () => EndWalFor(Launch(requestId) is { Session: { } s }
        ? Rows("SELECT count(*) FROM receipts r JOIN operations o ON o.id = r.op WHERE o.session = $0 AND r.reconciling = 0 AND r.state IN ($1, $2)",
            r => r.GetInt64(0), s, (int)Contract.ReceiptState.Queued, (int)Contract.ReceiptState.CancelRequested)[0]
        : 0));
}
