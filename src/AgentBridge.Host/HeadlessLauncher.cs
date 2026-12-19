using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Inbox.Launch;
using AgentBridge.Inbox.Store;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// L3c-2 of headless launch (inbox-contract §6, §7.6; Eng's L5 ruling): a settled launch starts one keeper with nothing inherited but the
// session's environment. Only the process spawned for that request and nonce registers; it names its session (keeper.session), inbox-owned
// before the launch answers Started. Only while agents.headless.copilot is on; the store is the signed-in account's (HostInbox.OrCreate).
public sealed class HeadlessLauncher : IHeadlessLauncher
{
    public const string Off = "agents.headless.copilot is off on this host";
    public const string NotHeld = "this host could not hold the launch's first prompt for its session, so no headless session was started; try again shortly";
    public const string NotComposed = "this host cannot yet deliver a headless session's first prompt, so no headless session was started";

    readonly Func<bool> enabled;
    readonly Func<InboxStore?> store;
    readonly Func<string?> account;
    readonly string root;
    readonly Func<string?> copilot;
    readonly Func<HeadlessStart, IReadOnlyList<string>, KeeperProcess> startKeeper;
    readonly Func<KeeperProcess, bool>? alive;
    // Ends a keeper given up unnamed (F25 #7807); true when it was ended. Null: a keeper is only ever watched, never ended.
    readonly Func<KeeperProcess, bool>? terminate;
    readonly Func<int, ProcessAncestry> ancestry;
    // Every keeper this host started, by launch: the process its session must run under (Owns).
    readonly ConcurrentDictionary<Guid, KeeperProcess> keepers = new();
    readonly Func<DateTimeOffset> clock;
    readonly Action<string> log;
    readonly Lock gate = new();
    // Until its keeper names a session, however long that takes: a commit after the launch stopped waiting still hands over the first prompt.
    readonly ConcurrentDictionary<Guid, Pending> pending = new();
    // Launches given up (one byte each, for the host's life): a late keeper.session is refused (GivenUp), never committed after the give-up.
    readonly ConcurrentDictionary<Guid, byte> abandoned = new();
    (InboxStore Store, HeadlessLaunch Launch, KeeperRegistration Registration)? composed;

    sealed record Pending(HeadlessStart Start, TaskCompletionSource<string> Session)
    {
        public volatile KeeperProcess? Keeper;
        public volatile bool SpawnFailed;
        // The launch's slot proof went stale before its keeper was spawned: refused with the proof's words, nothing started.
        public volatile string? Refusal;
        // A resume's: the suspended session its keeper loads.
        public string? Resume { get; init; }
        // Commit and give-up both take this (CommitClaimed, Abandon): one launch is either accepted or given up, never both.
        public readonly Lock Claim = new();
        public bool Accepted;
        public bool GivenUp;
    }

    public const string GivenUp = "given-up";

    // The keeper starts Copilot and ACP negotiates before it can name a session; past this the launch answers unconfirmed.
    public TimeSpan CommitWait { get; init; } = TimeSpan.FromSeconds(90);
    // Past CommitWait, how often the keeper is looked at until it names a session or is gone (HeadlessStart.Ended).
    public TimeSpan KeeperCheck { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan EndSend { get; init; } = TimeSpan.FromSeconds(5);
    // Past CommitWait, how long a keeper may go on naming no session before it is ended and its launch given up: past the keeper's own
    // negotiation bound (KeeperCommand.NegotiateWithin), so this only catches a keeper hung somewhere else.
    public TimeSpan KeeperGiveUp { get; init; } = TimeSpan.FromMinutes(4);
    // After a composition over a store, when the rows a host restart left starting are given up (HeadlessLaunch's registration grace).
    public TimeSpan SweepAfter { get; init; } = HeadlessLaunch.RegistrationGrace;
    // What the sweep waits on before it runs (tests release it); by default SweepAfter.
    internal Func<Task>? SweepDelay { get; init; }
    // How long a resumed keeper has to load and name its session again (Chief, Dec 15: two minutes each, one at a time).
    public TimeSpan ResumeWait { get; init; } = TimeSpan.FromMinutes(2);
    // A suspended session that was not resumed (session, why): the host pushes it, in its own words.
    public Action<string, string>? ResumeFailed { get; set; }

    // A session's keeper channel (L4): StopOptions.InboxEnd and the inbox's wake reach the keeper through it.
    public KeeperChannels Channels { get; }

    // The forms its keepers reported open (keeper.question, headless ask_user Q3): a person's answer is fenced on them.
    public KeeperQuestions Questions { get; } = new();

    // The first prompt goes through the inbox, never typed (MESSAGING's HostInboxDelivery): held before the keeper is started, then delivered,
    // keyed by the launch request so a repeat is the same operation, on every keeper.session ack (retries included). Unset: nothing is held.
    // False: the prompt could not be held, so the launch is refused before a keeper is started.
    public Func<Guid, string, string, bool>? HoldFirstPrompt { get; set; }
    public Func<Guid, string, CancellationToken, Task>? DeliverFirstPrompt { get; set; }
    public bool Composed => HoldFirstPrompt is not null && DeliverFirstPrompt is not null;

    // store: the signed-in account's store, opened on demand; copilot: the Copilot CLI this host launches; startKeeper: starts
    // `agent-bridge-host keeper <arguments>` for a launch and returns the process it started (KeeperProcesses.Start); alive: whether that
    // keeper still runs (null: not known, so a launch that never names a session is not given up); terminate: ends that keeper.
    public HeadlessLauncher(Func<bool> enabled, Func<InboxStore?> store, Func<string?> account, string root, Func<string?> copilot,
        Func<HeadlessStart, IReadOnlyList<string>, KeeperProcess> startKeeper, Func<DateTimeOffset>? clock = null, Action<string>? log = null,
        Func<KeeperProcess, bool>? alive = null, Func<int, ProcessAncestry>? ancestry = null, Func<KeeperProcess, bool>? terminate = null)
    {
        this.enabled = enabled;
        this.store = store;
        this.account = account;
        this.root = root;
        this.copilot = copilot;
        this.startKeeper = startKeeper;
        this.alive = alive;
        this.terminate = terminate;
        this.ancestry = ancestry ?? ProcessChain.Read;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.log = log ?? (_ => { });
        Channels = new(session => Existing()?.LaunchOf(session)) { Log = this.log };
    }

    // The launch path over the current store; a sign-in to another account composes it again over that account's store.
    (HeadlessLaunch Launch, KeeperRegistration Registration)? Compose()
    {
        if (Existing() is not { } current) { return null; }
        lock (gate)
        {
            if (composed is not { } held || !ReferenceEquals(held.Store, current))
            {
                var spawner = new KeeperSpawner((request, nonce, _) => Task.FromResult(Spawn(request, nonce)));
                var launch = new HeadlessLaunch(current, spawner, clock);
                // Before this composition launches anything: the rows still starting (a keeper of the last incarnation that never registered) are
                // snapshotted and given up after the grace (option (a), Dec 14). Such a keeper is refused here (it was not spawned by this
                // incarnation) and exits; a keeper that had registered replays its registration and reconnects (KeeperLink), never a candidate.
                launch.Reattach();
                composed = held = (current, launch, new KeeperRegistration(launch, spawner, current));
                _ = SweepAsync(launch);
            }
            return (held.Launch, held.Registration);
        }
    }

    // Made on demand only while the switch is on; off, only a store a launch already made is read. A host that never ran the pilot gets none.
    InboxStore? Existing() =>
        enabled() || account() is { Length: > 0 } signedIn && File.Exists(InboxStore.FileOf(root, signedIn)) ? store() : null;

    // At host start: composes over a store a launch already made (never making one, whatever the switch: an empty store of an account later
    // signed out would make HostInbox.Owns fail closed), so a restart's starting rows are swept even if nothing launches or registers afterwards.
    // A store that cannot be opened (corrupt, locked, a newer schema) never stops the host starting: only this pass is lost, and the launch
    // and keeper ops that need the store refuse as before.
    public void Recover()
    {
        if (account() is not { Length: > 0 } signedIn || !File.Exists(InboxStore.FileOf(root, signedIn))) { return; }
        try { Compose(); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"headless: the inbox store could not be opened at host start ({e.GetType().Name}); restart recovery waits for the next composition"); }
    }

