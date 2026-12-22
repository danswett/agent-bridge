using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

// Owner 13:4x (Dec 12): a host opens a catalog role's seat at launch. A fleet launch that names a seat role (FleetLaunchInput.SeatRole,
// with its catalog kind as DisplayRole) claims that seat for the session once it registers here, the claiming host. The launch itself
// never waits on or fails for the seat: a refused or unavailable claim is logged, and the session runs unseated.
public sealed class RoleSeatLaunchHook
{
    // The host seat client's claim (ROSTER's RoleSeatClient.ClaimAsync): role name, catalog kind, session id and a canonical v4
    // activation id, answered with the store's error code (null when claimed) and the seat epoch.
    public delegate Task<(string? Error, int Epoch)> Claim(string roleName, string roleClass, string sessionId, string activationId, CancellationToken ct);
    // The host seat client's end (RoleSeatClient.EndAsync): seat-end for the binding the relay holds for that session under that
    // activation, answered with the store's error code (null when ended; "stale" when the binding is gone or another activation's).
    public delegate Task<string?> End(string roleName, string sessionId, string activationId, CancellationToken ct);

    // Launches still waiting to register; bounded, so launches that never register cannot grow it.
    const int MaxPending = 64;
    readonly Claim claim;
    readonly Action<string> log;
    readonly object gate = new();
    readonly OrderedDictionary<Guid, (string Role, string Class, string Activation)> pending = [];

    // The relay refuses a claim "not-allowed" until this host's published registry carries the session, so that is retried.
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(5);
    // The longest wait between retries of a claim that has not settled after Attempts.
    public static readonly TimeSpan SettleMax = TimeSpan.FromMinutes(5);
    const int Attempts = 12;
    readonly Func<TimeSpan, Task> delay;
    // How often a seated session's exact process (pid and start time) is checked for its end.
    public static readonly TimeSpan WatchEvery = TimeSpan.FromSeconds(10);
    readonly End? end;
    readonly Func<string, SessionProcess?>? processOf;
    // True ended, false the exact process running, null the probe could not tell (never taken for either).
    readonly Func<SessionProcess, bool?>? processEnded;
    readonly RoleSeatRecords? records;
    readonly string? device;
    // The account and relay this host is signed in to now (null when neither is known): a seat is claimed, restored and ended only on
    // the one it was recorded under.
    readonly Func<string?>? scope;
    // The client's recovery (RoleSeatClient.RecoverAsync): a restored record's own binding only, never a fresh claim.
    readonly Claim? recover;
    bool Persisting => records is not null && device is not null && scope is not null;


    // end, processOf and processEnded together: the seat a session took here is ended (the stop proof a successor waits for,
    // roster-seats-phase1.md Succession) once that exact process has ended, and resent until the relay confirms it. Never
    // inferred from the session leaving discovery or from silence.
    public RoleSeatLaunchHook(ISessionLauncher launcher, Claim claim, Action<string> log, Func<TimeSpan, Task>? delay = null,
        End? end = null, Func<string, SessionProcess?>? processOf = null, Func<SessionProcess, bool?>? processEnded = null,
        RoleSeatRecords? records = null, string? device = null, Func<string?>? scope = null, Claim? recover = null)
    {
        (this.records, this.device, this.scope, this.recover) = (records, device, scope, recover);
        this.claim = claim;
        this.log = log;
        this.delay = delay ?? (wait => Task.Delay(wait));
        (this.end, this.processOf, this.processEnded) = (end, processOf, processEnded);
        launcher.RequestRegistered += Registered;
        launcher.RequestFailed += Forget;
        launcher.RequestNotStarted += Forget;
        // Following ended unregistered: a later registration would be the record path's, never this launch's seat.
        launcher.RequestFollowingEnded += (key, _) => Forget(key);
    }

    // Wraps the launcher's named-launch policy (FleetLaunchNames), which every fleet launch passes through.
    public Func<LaunchRequest, string, Func<Task<LaunchResult>>, Task<LaunchResult>> Wrap(
        Func<LaunchRequest, string, Func<Task<LaunchResult>>, Task<LaunchResult>> inner) => async (request, peer, start) =>
    {
        if (request.SeatRole is not { } role || request.SeatClass is not { } kind || !Guid.TryParseExact(request.Request, "D", out var key))
        { return await inner(request, peer, start); }
        lock (gate)
        {
            pending.Remove(key);
            if (pending.Count >= MaxPending) { pending.RemoveAt(0); }   // the oldest
            // The seat store wants a canonical v4 activation id; a launch key may be derived, so each launch gets its own.
            pending.Add(key, (role, kind, Guid.NewGuid().ToString("D")));
        }
        var result = await inner(request, peer, start);
        if (result is { Outcome: LaunchOutcome.Started, Session: { } session }) { Registered(key, session); }
        else if (result.Outcome is not LaunchOutcome.Unconfirmed) { Forget(key); }
        return result;
    };

