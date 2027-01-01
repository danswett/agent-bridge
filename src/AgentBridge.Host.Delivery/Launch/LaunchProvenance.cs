using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Launch;

// The fleet route's admission limits: launches an hour and workers running at once (#2770).
public readonly record struct FleetLimits(int PerHour, int Live, string? Note = null);

// The roster launch group's source (#4972 R4a): the request a running process was launched by, and whether a person or an agent asked.
public readonly record struct LaunchOrigin(Guid Request, string LauncherKind);

internal sealed class LaunchProvenance
{
    const int MaxBytes = 4 * 1024 * 1024;
    static readonly System.Text.RegularExpressions.Regex RoleName = new("^[A-Za-z0-9-]{1,64}$");
    // Wire timestamps lose sub-millisecond ticks; process identities must round-trip exactly.
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly string? path;
    readonly Action<string> log;
    readonly Action? committed;
    readonly Lock gate = new();
    readonly Dictionary<Guid, Origin> origins = [];
    readonly HashSet<Guid> superseding = [];
    // When this host run prepared each launch (Preparing, ReserveFleet): only that run's follow can bind it (Contains).
    readonly Dictionary<Guid, long> prepared = [];
    readonly TimeProvider time;
    bool unavailable;
    // Role: the launch's own role name (a coordinator's role, #4318), kept so a later caller is judged by what was recorded, never by a name.
    sealed record Origin(string Session, SessionProcess? Process, string? Grant = null, string? Role = null, DateTimeOffset? ReservedAt = null, int? Depth = null, string? SessionRole = null, string? DisplayRole = null, string? Scope = null, bool RecoveryPending = false, bool AgentOrigin = false, bool Headless = false, string? Replaces = null, string? LauncherKind = null,
    // A headless worker's resume (Preparing's supersedesFleet + resumes): the session's earlier fleet records go when this one binds, after a restart too.
    bool Supersedes = false,
    // S59: the processes Follow moved this record from, newest last (at most 8): a seat left on one is reconciled (SuccessorOf).
    IReadOnlyList<SessionProcess>? Previous = null);

    // How long a fleet reservation that never got a process counts against the caps: the longest follow window (a folder-trust question waits up to 30 minutes)
    // plus 10 minutes. After it the row stays (so an unregistered process that is still running is never adoptable) but no longer counts, which is also how a restart
    // frees a reservation its host crashed on. A proven failure releases it at once (ReleaseFleetReservation).
    public static readonly TimeSpan FleetReservationLifetime = TimeSpan.FromMinutes(40);

    readonly Action<TimeSpan>? wait;
    // Whether this session's bound process is proven ended (Prune); none never prunes.
    readonly Func<string, SessionProcess, bool>? ended;

    // Past this size a save first prunes ended sessions (Prune), the oldest first, to half of it (#7813).
    internal int PruneAbove { get; init; } = MaxBytes / 2;