    async Task SweepAsync(HeadlessLaunch launch)
    {
        // A failed pass resumes where it stopped (HeadlessLaunch keeps its candidates): tried three times, a grace apart. A pass that ran
        // before the grace (the wall clock set back meanwhile) handles none and leaves them waiting: it is waited out again, not counted.
        for (var failures = 0; failures < 3;)
        {
            try
            {
                await (SweepDelay?.Invoke() ?? Task.Delay(SweepAfter));
                if (await launch.SweepAsync() is > 0 and var given) { log($"headless: {given} launch(es) a host restart left starting were given up (relaunch them)"); }
                if (!launch.Waiting) { return; }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                failures++;
                log(failures < 3 ? $"headless: the restart sweep failed ({e.GetType().Name}); retrying"
                    : $"headless: the restart sweep failed ({e.GetType().Name}); it runs again at the next host start or sign-in");
            }
        }
    }

    public HeadlessLaunch? Launch() => Compose()?.Launch;
    public KeeperRegistration? Registration() => Compose()?.Registration;

    // What a registered keeper is told (none of it secret), known after a host restart so a keeper that outlived it registers again.
    public KeeperHostDetails? Details() =>
        account() is { Length: > 0 } signedIn && copilot() is { Length: > 0 } cli ? new(signedIn, root, cli) : null;

    public string? Named(Guid key) => Existing()?.Launch(key) is { Session: { } named } ? named : null;

    // What LaunchAsync would refuse a new launch for before spawning anything, read without starting or persisting.
    // A store that cannot be opened or measured is a fixed reason, never a throw: the caller then launches typed.
    public string? Admits()
    {
        try
        {
            // Never creates the store (launch.options asks too): one made for an account the host later leaves makes HostInbox.Owns fail
            // closed. A host with no store yet has room.
            return !enabled() ? Off
                : account() is not { Length: > 0 } signedIn ? "this host is not signed in to an account"
                : !Composed ? NotComposed
                : !File.Exists(InboxStore.FileOf(root, signedIn)) ? null
                : store()?.LaunchRoom() is { } full ? $"the headless launch store has no room ({full})" : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return $"the headless launch store could not be read ({e.GetType().Name})";
        }
    }

    // The registered process runs under this launch's keeper: the keeper this host started, or, after a restart, the one its launch row
    // holds. Start times are compared within a second (discovery and the process table read them separately); anything unread is no.
    public bool Owns(Guid key, SessionProcess process)
    {
        if ((keepers.GetValueOrDefault(key) ?? Stored(key)) is not { } keeper || process.StartedAt is not { } at) { return false; }
        static bool Near(DateTimeOffset a, DateTimeOffset b) => (a - b).Duration() <= TimeSpan.FromSeconds(1);
        var chain = ancestry(process.Id).Processes;
        return chain is [var self, ..] && self.Id == process.Id && self.StartedAt is { } own && Near(own, at)
            && chain.Skip(1).Any(p => p.Id == keeper.Pid && p.StartedAt is { } started && Near(started, keeper.StartedAt));
    }

    public bool KeeperAlive(Guid key) => alive is not null && Stored(key) is { } keeper && alive(keeper);

    KeeperProcess? Stored(Guid key)
    {
        return Existing()?.Launch(key)?.Keeper is { } identity ? Process(identity) : null;
    }

    static KeeperProcess? Process(string identity)
    {
        var parts = identity.Split(' ')[0].Split(':');
        return parts.Length == 2 && int.TryParse(parts[0], out var pid) && long.TryParse(parts[1], out var ticks) && ticks is >= 0 and <= 3155378975999999999
            ? new(pid, new DateTimeOffset(ticks, TimeSpan.Zero)) : null;
    }