    void Forget(Guid key) { lock (gate) { pending.Remove(key); } }

    // Once per launch: the first registration takes the pending role.
    void Registered(Guid key, string session)
    {
        (string Role, string Class, string Activation) seat;
        lock (gate) { if (!pending.Remove(key, out seat)) { return; } }
        // The exact process that holds the seat, captured at registration while it runs and before the claim, which can retry
        // for about a minute: a process that ends during the claim is still the one whose end is reported. A later process of
        // the same session (a resume) is a new activation, and its own launch claims afresh.
        SessionProcess? bound = null;
        try { bound = processOf?.Invoke(session); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"role seat: role={seat.Role} session={Who(session)} process lookup failed ({e.GetType().Name})"); }
        _ = ClaimAsync(seat.Role, seat.Class, session, seat.Activation, bound);
    }

    static string Who(string session) => session.Length > 8 ? session[..8] : session;

    // #8601: at startup, each seat this host's launches recorded. Its exact process still running: recovered under its own
    // activation (the client renews the binding, or retakes it if the lease merely lapsed; Succession), never claimed afresh, so a
    // seat a kill or a person cleared stays clear (#8628 D9), and its exit watched. Ended
    // while the host was down: ended, never claimed. The recorded pid and start time decide, never the session's absence from
    // discovery. A record of another host device, or of another account or relay than this host is signed in to, is never acted on.
    // A restore outlasts the relay connecting and the session being published (retried until then, its process checked each time).
    public Task RestoreAsync(CancellationToken ct = default) => !Persisting || processEnded is null || recover is null ? Task.CompletedTask
        : Task.WhenAll(records!.All().Select(async r =>
        {
            try
            {
                if (r.Device != device) { log($"role seat: role={r.Role} session={Who(r.Session)} recorded by another host device; not restored"); return; }
                if (r.Scope != scope!()) { log($"role seat: role={r.Role} session={Who(r.Session)} recorded under another account or relay; not restored"); return; }
                var process = new SessionProcess(r.Pid, r.StartedAt);
                var exited = await ProbeAsync(process, r.Role, Who(r.Session), ct);
                log($"role seat: role={r.Role} session={Who(r.Session)} restored after restart ({(exited ? "process ended" : "running")})");
                await (exited ? EndWhenExitedAsync(r.Role, r.Session, r.Activation, Who(r.Session), process, r.Scope)
                    : ClaimAsync(r.Role, r.Class, r.Session, r.Activation, process, ct, restoring: true));
            }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"role seat: role={r.Role} session={Who(r.Session)} not restored ({e.GetType().Name})"); }
        }));

    // An inconclusive probe (access denied, say) leaves the seat as it is and is probed again.
    async Task<bool> ProbeAsync(SessionProcess process, string role, string who, CancellationToken ct)
    {
        for (var logged = false; ; logged = true)
        {
            if (processEnded!(process) is { } known) { return known; }
            if (!logged) { log($"role seat: role={role} session={who} process check inconclusive; seat left as is, checking again"); }
            ct.ThrowIfCancellationRequested();
            await delay(WatchEvery);
        }
    }

    async Task ClaimAsync(string role, string kind, string session, string activation, SessionProcess? bound, CancellationToken ct = default, bool restoring = false)
    {
        var who = Who(session);
        var at = scope?.Invoke();
        // An unavailable or unknown claim (a lost reply, or a commit the store could not confirm) may have committed: it is retried
        // with the same activation, which the client adopts if it did, and if it stays uncertain the exit is still watched, its end
        // fenced to this activation.
        var uncertain = false;
        async Task<(string? Error, int Epoch)> Attempt()
        {
            // Signed in to another account or relay since: that relay holds none of this binding, so its answer says nothing of it.
            if (at != scope?.Invoke()) { return ("moved", 0); }
            try { var c = await (restoring ? recover! : claim)(role, kind, session, activation, CancellationToken.None); uncertain |= c.Error is "unavailable" or "unknown"; return c; }
            catch (Exception e) when (e is not OutOfMemoryException) { uncertain = true; return ($"unavailable: {e.GetType().Name}", 0); }
        }
        static bool Retried(string? e) => e is "not-allowed" or "unavailable" or "unknown" || e?.StartsWith("unavailable:", StringComparison.Ordinal) == true;
        // Recorded before the first attempt: a claim the relay commits whose reply is lost, with the host stopping mid-retry, is still
        // restored and its exit watched. Epoch 0 until the claim's own epoch is known. A claim whose exact process cannot be saved is
        // never sent: a restart could neither renew it nor report its holder's exit.
        bool Record(int epoch) => records!.Put(new(role, kind, session, activation, device!, epoch, bound!.Id, bound.StartedAt!.Value, at!));
        if (Persisting && (at is null || bound is not { StartedAt: not null } || !Record(0)))
        { log($"role seat: role={role} session={who} not claimed (its process could not be recorded); the session runs unseated"); return; }
        // #8634: a restored claim, or one still uncertain after Attempts (the relay down at startup) whose exact process is recorded,
        // keeps being retried while that process runs, backing off past Attempts (RetryEvery doubled, at most SettleMax); never once
        // it has ended, so a late claim cannot outlive its session's end.
        bool Settling() => restoring || uncertain && Persisting && processEnded is not null;
        var (error, epoch) = await Attempt();
        var (wait, late) = (RetryEvery, false);
        for (var attempt = 1; Retried(error) && (attempt < Attempts || Settling()); attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt >= Attempts) { wait = wait * 2 < SettleMax ? wait * 2 : SettleMax; }
            await delay(wait);
            if ((restoring || attempt >= Attempts) && await ProbeAsync(bound!, role, who, ct))
            { log($"role seat: role={role} session={who} process ended {(restoring ? "while restoring" : "before the claim settled")}"); await EndWhenExitedAsync(role, session, activation, who, bound, at); return; }
            (error, epoch) = await Attempt();
            late = attempt >= Attempts;
        }
        log(error is null ? $"role seat: role={role} session={who} claimed epoch={epoch}{(late ? " (settled late)" : "")}"
            : $"role seat: role={role} session={who} not claimed ({error}); the session runs unseated");
        if (error == "moved") { return; }
        // #8628 D14: quiesced for a handoff, the binding is pending at the relay and its holder's end is still the stop proof, so the
        // record and the exit watch stay. Gone, or held by another, the relay confirms it obsolete even after a lost reply.
        // Otherwise refused for good: this binding is not held (or no longer), so nothing is restored or ended for it. #8679: so is an
        // uncertain claim the relay refuses for good while it settles late, since a retry of the same activation would have adopted it.
        if (error != "quiesced" && (error is "gone" or "held" || error is not null && (!uncertain || late))) { records?.Remove(role, session, activation); return; }
        if (error is null && Persisting) { Record(epoch); }
        await EndWhenExitedAsync(role, session, activation, who, bound, at);
    }

    async Task EndWhenExitedAsync(string role, string session, string activation, string who, SessionProcess? process, string? at)
    {
        if (end is null || processOf is null || processEnded is null) { return; }
        try
        {
            if (process is not { StartedAt: not null } bound)
            { log($"role seat: role={role} session={who} has no exact process to watch; its end is not reported (a person vacates the seat)"); return; }
            while (processEnded(bound) is not true) { await delay(WatchEvery); }
            for (var attempt = 1; ; attempt++)
            {
                // Another account's relay would answer "stale" for a binding it never held; the record stays for its own account.
                if (at != scope?.Invoke()) { log($"role seat: role={role} session={who} process ended; signed in to another account or relay, seat end left for its own"); return; }
                string? error;
                try { error = await end(role, session, activation, CancellationToken.None); }
                catch (Exception e) when (e is not OutOfMemoryException) { error = $"unavailable: {e.GetType().Name}"; }
                // Confirmed: ended now, or the relay holds no binding of this session's to end (already ended, replaced or killed).
                if (error is null or "stale" or "closed" or "killed")
                {
                    records?.Remove(role, session, activation);
                    log($"role seat: role={role} session={who} process ended; seat ended ({error ?? "confirmed"})");
                    return;
                }
                if (attempt == 1) { log($"role seat: role={role} session={who} process ended; seat end not confirmed ({error}), resending"); }
                await delay(RetryEvery);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        { log($"role seat: role={role} session={who} end watch stopped ({e.GetType().Name})"); }
    }
}