    public LaunchProvenance(string? path, Action<string> log, Action? committed = null, TimeProvider? time = null, Action<TimeSpan>? wait = null, Func<string, SessionProcess, bool>? ended = null)
    {
        this.wait = wait;
        this.ended = ended;
        this.path = path;
        this.log = log;
        this.committed = committed;
        this.time = time ?? TimeProvider.System;
        if (path is null) { return; }
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > MaxBytes) { throw new InvalidDataException(); }
            var stored = JsonSerializer.Deserialize<Dictionary<Guid, Origin>>(stream, Json)
                ?? throw new InvalidDataException();
            if (stored.Values.Any(o => o is null || o.Grant is not (null or "fleet") || o.Role is { } role && !RoleName.IsMatch(role) || o.Scope is not (null or "read+reply+launch") || o.Session is not { Length: <= 1024 } || o.Replaces is { } old && !FleetSessionId.IsCanonical(old) || o.LauncherKind is not (null or "person" or "agent") ||
                (o.Process is not null && (o.Session.Length == 0 || o.Process is not { Id: > 0, StartedAt: not null }
                    || o.Process.StartedAt == default(DateTimeOffset)))))
            { throw new InvalidDataException(); }
            foreach (var entry in stored) { origins.Add(entry.Key, entry.Value); }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            unavailable = true;
            log("launch provenance could not be read; adoption and further launches are refused");
        }
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (!unavailable && Directory.Exists(folder))
        { TransactionScratch.Collect(folder, target => target == Path.GetFileName(path), log); }
    }

    // supersedes: a fleet worker resumed in place (#4318): its earlier records go when this one is bound, and only if every one of
    // them is a fleet launch (a session a person ever launched is never taken over). supersedesFleet (an ungranted worker's resume, Dec 15) does the
    // same only when that holds, and otherwise keeps the earlier records and refuses nothing. takesOver: an unfinished reopen of this session a
    // live retry takes over (#10372 review r5081532952, r5081532972): its record carries the roles and lineage, and a fleet one counts for
    // no supersession, as when #9858 resumed it in place; it is given up once the retry is adopted.
    public void Preparing(Guid request, string session = "", string? grant = null, string? role = null, bool supersedes = false, int depth = 1, string? sessionRole = null, string? displayRole = null, string? scope = null, bool agentOrigin = false, bool headless = false, bool supersedesFleet = false, string? replaces = null, string? resumes = null, bool? agentCaller = null, bool fresh = false, Guid? takesOver = null)
    {
        lock (gate)
        {
            Check();
            var taken = takesOver is { } over && over != request && origins.GetValueOrDefault(over) is { Process: null } stranded
                && string.Equals(stranded.Session, session, StringComparison.OrdinalIgnoreCase) ? stranded : null;
            if (taken is not null) { (role, sessionRole, displayRole, agentOrigin) = (taken.Role, taken.SessionRole, taken.DisplayRole, taken.AgentOrigin); }
            if (origins.GetValueOrDefault(request)?.RecoveryPending == true) { throw new InvalidOperationException("refused: the earlier process tree is unresolved"); }
            // A fresh key (a reopen's) that is already recorded belongs to another launch; overwriting it would let that launch's cleanup delete ours.
            if (fresh && origins.ContainsKey(request)) { throw new InvalidOperationException("refused: the request key is already recorded"); }
            if (supersedes)
            {
                var earlier = origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (earlier.Length == 0 || grant != "fleet" || earlier.Any(o => o.Grant != "fleet" || o.Process is null || o.RecoveryPending))
                { throw new InvalidOperationException("refused: only a fleet launch's own session is resumed in place"); }
                superseding.Add(request);
            }
            // resumes: the session a headless resume reopens, prepared before its keeper names it (session "").
            else if (supersedesFleet && grant == "fleet" && (resumes ?? session) is { Length: > 0 } reopened
                && origins.Where(o => o.Key != request && !(taken is { Grant: "fleet" } && o.Key == takesOver) && string.Equals(o.Value.Session, reopened, StringComparison.OrdinalIgnoreCase)).Select(o => o.Value).ToArray() is { Length: > 0 } fleetEarlier
                && fleetEarlier.All(o => o.Grant == "fleet" && o.Process is not null && !o.RecoveryPending))
            { superseding.Add(request); }
            origins[request] = new(session, null, grant, role, Depth: depth, SessionRole: sessionRole, DisplayRole: displayRole, Scope: scope, AgentOrigin: agentOrigin || grant == "fleet", Headless: headless, Replaces: replaces, LauncherKind: (agentCaller ?? agentOrigin) || grant == "fleet" ? "agent" : "person",
                Supersedes: resumes is not null && superseding.Contains(request));
            Save();
            prepared[request] = time.GetTimestamp();
        }
    }

    // A NEW fleet launch (never a resume) is admitted against the hourly and live caps and reserved in the SAME locked step, so two at once cannot both
    // take the last slot, and the count is this durable record, so a restart cannot reset it. An unfinished reservation (no process yet) counts against both.
    // Returns the refusal, or null when admitted and reserved (the same row Preparing writes). Coordinator and person launches are never counted.
    public string? ReserveFleet(Guid request, string session, string? role, FleetLimits limits, DateTimeOffset now, Func<string, SessionProcess?> processOf, string? sessionRole = null, string? displayRole = null, string? replaces = null)
    {
        if (limits.PerHour < 1 || limits.Live < 1) { throw new ArgumentOutOfRangeException(nameof(limits), "a fleet limit is at least 1"); }
        lock (gate)
        {
            Check();
            var fleet = origins.Where(e => e.Key != request && e.Value.Grant == "fleet" && (e.Value.Process is not null || e.Value.ReservedAt is { } reserved && now - reserved < FleetReservationLifetime))
                .Select(e => e.Value).ToList();
            var windowStart = now - TimeSpan.FromHours(1);
            if (fleet.Count(o => o.Process?.StartedAt is not { } at || at > windowStart) >= limits.PerHour)
            { return $"fleet launch limit: {limits.PerHour} an hour on this machine; the next slot opens when the oldest of them is an hour old (limits in force: {limits.PerHour} an hour, {limits.Live} live{(limits.Note is null ? "" : "; " + limits.Note)})"; }
            if (fleet.Count(o => o.RecoveryPending || o.Process is null || o.Session.Length > 0 && processOf(o.Session) == o.Process) >= limits.Live)
            { return $"fleet launch limit: {limits.Live} live fleet workers on this machine; one must end first (limits in force: {limits.PerHour} an hour, {limits.Live} live{(limits.Note is null ? "" : "; " + limits.Note)})"; }
            origins[request] = new(session, null, "fleet", role, now, Depth: 1, SessionRole: sessionRole, DisplayRole: displayRole, AgentOrigin: true, Replaces: replaces, LauncherKind: "agent");
            Save();
            prepared[request] = time.GetTimestamp();
            return null;
        }
    }

    // The worker is proven gone before its session registered (the launch failed): its reservation is released, so it stops counting at once. Only an unbound
    // fleet reservation is released; a launch that has a process is never touched.
    public bool ReleaseFleetReservation(Guid request)
    {
        lock (gate)
        {
            Check();
            if (!origins.TryGetValue(request, out var origin) || origin.Grant != "fleet" || origin.Process is not null || origin.ReservedAt is null) { return false; }
            origins.Remove(request);
            prepared.Remove(request);
            Save();
            return true;
        }
    }

    // A launch record not yet bound to a process (prepared, its session not yet registered): a replay after a host restart finishes it.
    public bool Unfinished(Guid request)
    {
        lock (gate) { Check(); return origins.TryGetValue(request, out var origin) && origin.Process is null; }
    }

    // This request's own record bound exactly this session and process (#8257 review: what a reconciled start's audit row may name).
    public bool BoundTo(Guid request, string session, SessionProcess? process)
    {
        lock (gate)
        {
            return !unavailable && process is not null && origins.TryGetValue(request, out var o) && Same(o.Process, process)
                && string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase);
        }
    }

    // An unfinished launch record an agent or a fleet worker asked for (null when there is none unfinished): its resume after a restart is
    // held to the agents' workspace exclusions and launch switch again (#8257 review), judged by its caller (LauncherKind), not the session's
    // lineage; a record written before LauncherKind falls back to AgentOrigin (#9858 review).
    public bool? UnfinishedAgentOrigin(Guid request)
    {
        lock (gate) { Check(); return origins.TryGetValue(request, out var origin) && origin.Process is null ? origin.LauncherKind is { } kind ? kind == "agent" : origin.AgentOrigin : null; }
    }

    // Every headless launch record not yet bound to a process (LaunchService.RecoverHeadless, at host start).
    public IReadOnlyList<Guid> UnfinishedHeadless()
    {
        lock (gate) { Check(); return [.. origins.Where(e => e.Value.Process is null && e.Value.Headless).Select(e => e.Key)]; }
    }

    // Whether this launch's record is already bound to this session (a follower that finds it so finished; one given up finds nothing).
    public bool BoundTo(Guid request, string session)
    {
        lock (gate) { Check(); return origins.TryGetValue(request, out var origin) && origin.Process is not null && string.Equals(origin.Session, session, StringComparison.OrdinalIgnoreCase); }
    }

    // Binds a launch record only while it is still unbound, in one locked step (a headless launch's one follower; a record given up
    // meanwhile stays gone). False when there was none to bind.
    public bool BindUnfinished(Guid request, string session, SessionProcess process)
    {
        lock (gate)
        {
            Check();
            if (!origins.TryGetValue(request, out var earlier) || earlier.Process is not null) { return false; }
            origins[request] = earlier with { Session = session, Process = process, Supersedes = false };
            prepared.Remove(request);
            // A reopened fleet session's earlier records (#10078 review) and a headless worker's resume (Preparing's resumes) are superseded here too, as Bound does.
            if (superseding.Remove(request) | earlier.Supersedes)
            {
                RemoveSuperseded(request, session);
            }
            Save();
            return true;
        }
    }

    // Gives a launch record up only while it is still unbound, in one locked step: a follower that timed out never drops a record another
    // one bound meanwhile.
    public bool AbandonUnbound(Guid request)
    {
        lock (gate)
        {
            Check();
            if (!origins.TryGetValue(request, out var origin) || origin.Process is not null) { return false; }
            origins.Remove(request);
            superseding.Remove(request);
            prepared.Remove(request);
            Save();
            return true;
        }
    }

    public void Abandon(Guid request)
    {
        lock (gate) { Check(); origins.Remove(request); superseding.Remove(request); prepared.Remove(request); Save(); }
    }

    public void Bound(Guid request, string session, SessionProcess process)
    {
        lock (gate)
        {
            Check();
            var earlier = origins.GetValueOrDefault(request);
            var origin = new Origin(session, process, earlier?.Grant, earlier?.Role, Depth: earlier?.Depth, SessionRole: earlier?.SessionRole, DisplayRole: earlier?.DisplayRole, Scope: earlier?.Scope, RecoveryPending: earlier?.RecoveryPending ?? false, AgentOrigin: earlier?.AgentOrigin ?? false, Headless: earlier?.Headless ?? false, Replaces: earlier?.Replaces, LauncherKind: earlier?.LauncherKind);
            if (origins.GetValueOrDefault(request) == origin) { return; }
            origins[request] = origin;
            prepared.Remove(request);
            if (superseding.Remove(request) | earlier?.Supersedes == true)
            {
                RemoveSuperseded(request, session);
            }
            Save();
        }
    }

    // Rechecks at binding what Preparing authorized: the session's other records go only while every one of them is still a bound,
    // settled fleet record; a person or non-fleet launch recorded since keeps them all.
    void RemoveSuperseded(Guid request, string session)
    {
        var others = origins.Where(e => e.Key != request && string.Equals(e.Value.Session, session, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!others.All(e => e.Value.Grant == "fleet" && e.Value.Process is not null && !e.Value.RecoveryPending)) { return; }
        foreach (var old in others) { origins.Remove(old.Key); }
    }

    public bool Matches(Guid request, string session, SessionProcess process)
    {
        lock (gate)
        {
            Check();
            return origins.TryGetValue(request, out var origin) && origin.Session == session && Same(origin.Process, process);
        }
    }

    public bool Contains(string session, SessionProcess? process)
    {
        lock (gate)
        {
            Check();
            var bound = process is not null && origins.Values.Any(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase) && Same(o.Process, process));
            // An unfinished headless launch binds only a session whose process runs under its own keeper (IHeadlessLauncher.Owns), so it
            // can never be, or re-bind, a process another launch's record already holds: it refuses only the rest. While a keeper is yet to
            // name its session (followed indefinitely while it runs, #7579), every fleet worker's end and idle end is still told.
            // Any other unfinished launch with no session yet binds only from the follow of the host run that prepared it, for at most
            // FleetReservationLifetime: one left by an earlier run (a host restarted mid-launch; nothing resumes it) or older than that can
            // never bind again, so it too refuses only processes no record holds (Chief S54, Dec 15: such a row from Nov 22 silenced every
            // --end-when-idle end on its host).
            var now = time.GetTimestamp();
            if (origins.Any(e => e.Value.Process is null && (e.Value.Session.Length == 0 && !(bound && (e.Value.Headless || !Following(e.Key, now)))
                || string.Equals(e.Value.Session, session, StringComparison.OrdinalIgnoreCase))))
            { throw new InvalidOperationException("refused: an unfinished launch has no durable process binding"); }
            return bound;
        }
    }

    // A persisted record names the live process across a restart that re-estimates its start within SessionProcess.StartSlack (#8939);
    // Bound's own idempotence stays exact.
    static bool Same(SessionProcess? stored, SessionProcess? live) =>
        stored is not null && live is not null && live.Is(stored.Id, stored.StartedAt?.UtcTicks);

    // An unbound launch this host run prepared, within the longest follow window: only its follow binds it, and only while it runs.
    bool Following(Guid request, long now) => prepared.TryGetValue(request, out var at) && time.GetElapsedTime(at, now) < FleetReservationLifetime;

    // The fleet launch this request made bound exactly this session and process, and is still its record: a resume in place supersedes it.
    public bool LaunchedBy(Guid request, string session, SessionProcess? process)
    {
        bool own;
        lock (gate)
        {
            own = !unavailable && process is not null && origins.TryGetValue(request, out var o) && o.Grant == "fleet" && Same(o.Process, process)
                && string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase);
        }
        return own && IsFleetWorker(session, process);
    }

    public bool IsFleetWorker(string session, SessionProcess? process)
    {
        lock (gate)
        {
            return Contains(session, process) && origins.Values
                .Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase))
                .All(o => o.Grant == "fleet" && Same(o.Process, process));
        }
    }

    public bool IsAgentLaunched(string session, SessionProcess? process)
    {
        lock (gate) { return Contains(session, process) && origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase))
            .All(o => (o.Grant == "fleet" || o.AgentOrigin) && Same(o.Process, process)); }
    }

    // Unknown resume depth is deliberately nonzero, but cannot establish who started the session.
    public bool AgentOriginKept(string session)
    {
        lock (gate)
        {
            var mine = origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase)).ToArray();
            return !unavailable && mine.Length > 0 && mine.All(o => o.Process is not null && (o.Grant == "fleet" || o.AgentOrigin));
        }
    }

    public bool HoldRecoveryTree(string session, SessionProcess? process, bool pending)
    {
        lock (gate)
        {
            if (!IsAgentLaunched(session, process)) { return false; }
            foreach (var id in origins.Where(e => string.Equals(e.Value.Session, session, StringComparison.OrdinalIgnoreCase) && Same(e.Value.Process, process)).Select(e => e.Key).ToArray())
            { origins[id] = origins[id] with { RecoveryPending = pending }; }
            Save();
            return true;
        }
    }

    // Whether an earlier recovery of this exact process left its tree held (HoldRecoveryTree), so a later void must keep it.
    public bool RecoveryHeld(string session, SessionProcess? process)
    {
        lock (gate)
        {
            return origins.Values.Any(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase) && Same(o.Process, process) && o.RecoveryPending);
        }
    }

    // Whether the record alone shows every launch of this session was a fleet launch, whether or not its process still runs
    // (a resume, #4318, is of a session that has ended). An unfinished launch with no durable binding throws, fail closed.
    public bool WasFleetLaunched(string session)
    {
        lock (gate)
        {
            Check();
            Unfinished(session);
            var mine = origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase)).ToArray();
            return mine.Length > 0 && mine.All(o => o.Grant == "fleet" && o.Process is not null);
        }
    }

    // #10751: the processes launches here bound this session to, whether or not they still run: none when no launch recorded it; null
    // when that cannot be read (unavailable, or a launch of it is unfinished and bound to nothing yet), or while a recovery holds its tree:
    // its root may have exited with children still running (#10752 review).
    public IReadOnlyList<SessionProcess>? Recorded(string session)
    {
        lock (gate)
        {
            try { Check(); Unfinished(session); }
            catch (InvalidOperationException) { return null; }
            var mine = origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase)).ToArray();
            return mine.Any(o => o.RecoveryPending) ? null : [.. mine.Where(o => o.Process is not null).Select(o => o.Process!)];
        }
    }

    // #10752 review: act is given Recorded(session) and runs under this record's lock, so no launch or resume of the session can be
    // prepared or bound between its check and what it does.
    public bool WhileRecorded(string session, Func<IReadOnlyList<SessionProcess>?, bool> act)
    {
        lock (gate) { return act(Recorded(session)); }
    }

    // S59 (owner, Dec 31, 2026 22:05 PT): a session this host launched now runs a new process under the same launch's keeper (its headless
    // resume after an update, or its keeper reconnecting after a host restart): each record whose keeper owns proves it follows to that process,
    // so the session stays this host's launch. Returns the processes those records named before; none while any launch of it is unfinished.
    public IReadOnlyList<SessionProcess> Follow(string session, SessionProcess process, Func<Guid, bool> owns)
    {
        KeyValuePair<Guid, Origin>[] stale;
        lock (gate)
        {
            if (unavailable || process is not { Id: > 0, StartedAt: not null }) { return []; }
            var mine = origins.Where(e => string.Equals(e.Value.Session, session, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (mine.Any(e => e.Value.Process is null)) { return []; }
            stale = [.. mine.Where(e => !e.Value.RecoveryPending && !Same(e.Value.Process, process))];
        }
        var owned = stale.Where(e => { try { return owns(e.Key); } catch (Exception) { return false; } }).ToArray();
        if (owned.Length == 0) { return []; }
        lock (gate)
        {
            Check();
            // r5115322055: a launch of the session prepared while owns ran (outside this lock) leaves it unfinished: nothing moves.
            if (origins.Values.Any(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase) && o.Process is null)) { return []; }
            var moved = new List<SessionProcess>();
            foreach (var (key, was) in owned)
            {
                if (origins.GetValueOrDefault(key) != was) { continue; }
                origins[key] = was with { Process = process, Previous = [.. (was.Previous ?? []).Append(was.Process!).TakeLast(8)] };
                moved.Add(was.Process!);
            }
            if (moved.Count > 0) { Save(); }
            return moved;
        }
    }

    // S59: a person's Make Chief press seats a live session no launch record here names in its current process (lost, pruned or stale):
    // that incarnation is recorded as a person's, with no role, so the seat's holder check reads it. Refused while any record of the
    // session is unfinished or says one-shot or a non-lead role; false when a record already names the process.
    public bool RecordSeated(string session, SessionProcess process, Guid? keeper = null)
    {
        lock (gate)
        {
            Check();
            Unfinished(session);
            if (process is not { Id: > 0, StartedAt: not null } || !SeatableHistory(session)) { return false; }
            // r5115322072: a person record beside an earlier process whose recovery holds its tree would keep that hold from ever being released.
            if (origins.Values.Any(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase) && o.RecoveryPending)) { return false; }
            if (origins.Values.Any(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase) && Same(o.Process, process))) { return false; }
            // Under the launch key of the keeper that runs it, when one does, so its next resume follows it (Follow).
            var key = keeper is { } k && !origins.ContainsKey(k) ? k : Guid.NewGuid();
            origins[key] = new(session, process, LauncherKind: "person", Headless: keeper is not null);
            Save();
            return true;
        }
    }

    // S59: the process a record of this session was followed to from this earlier one (a seat a crash left on it); none when no one record says so.
    public SessionProcess? SuccessorOf(string session, SessionProcess was)
    {
        lock (gate)
        {
            if (unavailable) { return null; }
            var next = origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase) && o.Process is not null
                && o.Previous?.Any(p => Same(p, was)) == true).Select(o => o.Process!).Distinct().ToArray();
            return next is [var only] ? only : null;
        }
    }

    // Whether no record of this session says one-shot or a non-lead role (a coordinator role reads lead), readable and finished.
    public bool SeatableHistory(string session)
    {
        lock (gate)
        {
            if (unavailable) { return false; }
            var mine = origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase)).ToArray();
            return mine.All(o => o.Process is not null && Word(o) is null or SessionRoles.Lead);
        }
    }

    // Route refusal keeps any fleet marker; mixed history never grants fleet authority.
    public bool HasFleetLaunchProvenance(string session)
    {
        lock (gate)
        {
            Check();
            Unfinished(session);
            return origins.Values.Any(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase)
                && (o.Grant == "fleet" || o.Role is not null || SessionRoles.Known(o.SessionRole) is not null));
        }
    }

    // The one role every record of this session carries; none when there is no record, no role, or two roles.
    public string? RoleOf(string session)
    {
        lock (gate)
        {
            Check();
            Unfinished(session);
            var roles = origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase)).Select(o => o.Role).Distinct().ToArray();
            return roles is [{ } role] ? role : null;
        }
    }

    // The one role this incarnation's own records carry (r5082045160): another launch not yet bound to a session never refuses it; an
    // unbound record of this session still does, and an unreadable record throws, fail closed.
    public string? RoleOf(string session, SessionProcess process)
    {
        lock (gate)
        {
            Check();
            var mine = origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (mine.Any(o => o.Process is null)) { throw new InvalidOperationException("refused: an unfinished launch has no durable process binding"); }
            var roles = mine.Where(o => Same(o.Process, process)).Select(o => o.Role).Distinct().ToArray();
            return roles is [{ } role] ? role : null;
        }
    }

    // The role a launch may record (#4318): only a person's launch (no agent principal) records what it names. Owner decision of
    // Nov 23, about 19:52 PT, item 2: NEW coordinator sessions still need the owner's direct approval, so an agent's launch of a
    // new session records no role at all, even its own: a coordinator is never minted by an agent. A role survives an agent's
    // action only on the same session resumed in place (RoleKept).
    public string? RoleFor(string? requested, string? agentPrincipal) => agentPrincipal is null ? requested : null;

    // The agent launch scope a person's launch gave the session (the May start agents tick, #2777): the one value, or none; none when the records disagree.
    public string? ScopeOf(string session)
    {
        lock (gate)
        {
            Check();
            Unfinished(session);
            var scopes = origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase)).Select(o => o.Scope).Distinct().ToArray();
            return scopes is [{ } scope] ? scope : null;
        }
    }

    // The role a resumed or restored session keeps (#4318): what its own earlier record says, so a resume never drops the role it
    // is judged by. None when unknown or unreadable.
    public string? RoleKept(string session)
    {
        try { return RoleOf(session); }
        catch (InvalidOperationException) { return null; }
    }

    // The session role the roster may publish (#4745): only from the records of the process that runs now, once every launch of
    // the session is finished and those records agree. Anything else, an unreadable record included, is unknown.
    public string? SessionRoleOf(string session, SessionProcess? process) => SessionRoles.Known(RecordedWord(session, process, Word));
    public string? DisplayRoleOf(string session, SessionProcess? process) => DisplayRoles.Known(RecordedWord(session, process, o => o.DisplayRole));
    // The exact session id the running process's launch said it replaces, on the same terms; anything not canonical is unknown.
    public string? ReplacesOf(string session, SessionProcess? process) =>
        RecordedWord(session, process, o => o.Replaces) is { } id && FleetSessionId.IsCanonical(id) ? id : null;

    // The launch group's source, on the same terms: an older host's record (no launcher kind) is unknown, never read as a person's.
    public LaunchOrigin? LaunchOf(string session, SessionProcess? process)
    {
        lock (gate)
        {
            if (unavailable || process is not { Id: > 0, StartedAt: not null }) { return null; }
            var mine = origins.Where(e => string.Equals(e.Value.Session, session, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (mine.Any(e => e.Value.Process is null)) { return null; }
            return mine.Where(e => Same(e.Value.Process, process)).ToArray() is [{ Value.LauncherKind: { } kind } only] ? new(only.Key, kind) : null;
        }
    }

    string? RecordedWord(string session, SessionProcess? process, Func<Origin, string?> word)
    {
        lock (gate)
        {
            if (unavailable || process is not { Id: > 0, StartedAt: not null }) { return null; }
            var mine = origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (mine.Any(o => o.Process is null)) { return null; }
            var roles = mine.Where(o => Same(o.Process, process)).Select(word).Distinct().ToArray();
            return roles is [var role] ? role : null;
        }
    }

    // The word one record says. A coordinator role (only a person's launch records one) reads lead, whatever else it says.
    static string? Word(Origin origin) => origin.Role is not null ? SessionRoles.Lead : origin.SessionRole;

    // What a resume carries on: the one word every earlier record of the session has.
    public string? SessionRoleKept(string session)
    {
        lock (gate)
        {
            var roles = origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase)).Select(Word).Distinct().ToArray();
            return !unavailable && roles is [{ } role] ? role : null;
        }
    }

    public string? DisplayRoleKept(string session)
    {
        lock (gate)
        {
            var mine = origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase)).ToArray();
            var roles = mine.Select(o => o.DisplayRole).Distinct().ToArray();
            return !unavailable && mine.All(o => o.Process is not null) && roles is [var role] ? DisplayRoles.Known(role) : null;
        }
    }

    // The depth a resumed session keeps: 0 only when this record is readable, holds the session, and every row of it says 0.
    // No record, a row without a depth and any other value are unknown, and unknown is never 0.
    public int DepthKept(string session)
    {
        lock (gate)
        {
            var mine = origins.Values.Where(o => string.Equals(o.Session, session, StringComparison.OrdinalIgnoreCase)).ToArray();
            return !unavailable && mine.Length > 0 && mine.All(o => o.Depth == 0) ? 0 : 1;
        }
    }

    // A read by session alone refuses while any unbound launch could still name this session. One no follow can bind (Contains: not
    // headless, and not followed by this host run) never will, so it no longer refuses every session's role, scope or fleet history.
    void Unfinished(string session)
    {
        var now = time.GetTimestamp();
        if (origins.Any(e => e.Value.Process is null && (e.Value.Session.Length == 0 && (e.Value.Headless || Following(e.Key, now))
            || string.Equals(e.Value.Session, session, StringComparison.OrdinalIgnoreCase))))
        { throw new InvalidOperationException("refused: an unfinished launch has no durable process binding"); }
    }

    // #7813: rows were removed only when a fleet resume superseded them, so the record grew with every launch until a save passed
    // MaxBytes and latched every launch off. Only a whole session goes, and only when every row of it is bound to a process proven
    // ended, none holds a recovery: a session with a row left keeps all of them, so dropping one can never make the rest read as
    // all-fleet (IsFleetWorker) or all-agent. A pruned session reads as one no launch here recorded, as a session started elsewhere
    // does: a fleet resume in place of it is refused, and it keeps no role, scope or agent origin (depth unknown, so 1).
    bool Prune(int size)
    {
        if (ended is null || origins.Count == 0) { return false; }
        var drop = origins.Count - (int)(PruneAbove / 2 / ((double)size / origins.Count));
        var removed = 0;
        var sessions = origins.Where(e => e.Value.Session.Length > 0).GroupBy(e => e.Value.Session, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Max(e => e.Value.Process?.StartedAt ?? DateTimeOffset.MaxValue)).Select(g => g.ToArray()).ToList();
        foreach (var rows in sessions)
        {
            if (removed >= drop) { break; }
            if (!rows.All(e => e.Value.Process is { } process && !e.Value.RecoveryPending && Ended(e.Value.Session, process))) { continue; }
            foreach (var row in rows) { origins.Remove(row.Key); }
            removed += rows.Length;
        }
        if (removed > 0) { log($"launch provenance: pruned {removed} record(s) of sessions whose processes have ended"); }
        return removed > 0;
    }

    bool Ended(string session, SessionProcess process)
    {
        try { return ended!(session, process); }
        catch (Exception) { return false; }
    }

    void Check()
    {
        if (unavailable) { throw new InvalidOperationException("refused: launch provenance is unavailable"); }
    }

    void Save()
    {
        if (path is null) { committed?.Invoke(); return; }
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(origins, Json);
            if (bytes.Length > PruneAbove && Prune(bytes.Length)) { bytes = JsonSerializer.SerializeToUtf8Bytes(origins, Json); }
            if (bytes.Length > MaxBytes) { throw new IOException("launch provenance exceeds its size limit"); }
            // #7801: a scanner or indexer briefly holding the file failed this one write, and the latch below then refused every
            // launch until the host restarted. The write is a fresh temporary file and one rename, so it is tried again for the
            // bounded wait the answer ledger uses (#1389); a failure that outlasts it still latches.
            AttemptLedger.Transient(() => { TransactionScratch.Write(path, bytes, MaxBytes + 4096, sharedFolder: true); return 0; }, wait);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            unavailable = true;
            log("launch provenance could not be saved; adoption and further launches are refused");
            throw new InvalidOperationException("refused: launch provenance could not be saved", e);
        }
        committed?.Invoke();
    }
}