    public async Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct)
    {
        if (!enabled()) { return new(LaunchOutcome.Refused, Off); }
        if (Launch() is not { } headless) { return new(LaunchOutcome.Refused, "this host is not signed in to an account, so no headless session was started"); }
        // A replay of a launch whose keeper already named its session answers with it, read before anything of this attempt is started.
        if (store()?.Launch(start.Key) is { Session: { } named }) { return new(LaunchOutcome.Started) { Session = named }; }
        // A new launch's first prompt would be dropped while the inbox side is unbound: refused before anything is held or started.
        if (!Composed) { return new(LaunchOutcome.Refused, NotComposed); }
        var waiting = new Pending(start, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!pending.TryAdd(start.Key, waiting)) { return new(LaunchOutcome.Refused, "this launch request is already starting"); }
        abandoned.TryRemove(start.Key, out _);
        // #7803: a prompt that was not held (the account signed out under the launch, or as many launches as are kept already wait for
        // their keepers) was only logged, and the launch went on to answer Started for a session that then sat idle with no instructions.
        if (start.Request.Prompt is { Length: > 0 } prompt && HoldFirstPrompt?.Invoke(start.Key, prompt, start.Peer) == false)
        {
            pending.TryRemove(new(start.Key, waiting));
            return new(LaunchOutcome.Refused, NotHeld);
        }
        var reply = await headless.LaunchAsync(start.Key, ct);
        if (waiting.Refusal is { } refused) { return new(LaunchOutcome.Refused, refused); }
        if (waiting.SpawnFailed) { return new(LaunchOutcome.Failed, "the headless keeper could not be started"); }
        if (reply.Status == AgentBridge.Inbox.Launch.LaunchStatus.Refused)
        {
            pending.TryRemove(new(start.Key, waiting));
            return new(LaunchOutcome.Refused, $"the headless launch was refused ({reply.Refused})");
        }
        // F25 #7807: raced against the keeper's exit, so a keeper that dies before naming a session fails the launch now, not at CommitWait.
        var deadline = Task.Delay(CommitWait, ct);
        while (!waiting.Session.Task.IsCompleted)
        {
            await Task.WhenAny(waiting.Session.Task, deadline, alive is null ? deadline : Task.Delay(KeeperCheck, ct));
            if (waiting.Session.Task.IsCompleted) { break; }
            ct.ThrowIfCancellationRequested();
            if (Gone(waiting) && Abandon(start.Key, waiting) && pending.TryRemove(new(start.Key, waiting)))
            {
                log($"launch {start.Key.ToString("D")[..8]}: the headless keeper ended without naming a session");
                Tell(start.Key, waiting);
                return new(LaunchOutcome.Failed, KeeperEnded);
            }
            if (!deadline.IsCompleted) { continue; }
            log($"launch {start.Key.ToString("D")[..8]}: headless keeper named no session within {CommitWait.TotalSeconds:0} s");
            _ = WatchAsync(start.Key, waiting);
            return new(LaunchOutcome.Unconfirmed, "the headless keeper started, but its session was not seen in time; check the host log");
        }
        return new(LaunchOutcome.Started) { Session = await waiting.Session.Task };
    }

    public const string KeeperEnded = "the headless keeper ended without naming a session";

    bool Gone(Pending waiting) => waiting.Keeper is { } keeper && alive is not null && !alive(keeper);

    void Tell(Guid request, Pending waiting)
    {
        try { waiting.Start.Ended?.Invoke(); }
        catch (Exception e) { log($"launch {request.ToString("D")[..8]}: its launch could not be told: {e.GetType().Name}"); }
    }

    // A keeper given up unnamed (F25 #7807): ended by its pid and start time, so a reused pid is never touched.
    bool End(Guid request, KeeperProcess keeper, string why)
    {
        var ended = false;
        try { ended = terminate?.Invoke(keeper) == true; }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch {request.ToString("D")[..8]}: its keeper could not be ended: {e.GetType().Name}"); }
        log($"launch {request.ToString("D")[..8]}: the headless keeper {why}; it was {(ended ? "ended" : "not ended")}");
        return ended;
    }

    // keeper.session's durable commit, run under its launch's claim: refused (GivenUp) once the launch was given up, and once committed,
    // the launch is never given up (F25 follow-up: the give-up could otherwise end a keeper whose session was just accepted).
    public string? CommitClaimed(Guid request, Func<string?> commit)
    {
        if (!pending.TryGetValue(request, out var waiting)) { return abandoned.ContainsKey(request) ? GivenUp : commit(); }
        lock (waiting.Claim)
        {
            if (waiting.GivenUp) { return GivenUp; }
            var refused = commit();
            if (refused is null) { waiting.Accepted = true; }
            return refused;
        }
    }

    // The give-up's side of the claim: false when the session was already accepted (Committed follows), so the launch is not given up.
    bool Abandon(Guid request, Pending waiting)
    {
        lock (waiting.Claim)
        {
            if (waiting.Accepted || waiting.Session.Task.IsCompleted) { return false; }
            if (!waiting.GivenUp) { waiting.GivenUp = true; abandoned[request] = 0; }
            return true;
        }
    }

    // keeper.session acked (each ack, a retry's too): the session is inbox-owned now, and its held first prompt is delivered.
    public void Committed(Guid request, string session)
    {
        if (pending.TryRemove(request, out var waiting))
        {
            waiting.Session.TrySetResult(session);
            try { waiting.Start.Committed?.Invoke(session); }
            catch (Exception e) { log($"headless session {session[..Math.Min(8, session.Length)]}: its launch could not be told: {e.GetType().Name}"); }
        }
        if (DeliverFirstPrompt is not { } deliver) { return; }
        _ = Task.Run(async () =>
        {
            try { await deliver(request, session, CancellationToken.None); }
            catch (Exception e) { log($"headless session {session[..Math.Min(8, session.Length)]}: first prompt delivery failed: {e.GetType().Name}"); }
        });
    }

    KeeperProcess Spawn(Guid request, Guid nonce)
    {
        if (!pending.TryGetValue(request, out var waiting)) { throw new InvalidOperationException("no launch is waiting for this keeper"); }
        var start = waiting.Start;
        var arguments = new KeeperArguments(request, nonce, start.Directory, start.AllowAll ? AcpPermissions.AllowAll : AcpPermissions.Ask, start.Model, waiting.Resume);
        // The source's slot proof, checked again last thing: stale now, no keeper is started and the launch is refused (it answers that itself,
        // so it is not told Ended, which means a keeper that was started) (#7338 follow-up).
        if (start.StillFresh?.Invoke() is { } stale && pending.TryRemove(new(request, waiting)))
        {
            waiting.Refusal = stale;
            log($"launch {request.ToString("D")[..8]}: its slot proof is no longer fresh; no headless keeper was started");
            throw new InvalidOperationException("the launch's slot proof is no longer fresh");
        }
        KeeperProcess keeper;
        try { keeper = startKeeper(start, arguments.ToArguments()); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Nothing was started: the launch is told now, not left waiting on a keeper that never ran.
            if (pending.TryRemove(new(request, waiting)))
            {
                waiting.SpawnFailed = true;
                log($"launch {request.ToString("D")[..8]}: the headless keeper could not be started: {e.GetType().Name}");
                try { start.Ended?.Invoke(); } catch (Exception told) { log($"launch {request.ToString("D")[..8]}: its launch could not be told: {told.GetType().Name}"); }
            }
            throw;
        }
        keepers[request] = keeper;
        if (waiting.Resume is null) { KeepSpawn(start.Key, start.Directory, start.Model, start.AllowAll, start.Depth); }
        try { start.Spawned?.Invoke(keeper.Pid, keeper.StartedAt); }
        catch (Exception e) { log($"launch {request.ToString("D")[..8]}: its launch could not be told the keeper started: {e.GetType().Name}"); }
        return waiting.Keeper = keeper;
    }

    // What a keeper was spawned with, kept for a resume after an app update: the folder, permissions, model and depth only (the environment,
    // the account's token and the agent credential are made again then, never written). Best effort: one not kept is not resumed.
    string SpawnFile(Guid key) => Path.Combine(root, "launches", key.ToString("N") + ".json");

    bool KeepSpawn(Guid key, string directory, string? model, bool allowAll, int depth)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "launches"));
            var json = new JsonObject { ["cwd"] = directory, ["model"] = model, ["allowAll"] = allowAll, ["depth"] = depth };
            File.WriteAllText(SpawnFile(key), json.ToJsonString());
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"launch {key.ToString("D")[..8]}: its spawn settings could not be kept, so it cannot be resumed: {e.GetType().Name}");
            return false;
        }
    }

    // Convert to headless (inbox-contract §7.6): a typed session whose console has exited becomes a launch born suspended, its input the
    // inbox's, with s kept as its spawn settings for the resume that follows. Null, or why not: then nothing is kept and its input is unchanged.
    public string? Adopt(HeadlessSuspended s)
    {
        string? refused;
        try
        {
            if (Compose() is null || Existing() is not { } current) { return "no inbox store is open"; }
            refused = KeepSpawn(s.Key, s.Directory, s.Model, s.AllowAll, s.Depth)
                ? current.Adopt(s.Key, Guid.NewGuid(), s.Session) : "its spawn settings could not be kept";
        }
        catch (Exception e) when (e is not OutOfMemoryException) { refused = $"the inbox store could not adopt it ({e.GetType().Name})"; }
        if (refused is not null)
        {
            try { File.Delete(SpawnFile(s.Key)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return refused;
    }

    HeadlessSuspended? ReadSpawn(Guid key, string session)
    {
        try
        {
            var json = JsonNode.Parse(File.ReadAllText(SpawnFile(key)));
            return json?["cwd"]?.GetValue<string>() is { } cwd && Path.IsPathFullyQualified(cwd) && json["allowAll"]?.GetValue<bool>() is { } allowAll
                && json["depth"]?.GetValue<int>() is { } depth and (0 or 1)
                ? new(key, session, cwd, json["model"]?.GetValue<string>() is { Length: > 0 } model ? model : null, allowAll, depth) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException) { return null; }
    }

    // The launches an app update suspended, each with its spawn settings; one whose settings were not kept is given up here.
    public IReadOnlyList<HeadlessSuspended> Suspended()
    {
        if (Existing() is not { } current) { return []; }
        var found = new List<HeadlessSuspended>();
        foreach (var (key, session) in current.SuspendedLaunches())
        {
            if (ReadSpawn(key, session) is { } kept) { found.Add(kept); } else { GiveUpResume(key, session, "its spawn settings were not kept"); }
        }
        return found;
    }

    // One suspended launch: a keeper spawned at a fresh nonce loads the session (--resume), registers and names it again within ResumeWait.
    public async Task<string?> ResumeAsync(HeadlessStart start, string session, CancellationToken ct)
    {
        if (Launch() is not { } headless) { return Failed("no inbox store is open"); }
        var waiting = new Pending(start, new(TaskCreationOptions.RunContinuationsAsynchronously)) { Resume = session };
        if (!pending.TryAdd(start.Key, waiting)) { return Failed("its launch is already starting"); }
        // #8439: a refresh's resume is tried again after one that was given up; that give-up must not refuse this keeper's session later.
        abandoned.TryRemove(start.Key, out _);
        var nonce = Guid.NewGuid();
        bool started;
        try { started = await headless.ResumeAsync(start.Key, nonce, ct); }
        catch
        {
            // The row was not changed (or only its nonce): it stays suspended, for the next host start.
            pending.TryRemove(new(start.Key, waiting));
            throw;
        }
        if (!started)
        {
            pending.TryRemove(new(start.Key, waiting));
            return Failed("its keeper could not be started", nonce);
        }
        var until = clock() + ResumeWait;
        while (!waiting.Session.Task.IsCompleted)
        {
            await Task.WhenAny(waiting.Session.Task, Task.Delay(KeeperCheck, ct));
            if (waiting.Session.Task.IsCompleted) { break; }
            var why = waiting.Keeper is { } keeper && alive is not null && !alive(keeper) ? "its keeper ended without loading the session"
                : clock() >= until ? $"it was not loaded within {ResumeWait.TotalSeconds:0} s" : null;
            // A commit that won the race (accepted under the claim, or Committed removed it first) is a resume, not a failure.
            if (why is not null && Abandon(start.Key, waiting) && pending.TryRemove(new(start.Key, waiting)))
            {
                // Still loading past ResumeWait: its keeper is ended too, so it never names the session it gave up.
                if (!Gone(waiting) && waiting.Keeper is { } slow) { End(start.Key, slow, "loaded no session in time"); }
                return Failed(why, nonce);
            }
        }
        return null;

        string Failed(string why, Guid? at = null) { GiveUpResume(start.Key, session, why, at); return why; }
    }

    public void GiveUpResume(Guid key, string session, string reason) => GiveUpResume(key, session, reason, null);

    // An app update's stop, deliveries already held. Owner, Dec 18: an update restarts the host over a headless session's running turn; it
    // never refuses for one (on Dec 18 a machine of working headless sessions could not update all day, since some session was always in a
    // turn). A keeper is its own process, outside any job of the host's, running from a copy of the runtime outside the installation: it
    // outlives the host, keeps its ACP session and its turn, drains on its own timer, and registers again with the new host (KeeperLink). So
    // a keeper is left as it is, in a turn or not, and nothing is refused for it. What the sessions' turns were is kept (UpdateTurns) for the
    // new host to say. Only a keeper that runs from the installation itself (the copy was not available when it started), which the update
    // would end or be held by, is still suspended and asked to end, now whether or not it is in a turn: suspended, its session is resumed
    // by the new host, where a keeper the update ended would leave a registered row nothing ever resumes. The end is sent before the stop
    // is accepted (the host's stop closes the pipes). A keeper it does not reach stays suspended (its link broken, it reconnects, is refused
    // stale-nonce and exits); its session is resumed all the same. Never null: no keeper refuses an update's stop.
    public async Task<KeeperSuspension?> SuspendForUpdateAsync()
    {
        try
        {
            UpdateStopping = true;
            // Whatever an earlier stop kept is this stop's to replace: with no keeper now, none is left for the next host to say.
            UpdateTurns.Write(root, [], log);
            if (Existing() is not { } current) { return new([], true); }
            var named = Channels.Connected().Select(r => current.Launch(r) is { Registered: true, Keeper: { } k, Session: { } s } ? (r, k, s) : default)
                .Where(k => k.k is not null).ToList();
            if (named.Count == 0) { return new([], true); }
            var now = clock();
            // Every keeper is kept, with the process it is (its identity on the launch row): the next host says a turn went on only for
            // that same process, and says of any keeper that does not come back that its session is not running.
            var kept = named.Select(k => new UpdateTurn(k.r, k.s, Channels.TurnOf(k.s, now)?.Turn.Turn, k.k)).ToList();
            var open = kept.Where(t => t.Turn is not null).ToList();
            UpdateTurns.Write(root, kept, log);
            // Not known to run outside the installation is taken as inside: ended and resumed, its session is kept for certain.
            var keepers = named.Where(k => InPackage is { } inside && (Process(k.k) is not { } p || inside(p))).ToDictionary(k => k.r, k => k.k);
            log($"leaving {named.Count - keepers.Count} headless keeper(s) running across the update, {open.Count} session(s) in a turn"
                + (open.Count == 0 ? "" : $" ({string.Join(", ", open.Select(t => t.Session[..Math.Min(8, t.Session.Length)]))})") + "; they register again with the new host");
            if (keepers.Count == 0) { return new([], true); }
            var (_, suspended) = current.SuspendAll([.. keepers.Select(k => (k.Key, k.Value))], overTurns: true);
            using var bound = new CancellationTokenSource(EndSend);
            var sent = await Task.WhenAll(suspended.Select(request => Channels.EndAsync(request, bound.Token)
                .ContinueWith(t => t.IsCompletedSuccessfully && t.Result, TaskScheduler.Default)));
            var missed = sent.Count(s => !s);
            var ended = suspended.Select(request => Process(keepers[request])).OfType<KeeperProcess>().ToList();
            // One the end did not reach stays suspended: it exits when it is refused stale-nonce or the update ends it, and the new host resumes
            // its session either way, so the stop goes ahead.
            log($"suspended {ended.Count} headless keeper(s) that run from the installation for the update; the new host resumes their sessions"
                + (missed == 0 ? "" : $" ({missed} could not be asked to end and exit once refused or ended by the update)"));
            return new(ended, true);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Not a refusal either: the keepers are left as they are, and reconnect.
            log($"headless keepers could not be looked at for the update ({e.GetType().Name}); they are left running and the stop goes ahead");
            return new([], true);
        }
    }

    // Whether a keeper runs from the installation, which an update replaces (Program: KeeperImage.Replaceable). Null: none is looked
    // at, and every keeper is left running.
    public Func<KeeperProcess, bool>? InPackage { get; set; }

    // #8439: a keeper is never replaced by an update, so it runs the release that started it for ever: on Dec 18 keepers one release
    // behind their host held every turn found never to end, lacking a fix that host carried. Which release a keeper runs is read by the
    // host from the keeper's own program (ReleaseOf; Program: KeeperImage.Release), never taken from the keeper: the keepers to find are
    // those of earlier releases, which say nothing, and keeper.register takes exactly three members, so a keeper that said more would be
    // refused by an earlier host (a rollback) and end. Release is this host's own, read the same way; null: nothing is compared.
    public string? Release { get; set; }
    public Func<KeeperProcess, string?>? ReleaseOf { get; set; }
    readonly ConcurrentDictionary<Guid, KeeperSeen> seen = new();
    int olderSaid = -1;

    // keeper.register acked (each ack: a reconnect's too): the host reaches the keeper on this connection, and says which release it runs.
    // A keeper this host started runs this host's release; any other is read. Not read (its process or program gone) is unknown, which
    // counts as another release. Since is kept while the same process stays registered, At is this connection's.
    public void Registered(Guid request, IProtocolChannel channel)
    {
        Channels.Registered(request, channel);
        try
        {
            if (Existing()?.Launch(request) is not { Registered: true, Keeper: { } identity }) { return; }
            var now = clock();
            var keeper = seen.AddOrUpdate(request, _ => new(identity, ReadRelease(request, identity), now, now),
                (_, was) => was.Keeper == identity ? was with { At = now } : new(identity, ReadRelease(request, identity), now, now));
            log($"[keeper-release] launch {request:D} keeper {identity.Split(':')[0]} runs release {keeper.Release ?? "unknown"}"
                + (Release is null || keeper.Release == Release ? "" : $"; this host runs {Release}"));
            var older = OlderKeepers().Count;
            if (Interlocked.Exchange(ref olderSaid, older) != older && Release is not null)
            { log($"[keeper-release] {older} connected headless keeper(s) run another release than this host's ({Release})"); }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch {request.ToString("D")[..8]}: its keeper's release could not be read ({e.GetType().Name})"); }
    }

    string? ReadRelease(Guid request, string identity) =>
        keepers.TryGetValue(request, out var own) && own.Identity == identity ? Release : Process(identity) is { } process ? UpdateTurns.Plain(ReleaseOf?.Invoke(process)) : null;

    // What the host knows of a launch's registered keeper; null before it registered with this host, or once another process holds the row.
    public KeeperSeen? KeeperOf(Guid request) =>
        seen.TryGetValue(request, out var keeper) && Existing()?.Launch(request) is { Registered: true, Keeper: { } identity } && identity == keeper.Keeper ? keeper : null;

    // The connected keepers, each with its named session, that run another release than this host's, or one that could not be read.
    public IReadOnlyList<(Guid Request, string Session, KeeperSeen Keeper)> OlderKeepers()
    {
        if (Release is null || Existing() is not { } current) { return []; }
        return [.. Channels.Connected().Select(r => current.Launch(r) is { Registered: true, Keeper: { } k, Session: { } s } && seen.TryGetValue(r, out var was)
            && was.Keeper == k && was.Release != Release ? (r, s, was) : default).Where(k => k.s is not null)];
    }
    // How long the new host gives the keepers that were in a turn to register again before it says which did.
    public TimeSpan CameBackWithin { get; init; } = TimeSpan.FromMinutes(2);
    // #8439, a keeper refreshed to this host's release (KeeperRefresh decides when): its one keeper is suspended and asked to end, as an
    // update's stop does for a keeper that runs from the installation, and its session is resumed under a new keeper by the same path.
    // quiet: only if nothing is in its hands by the store's own reading, in the transaction that suspends it (InboxStore.SuspendQuiet);
    // otherwise over its turn, the turn's receipt left as it is. Null: not suspended (it was not quiet, or its row is another's now).
    public async Task<KeeperProcess?> SuspendForRefreshAsync(Guid request, string keeper, bool quiet)
    {
        if (Existing() is not { } current || Process(keeper) is not { } process) { return null; }
        // Marked first: from the suspension on, a resume of this launch that fails is the refresh's to try again (GiveUpResume).
        refreshing[request] = 0;
        if (!(quiet ? current.SuspendQuiet(request, keeper) : current.SuspendAll([(request, keeper)], overTurns: true).Suspended.Count == 1))
        {
            refreshing.TryRemove(request, out _);
            return null;
        }
        // Not reached, it is asked again (KeeperRefresh); its session is resumed only after it has exited.
        await AskToEndAsync(request);
        return process;
    }

    readonly ConcurrentDictionary<Guid, byte> refreshing = new();
    public void Refreshed(Guid request) => refreshing.TryRemove(request, out _);
    // Whether the launch still waits for a keeper to resume it; false once it was resumed, ended or given up some other way.
    public bool AwaitsResume(Guid request) => Existing()?.Launch(request) is { Suspended: true };
    public bool Resumable(Guid request, string session) => ReadSpawn(request, session) is not null;
    // Not known to have exited is still running: nothing is resumed beside a keeper that may hold its session's drain and runtime.
    public bool Running(KeeperProcess keeper) => alive?.Invoke(keeper) != false;
    // keeper.end again, for a keeper that has not exited: it is never ended by its pid for a refresh (KeeperRefresh says why).
    public async Task<bool> AskToEndAsync(Guid request)
    {
        using var bound = new CancellationTokenSource(EndSend);
        try { return await Channels.EndAsync(request, bound.Token); }
        catch (OperationCanceledException) { return false; }
    }
    // One suspended launch with its spawn settings, or null; unlike Suspended, it gives up nothing.
    public HeadlessSuspended? SuspendedLaunch(Guid request) => Existing()?.Launch(request) is { Suspended: true, Session: { } session } ? ReadSpawn(request, session) : null;
    // An update's stop is under way (cleared if it is given back): nothing is refreshed then, since a suspended row is the next host's.
    public bool UpdateStopping { get; private set; }

    // A refresh's resume that failed is never marked failed: the row goes back to suspended, at a new nonce, so a keeper that registered
    // for it and did not load the session can name nothing, and its settings stay for the next try.
    void Resuspend(Guid key)
    {
        try { if (Existing() is { } current && current.Launch(key) is { Registered: true, Keeper: { } late }) { current.Suspend(key, late); } }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch {key.ToString("D")[..8]}: its row could not be put back to suspended ({e.GetType().Name})"); }
    }

    // After an update's restart: the sessions that had a turn running across it, or whose keeper is gone, and what became of each keeper.
    public Action<IReadOnlyList<(UpdateTurn Turn, KeeperFate Fate, string What)>>? TurnsAcrossUpdate { get; set; }

    // An update's stop given back: the host keeps running, so there is nothing for a next host to say.
    public void UpdateAbandoned() { UpdateStopping = false; UpdateTurns.Take(root, log); }

    // The new host, once its pipe serves: what the last one kept of the turns it restarted over is read once and said. A keeper still
    // alive reconnects within its backoff (30 s at most); one that has not by CameBackWithin is said so, its turn's outcome unknown: its
    // receipt stays as its keeper left it (reconciling), never called processed and never sent again from here.
    public async Task ReportUpdateTurnsAsync(CancellationToken ct)
    {
        if (UpdateTurns.Take(root, log) is not { Count: > 0 } turns) { return; }
        var until = clock() + CameBackWithin;
        // Review of #8396: a connection for the launch was taken for the turn going on, though a keeper ended and resumed for the update
        // registers under the same launch. The turn went on only in the very process that held it; a suspended or newly registered row
        // is a resumed session, whose turn did not carry over. Gone: ended with the host (a keeper the host's job held) or by the update.
        KeeperFate Fate(UpdateTurn t) => Existing()?.Launch(t.Request) is not { } row ? KeeperFate.Gone : row.Suspended ? KeeperFate.Resumed
            : !Channels.Connected().Contains(t.Request) ? KeeperFate.Gone : row.Keeper == t.Keeper ? KeeperFate.Same : KeeperFate.Resumed;
        // A capture showed the notice over-claiming: "the turn went on" was said from the reconnect alone, though a keeper that comes back
        // may hold a turn that never ends (the adapter closes a turn only on the prompt's response). Only what its keeper reports over the
        // new connection is said: that turn still open, no longer open, or nothing reported yet. Its report is waited for like its return.
        bool Unsaid(UpdateTurn t) => Fate(t) == KeeperFate.Gone || (Fate(t) == KeeperFate.Same && t.Turn is not null && !Channels.Heard(t.Request));
        while (turns.Any(Unsaid) && clock() < until) { await Task.Delay(KeeperCheck, ct); }
        var said = turns.Select(t => (t, Fate(t))).Where(t => t.t.Turn is not null || t.Item2 == KeeperFate.Gone).Select(t => (t.t, t.Item2, t.Item2 switch
        {
            KeeperFate.Same => "its keeper is connected again; " + (!Channels.Heard(t.t.Request) ? "it has not yet reported whether the turn that was running is still open"
                : Channels.TurnOf(t.t.Session, clock())?.Turn.Turn == t.t.Turn ? "the turn that was running is still open" : "the turn that was running has since ended"),
            KeeperFate.Resumed => "the session was resumed under a new keeper; the turn that was running did not carry over, and its outcome is unknown",
            _ => $"its keeper has not connected again in {CameBackWithin.TotalSeconds:0} s (it ended with the host or by the update); the session is not running"
                + (t.t.Turn is null ? "" : ", the turn's outcome is unknown") + "; resume it from Launch",
        })).ToList();
        if (said.Count == 0) { return; }
        foreach (var (t, _, what) in said)
        {
            log($"[keeper-update-turn] session {t.Session[..Math.Min(8, t.Session.Length)]} " + (t.Turn is null ? "had no turn running" : $"had turn {t.Turn} running")
                + $" when the host restarted for the update: {what}");
        }
        try { TurnsAcrossUpdate?.Invoke(said); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"the turns running across the update could not be said: {e.GetType().Name}"); }
    }

    // An update's stop given back: the suspended sessions are resumed only once their old keepers have exited (a keeper holds its session's
    // drain until it exits, and one the end did not reach exits only once its link breaks), however long that takes.
    public async Task KeepersEndedAsync(IReadOnlyList<KeeperProcess> ended, CancellationToken ct)
    {
        if (alive is null) { return; }
        var told = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (ended.Any(alive))
        {
            if (DateTimeOffset.UtcNow > told) { log("headless keepers suspended for an abandoned update have not exited yet; their sessions resume once they do"); told = DateTimeOffset.MaxValue; }
            await Task.Delay(KeeperCheck, ct);
        }
    }

    // From the resume's nonce, or a still-suspended row's (taken now): marked resume-failed, so it is never loaded again. A keeper that
    // registered meanwhile is ended. Another state having won (resumed, given up) changes nothing.
    void GiveUpResume(Guid key, string session, string reason, Guid? nonce)
    {
        // #8439: "tried, give up" is never remembered for a refresh; KeeperRefresh says the failure and tries again.
        if (refreshing.ContainsKey(key)) { Resuspend(key); return; }
        bool marked;
        try
        {
            var current = Existing();
            marked = current is not null && (nonce is { } at && current.FailResume(key, at)
                || current.Launch(key) is { Suspended: true } && Guid.NewGuid() is var fresh && current.Resume(key, fresh) && current.FailResume(key, fresh));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            log($"{KeeperServe.ResumeFailedCode} launch {key.ToString("D")[..8]}: its suspended row could not be marked ({e.GetType().Name}); {reason}");
            marked = false;
        }
        if (!marked) { return; }
        log($"{KeeperServe.ResumeFailedCode} launch {key.ToString("D")[..8]}: session {session[..Math.Min(8, session.Length)]} was not resumed after the app update: {reason}");
        _ = Channels.EndAsync(session, CancellationToken.None).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        try { File.Delete(SpawnFile(key)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        try { ResumeFailed?.Invoke(session, reason); }
        catch (Exception e) { log($"launch {key.ToString("D")[..8]}: its session's error could not be raised: {e.GetType().Name}"); }
    }

    // A launch past CommitWait: once its keeper is gone without naming a session, the launch is told (HeadlessStart.Ended) and forgotten.
    // Still unnamed past KeeperGiveUp, the keeper is ended (F25 #7807), and its exit, seen at the next look, gives the launch up.
    async Task WatchAsync(Guid request, Pending waiting)
    {
        if (alive is null) { return; }
        var until = clock() + KeeperGiveUp;
        var (tried, ended) = (false, false);
        while (pending.TryGetValue(request, out var still) && ReferenceEquals(still, waiting))
        {
            if (Gone(waiting) && Abandon(request, waiting) && pending.TryRemove(new(request, waiting)))
            {
                log($"launch {request.ToString("D")[..8]}: {KeeperEnded}");
                Tell(request, waiting);
                return;
            }
            if (!ended && terminate is not null && clock() >= until && waiting.Keeper is { } hung && Abandon(request, waiting))
            {
                if (!tried) { ended = End(request, hung, $"named no session within {(CommitWait + KeeperGiveUp).TotalSeconds:0} s"); }
                else { try { ended = terminate(hung); } catch (Exception e) when (e is not OutOfMemoryException) { log($"launch {request.ToString("D")[..8]}: its keeper could not be ended: {e.GetType().Name}"); } }
                tried = true;
            }
            await Task.Delay(KeeperCheck);
        }
    }
}

// HeadlessLauncher.SuspendForUpdateAsync: the suspended keepers' processes, and whether every one of them was asked to end.
public sealed record KeeperSuspension(IReadOnlyList<KeeperProcess> Ended, bool Complete);

// A launch's registered keeper as this host knows it: the process (its identity on the launch row), the release it runs (null: not
// read), when that process first registered with this host, and when it registered over its present connection.
public sealed record KeeperSeen(string Keeper, string? Release, DateTimeOffset Since, DateTimeOffset At);

// What became of a keeper across an update's restart: the same process connected again, another one resumed the session, or none.
public enum KeeperFate { Same, Resumed, Gone }

// Where a keeper's program is: in a folder an update replaces, elsewhere (the runtime copy), or not readable.
public static class KeeperImage
{
    // Review of #8396: only the host's own payload folder was looked at, so a keeper running from another payload of the same
    // installation (an older slot, or current beside a slot) was left to be ended by the update. What an update removes or replaces is
    // the payloads: <root>\current and everything under <root>\slots, where <root> is the folder above the host's own payload. Not the
    // whole root: the runtime copy keepers are meant to run from may itself be beside them under it. No such layout: the host's folder.
    public static IReadOnlyList<string> Payloads(string own)
    {
        own = Path.TrimEndingDirectorySeparator(Path.GetFullPath(own));
        var parent = Path.GetDirectoryName(own);
        var installation = string.Equals(Path.GetFileName(own), "current", StringComparison.OrdinalIgnoreCase) ? parent
            : string.Equals(Path.GetFileName(parent), "slots", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(parent) : null;
        return installation is null ? [own] : [Path.Combine(installation, "current"), Path.Combine(installation, "slots")];
    }

    public static bool Replaceable(string image, string own) => Payloads(own).Any(folder => Under(image, folder));

    public static bool? InFolder(KeeperProcess keeper, string folder) => Image(keeper) is { } image ? Replaceable(image, folder) : null;

    // The keeper's program; null when its process is gone or cannot be read.
    static string? Image(KeeperProcess keeper)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(keeper.Pid);
            // The pid may be another process's by now: only the one that started when the keeper did is read.
            return (process.StartTime.ToUniversalTime() - keeper.StartedAt.UtcDateTime).Duration() > TimeSpan.FromSeconds(1) ? null : process.MainModule?.FileName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }

    public const string Library = "agent-bridge-host.dll";

    // #8439: the release a keeper runs is the product version of the host library beside its program. The runtime copy is one release's
    // whole payload in a folder named by its content (SessionConsoleImage), so it is never rewritten under a running keeper.
    public static string? Release(KeeperProcess keeper) => Image(keeper) is { } image && Path.GetDirectoryName(image) is { } folder ? Version(Path.Combine(folder, Library)) : null;

    // Without the build's commit ("+..."), as the host's own version is said everywhere else; null when the file has none or cannot be read.
    public static string? Version(string library)
    {
        try { return System.Diagnostics.FileVersionInfo.GetVersionInfo(library).ProductVersion?.Split('+')[0] is { Length: > 0 } version ? version : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public static bool Under(string image, string folder) =>
        Path.GetFullPath(image).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}

// A headless session's keeper when the host stopped for an update: its launch, session, the turn it had running (null: none), and the
// keeper process itself, as its launch row named it (pid and start time), which a keeper resumed for the session never shares.
public sealed record UpdateTurn(Guid Request, string Session, string? Turn, string? Keeper = null);

// What a host stopping for an update keeps of those turns, for the host that starts after it: one small file in the inbox folder, written
// before the stop is accepted and read once (then deleted). Not kept, the next host says nothing; nothing else depends on it.
public static class UpdateTurns
{
    public const string FileName = "update-turns.json";
    public const int MaxBytes = 256 * 1024;

    // Letters, digits, and - . _ : only, 64 at most; null when nothing is left.
    public static string? Plain(string? text) =>
        text is null ? null : new string([.. text.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or ':').Take(64)]) is { Length: > 0 } plain ? plain : null;

    public static void Write(string folder, IReadOnlyList<UpdateTurn> turns, Action<string> log)
    {
        try
        {
            var path = Path.Combine(folder, FileName);
            if (turns.Count == 0) { File.Delete(path); return; }
            Directory.CreateDirectory(folder);
            File.WriteAllText(path, JsonSerializer.Serialize(turns));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"the turns running across the update could not be kept ({e.GetType().Name}); the next host will not say them"); }
    }

    // Read and deleted: said once, by one host.
    public static IReadOnlyList<UpdateTurn>? Take(string folder, Action<string> log)
    {
        var path = Path.Combine(folder, FileName);
        try
        {
            if (!File.Exists(path)) { return null; }
            // It only ever makes a notice, so one too large to be this host's own writing is no record; and what it holds is said in a
            // log and a notice, so only plain id characters of it are kept.
            var size = new FileInfo(path).Length;
            var text = size <= MaxBytes ? File.ReadAllText(path) : null;
            File.Delete(path);
            if (text is null) { log($"the turns running across the update were not read: the record is {size} bytes"); return null; }
            return JsonSerializer.Deserialize<List<UpdateTurn>>(text)?.Where(t => t is not null && t.Request != Guid.Empty).Take(256)
                .Select(t => t with { Session = Plain(t.Session) ?? "", Turn = Plain(t.Turn) }).Where(t => t.Session.Length > 0).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            log($"the turns running across the update could not be read ({e.GetType().Name})");
            return null;
        }
    }
}
