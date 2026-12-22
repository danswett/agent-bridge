using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Inbox.Launch;
using AgentBridge.Inbox.Store;
using AgentBridge.Local;
using AgentBridge.Protocol;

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
    // #8945 (c): launches a person's update holds now: suspended, but not to be resumed (their hold gives them back, or the update suspends them).
    readonly ConcurrentDictionary<Guid, byte> holding = new();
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
    // The folder holding every profile (Identity.DefaultRoot): profiles share the user's Copilot home by default, so retention keeps the
    // sessions any profile's keepers would resume, not only this one's. Unset: only this profile's inbox is read.
    public string? Profiles { get; init; }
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
    public bool Owns(Guid key, SessionProcess process) =>
        (keepers.GetValueOrDefault(key) ?? Stored(key)) is { } keeper && process.StartedAt is { } at && Under(ancestry(process.Id).Processes, process.Id, at, keeper);

    static bool Near(DateTimeOffset a, DateTimeOffset b) => (a - b).Duration() <= TimeSpan.FromSeconds(1);

    static bool Under(IReadOnlyList<PeerProcess> chain, int pid, DateTimeOffset at, KeeperProcess keeper) =>
        chain is [var self, ..] && self.Id == pid && self.StartedAt is { } own && Near(own, at)
            && chain.Skip(1).Any(p => p.Id == keeper.Pid && p.StartedAt is { } started && Near(started, keeper.StartedAt));

    // #8665: each `copilot --acp` runtime discovery lists that runs under a registered keeper (as Owns reads it), with the session that keeper
    // named. A resumed keeper's runtime takes no lock and names no session, so without this its session left the registry and the runtime
    // was logged unaccounted. A store that cannot be read names none (said once until it reads again).
    public IReadOnlyDictionary<int, string> SessionsOf(IReadOnlyList<AgentProcess> runtimes)
    {
        var found = new Dictionary<int, string>();
        try
        {
            if (Existing()?.NamedKeepers() is not { Count: > 0 } named) { sessionsUnread = false; return found; }
            var kept = named.Select(n => (Keeper: Process(n.Keeper), n.Session)).Where(n => n.Keeper is not null).ToList();
            foreach (var runtime in runtimes)
            {
                if (runtime.StartedAt is not { } at) { continue; }
                var chain = ancestry(runtime.Id).Processes;
                if (kept.FirstOrDefault(n => Under(chain, runtime.Id, at, n.Keeper!)) is { Session: { } session }) { found[runtime.Id] = session; }
            }
            sessionsUnread = false;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (!sessionsUnread) { log($"headless: the keepers' sessions could not be read for discovery ({e.GetType().Name})"); }
            sessionsUnread = true;
        }
        return found;
    }

    volatile bool sessionsUnread;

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
    public IReadOnlyList<HeadlessSuspended> Suspended() => SuspendedWhere(key => !refreshOwned.ContainsKey(key));
    public HeadlessSuspended? Refreshed(Guid key) => SuspendedWhere(k => k == key).FirstOrDefault();

    IReadOnlyList<HeadlessSuspended> SuspendedWhere(Func<Guid, bool> take)
    {
        if (Existing() is not { } current) { return []; }
        var found = new List<HeadlessSuspended>();
        foreach (var (key, session) in current.SuspendedLaunches())
        {
            if (holding.ContainsKey(key) || !take(key)) { continue; }
            if (ReadSpawn(key, session) is { } kept) { found.Add(kept); } else { GiveUpResume(key, session, "its spawn settings were not kept"); }
        }
        return found;
    }

    // Every account's store, read-only (the signed-in one too, never opened as a store here): the sessions retention must not archive.
    public IReadOnlySet<string>? SuspendedSessions()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // Listed, not probed with Exists: Exists answers false for a folder or file it cannot read, which would read as none suspended.
            // Another profile's folder without an inbox has none; one that cannot be listed throws, and the pass decides nothing.
            var others = Profiles is null ? [] : Directory.GetDirectories(Profiles)
                .Where(p => AgentBridge.Transport.Identity.IsValidProfile(Path.GetFileName(p)))
                .SelectMany(p => Directory.GetDirectories(p, "inbox"))
                .Where(i => !string.Equals(Path.GetFullPath(i), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var inbox in (string[])[root, .. others])
            {
                string[] stores;
                try { stores = Directory.GetDirectories(inbox); }
                catch (DirectoryNotFoundException) when (!Directory.Exists(inbox)) { continue; }
                foreach (var store in stores.Where(d => InboxStore.IsStoreFolder(Path.GetFileName(d))))
                {
                    foreach (var file in Directory.EnumerateFiles(store, "inbox.db")) { found.UnionWith(InboxStore.SuspendedSessions(file)); }
                }
            }
            return found;
        }
        catch (Exception e)
        {
            log($"headless: suspended sessions unreadable ({e.GetType().Name})");
            return null;
        }
    }

    // One suspended launch: a keeper spawned at a fresh nonce loads the session (--resume), registers and names it again within ResumeWait.
    public async Task<string?> ResumeAsync(HeadlessStart start, string session, CancellationToken ct)
    {
        if (Launch() is not { } headless) { return Failed("no inbox store is open"); }
        var waiting = new Pending(start, new(TaskCreationOptions.RunContinuationsAsynchronously)) { Resume = session };
        // Q2 on #8626: a key already resuming (the update's given-back bulk resume and a refresh can both reach it) is left to that resume; this
        // one steps aside and gives nothing up, since the row, its nonce and its spawn settings are the first resume's.
        if (!pending.TryAdd(start.Key, waiting)) { return "its resume is already starting"; }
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

    // An app update's stop, deliveries already held: the keepers connected now are suspended, all or none (InboxStore.SuspendAll), and asked to
    // end, so the update can replace the files they run from; the new host resumes their sessions. False while a session is in a turn: the
    // update waits for it (Chief, Dec 15: no turn is interrupted). A keeper not connected now is not suspended, and the update waits for it.
    // The end is sent before the stop is accepted (the host's stop closes the pipes). A keeper it does not reach stays suspended (its link
    // broken, it reconnects, is refused stale-nonce and exits) and the stop is refused (Complete false): all of them are then resumed as after
    // an abandoned stop. Busy throws TurnsBusyException naming the turn (#9039); null if the keepers could not be suspended.
    public async Task<KeeperSuspension?> SuspendForUpdateAsync(TurnHold? held = null, CancellationToken ct = default)
    {
        if (!suspending.Wait(0)) { held?.Dispose(); log("not stopping for the update yet: a headless keeper is being refreshed"); return null; }
        List<KeeperHold> holds = [];
        try
        {
            // Q2 GPT on #8626: a refresh still waiting for its keeper (its row suspended, so not among these) is waited for too when the stop
            // is given back; otherwise the bulk resume would start its session while the old keeper still holds the drain.
            KeeperProcess[] refreshing = ending is { Process: { } p } ? [p] : [];
            // #8697: a refreshed keeper with no process identity has nothing to wait for by process; the update waits until its channel closes.
            if (ending is { Process: null } e && Channels.Connected().Contains(e.Request))
            {
                log($"not stopping for the update yet: refreshed headless keeper {e.Request:D} has no process identity and is still connected");
                held?.Dispose();
                return null;
            }
            if (Existing() is not { } current) { return Took(new(refreshing, true)); }
            var keepers = Connected(current);
            IReadOnlyList<Guid> suspended;
            if (held is null)
            {
                if (keepers.Count == 0) { return Took(new(refreshing, true)); }
                var (busy, all) = current.SuspendAll([.. keepers.Select(k => (k.Key, k.Value))]);
                if (busy is not null)
                {
                    var why = $"headless session {busy[..Math.Min(8, busy.Length)]} is in a turn";
                    log($"not stopping for the update yet: {why}");
                    throw new TurnsBusyException(1, why);
                }
                suspended = all;
            }
            else
            {
                // #8864: the sessions a person's update held before the fence, and any launched since, idle now or the stop is refused.
                holds.AddRange(held.Take());
                var (busy, late) = current.SuspendIdle([.. keepers.Where(k => holds.All(h => h.Request != k.Key)).Select(k => (k.Key, k.Value))]);
                holds.AddRange(late);
                Holding(late);
                if (busy.Count > 0)
                {
                    log($"not stopping for the update yet: {busy.Count} headless session(s) began a turn while it waited");
                    GiveBack(current, holds);
                    throw new TurnsBusyException(busy.Count,
                        $"{busy.Count} headless session{(busy.Count == 1 ? "" : "s")} began a turn while the update waited", resumed: true);
                }
                foreach (var h in holds) { keepers[h.Request] = h.Keeper; }
                suspended = [.. holds.Select(h => h.Request)];
                foreach (var h in holds) { holding.TryRemove(h.Request, out _); }
                holds = [];
                if (suspended.Count == 0) { return Took(new(refreshing, true)); }
            }
            using var bound = new CancellationTokenSource(EndSend);
            var sent = await Task.WhenAll(suspended.Select(request => Channels.EndAsync(request, bound.Token)
                .ContinueWith(t => t.IsCompletedSuccessfully && t.Result, TaskScheduler.Default)));
            var missed = sent.Count(s => !s);
            var ended = suspended.Select(request => Process(keepers[request])).OfType<KeeperProcess>().Concat(refreshing).ToList();
            log(missed == 0 ? $"suspended {ended.Count} headless keeper(s) for the update; the new host resumes their sessions"
                : $"not stopping for the update yet: {missed} suspended headless keeper(s) could not be asked to end; all are resumed once they have exited");
            return Took(new(ended, missed == 0));
        }
        catch (Exception e) when (e is not OutOfMemoryException and not TurnsBusyException)
        {
            if (holds.Count > 0 && Existing() is { } current) { GiveBack(current, holds); }
            log($"not stopping for the update yet: headless keepers could not be suspended ({e.GetType().Name})");
            return null;
        }
        finally { suspending.Release(); }

        // Copilot on #8626: the update now owns the pending refresh's keeper (it is among those ended), so no later tick resumes it under a
        // stopping host; a stop given back resumes it with the other suspended sessions once its keeper has exited, so Suspended lists it again.
        KeeperSuspension Took(KeeperSuspension suspension)
        {
            if (ending is { } taken) { refreshOwned.TryRemove(taken.Request, out _); } Unclaim();
            ending = null;
            return suspension;
        }
    }

    // #8439 part 2: taken by an update's suspension and by a refresh, held only while either sends its end or resumes, never while a keeper exits.
    readonly SemaphoreSlim suspending = new(1, 1);
    // Older keepers seen in a turn, from when; one past NeverIdleAfter is reported once (reported), never ended (#8600 open).
    readonly ConcurrentDictionary<Guid, DateTimeOffset> notIdle = new();
    readonly ConcurrentDictionary<Guid, byte> reported = new();
    // Launches a refresh suspended; Suspended leaves them out until their own keeper exited and the refresh resumed them (or the host restarts).
    readonly ConcurrentDictionary<Guid, byte> refreshOwned = new();
    // Launches a refresh passed over because their spawn settings were not kept (reported once each).
    readonly ConcurrentDictionary<Guid, byte> unkept = new();
    // The host's delivery gate (Program); null in tests that do not share one.
    public DeliveryGate? Gate { get; init; }
    // Ha3Ek: the delivery claim the refresh holds on its launch's session, from its suspension until the refresh gives the launch up.
    (string Session, Guid Claim)? refreshClaim;
    void Unclaim()
    {
        if (refreshClaim is { } held) { Gate?.Release(held.Session, held.Claim); }
        refreshClaim = null;
    }
    public static readonly TimeSpan NeverIdleAfter = TimeSpan.FromMinutes(30);
    // The refresh whose keeper was asked to end and has not yet exited: later ticks resume it once it has, and start no other meanwhile.
    // Suspension replaced its nonce, so it cannot be undone; the session resumes once the keeper is gone, here or at the next host start.
    (Guid Request, KeeperProcess? Process, string Release, DateTimeOffset Since, bool Told, int Tries)? ending;
    // How long a refreshed keeper may take to exit before that is logged (once); the refresh keeps waiting for it.
    public TimeSpan RefreshExit { get; init; } = TimeSpan.FromMinutes(1);
    // #8638: how many ticks may try a refreshed session's resume before it is left, logged once, for the next host start's resume.
    public int ResumeTries { get; init; } = 3;

    // #8439 part 2: one connected keeper on a release older than current, between turns, is suspended (none while its session has a turn in
    // flight) and asked to end; once it has exited (on this tick or a later one) it is resumed alone by resume. The launch resumed, or null.
    // A keeper in a turn is left as it is; one never between turns past NeverIdleAfter is reported once.
    public async Task<Guid?> RefreshAsync(string current, Func<Guid, CancellationToken, Task> resume, CancellationToken ct)
    {
        if (!suspending.Wait(0)) { return null; }
        try
        {
            if (ending is { } pending) { return await ResumeEndedAsync(pending); }
            if (Existing() is not { } store) { return null; }
            var older = Channels.Releases(current).Older;
            foreach (var gone in notIdle.Keys.Except(older)) { notIdle.TryRemove(gone, out _); reported.TryRemove(gone, out _); unkept.TryRemove(gone, out _); }
            var now = clock();
            foreach (var request in older)
            {
                if (store.Launch(request) is not { Registered: true, Keeper: { } keeper, Session: { } session }) { continue; }
                // Ha3GQ: a launch whose spawn settings were never kept could not be resumed, so its healthy keeper is never ended for a refresh.
                if (ReadSpawn(request, session) is null)
                {
                    if (unkept.TryAdd(request, 0)) { log($"[keeper-release] launch {request:D}: its spawn settings were not kept; it is not refreshed"); }
                    continue;
                }
                // Ha3Ek: the session's delivery claim is held from the suspension until the refresh gives the launch up (resumed, given up or
                // taken by an update), so a person's end (StopService) is busy meanwhile rather than satisfied by this keeper's exit and then
                // undone by the resume. A session someone else holds is not refreshed on this tick.
                var claim = Guid.NewGuid();
                if (Gate is { } claims && !claims.TryClaim(session, claim)) { continue; }
                if (Gate is not null) { refreshClaim = (session, claim); }
                try
                {
                    // Q2: the candidate was taken before the claim; a keeper a person's end (claimed and released first) already asked to end, or
                    // that closed since, is exiting, never resumed. A reconnect since on the current release needs no refresh.
                    if (!Channels.Live(request) || !Channels.Releases(current).Older.Contains(request)) { Unclaim(); continue; }
                    if (Channels.TurnOf(session, now) is null)
                    {
                        // Owned by this refresh before it is suspended: a bulk resume (the ending keeper's LinkLost) never starts it too.
                        refreshOwned[request] = 0;
                        var (busy, suspended) = store.SuspendAll([(request, keeper)]);
                        if (busy is null && suspended.Count == 1)
                        {
                            notIdle.TryRemove(request, out _);
                            var release = Channels.ReleaseOf(request) ?? "unknown";
                            ending = (request, Process(keeper), release, now, false, 0);
                            await AskToEndAsync(request, release);
                            return await ResumeEndedAsync(ending.Value);
                        }
                        refreshOwned.TryRemove(request, out _);
                    }
                }
                // A throw before the refresh owns a pending end gives the launch up; once ending is set, its resume gives it up.
                catch when (ending is null) { refreshOwned.TryRemove(request, out _); Unclaim(); throw; }
                Unclaim();
                var since = notIdle.GetOrAdd(request, now);
                if (now - since >= NeverIdleAfter && reported.TryAdd(request, 0))
                {
                    log($"[keeper-release] launch {request:D} on release {Channels.ReleaseOf(request) ?? "unknown"} has not been between turns for" +
                        $" {(now - since).TotalMinutes:0} min; it is not refreshed while a turn is open");
                }
            }
            return null;

            // A send that throws is one not sent: the keeper is then resumed only once it has exited (its link breaks at the latest at the next stop).
            async Task AskToEndAsync(Guid request, string release)
            {
                try
                {
                    using var bound = new CancellationTokenSource(EndSend);
                    if (await Channels.EndAsync(request, bound.Token)) { return; }
                    log($"[keeper-release] launch {request:D}: its keeper on release {release} could not be asked to end; it is resumed once that keeper has exited");
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    log($"[keeper-release] launch {request:D}: its keeper on release {release} could not be asked to end ({e.GetType().Name}); it is resumed once that keeper has exited");
                }
            }

            async Task<Guid?> ResumeEndedAsync((Guid Request, KeeperProcess? Process, string Release, DateTimeOffset Since, bool Told, int Tries) e)
            {
                // #8638: a keeper with no process identity is gone once its channel has closed, as it holds the session's drain until it exits.
                if (e.Process is { } process ? alive is not null && alive(process) : Channels.Connected().Contains(e.Request))
                {
                    if (!e.Told && clock() - e.Since >= RefreshExit)
                    {
                        ending = e with { Told = true };
                        log($"[keeper-release] launch {e.Request:D}: its keeper on release {e.Release} has not exited; its session resumes once it has, or at the next host start");
                    }
                    return null;
                }
                log($"[keeper-release] launch {e.Request:D}: its keeper on release {e.Release} ended between turns; resuming it on {current}");
                var retrying = false;
                try { await resume(e.Request, ct); }
                catch (Exception x) when (x is not OutOfMemoryException && !(x is OperationCanceledException && ct.IsCancellationRequested))
                {
                    // #8638: each tick tries again until ResumeTries have failed; the row stays suspended for the next host start's resume.
                    if (e.Tries + 1 < ResumeTries) { retrying = true; ending = e with { Tries = e.Tries + 1 }; throw; }
                    ending = null;
                    log($"[keeper-release] launch {e.Request:D}: its session could not be resumed on {current} after {ResumeTries} tries" +
                        $" ({x.GetType().Name}); it resumes at the next host start");
                    return null;
                }
                // A retry keeps it owned, so no bulk resume starts it meanwhile; any other way out (a cancellation too) gives it up.
                finally { if (!retrying) { ending = null; refreshOwned.TryRemove(e.Request, out _); Unclaim(); } }
                ending = null;
                return e.Request;
            }
        }
        finally { suspending.Release(); }
    }

    // #8439 part 4: each connected keeper's release, by its session, as the session's row shows it.
    readonly ConcurrentDictionary<string, SessionKeeper> shownKeepers = new(StringComparer.Ordinal);

    public SessionKeeper? KeeperOf(string session) => shownKeepers.TryGetValue(session, out var keeper) ? keeper : null;

    // #8439 part 5: a keeper reporting a turn open while its agent has written nothing and asked nothing for this long is shown deaf.
    public static readonly TimeSpan DeafAfter = TimeSpan.FromMinutes(7);

    // Reads every connected keeper's release against current and returns the sessions whose keeper is new, changed or gone, to be shown again.
    // observed gives a session's last transcript event, whether a question is open and whether a tool call is running. Deaf is only observed and reported, never acted on
    // (Eng R7b: nothing ends an open turn until #8600), and at most one keeper is newly shown deaf a tick.
    public IReadOnlyList<string> KeepersChanged(string current, Func<string, (DateTimeOffset? LastEvent, bool Asking, bool Tool, bool Read)?>? observed = null)
    {
        var now = new Dictionary<string, SessionKeeper>(StringComparer.Ordinal);
        if (Existing() is { } store)
        {
            var older = Channels.Releases(current).Older.ToHashSet();
            var at = clock();
            var newlyDeaf = false;
            foreach (var request in Channels.Connected())
            {
                // Copilot on #8626: a keeper suspended and asked to end is still shown until it disconnects.
                if (store.Launch(request) is not { Session: { } session } row || !(row.Registered || row.Suspended)) { continue; }
                // Silence counts only from when the turn opened (and from then if nothing was heard yet, never from a shown change);
                // a failed or missing transcript observation keeps what was shown (7HfpMf).
                var opened = Channels.TurnOf(session, at) is { } turn && at - turn.Turn.Since >= DeafAfter ? turn.Turn.Since : (DateTimeOffset?)null;
                var seen = opened is null ? null : observed?.Invoke(session);
                var wasDeaf = shownKeepers.TryGetValue(session, out var was) && was.Deaf;
                var silent = opened is not null && (seen is null or { Read: false } ? wasDeaf : seen is { Asking: false, Tool: false } heard && at - (heard.LastEvent ?? opened.Value) >= DeafAfter);
                var deaf = silent && (wasDeaf || !newlyDeaf);
                if (deaf && !wasDeaf)
                {
                    newlyDeaf = true;
                    log($"[keeper-deaf] launch {request:D} has reported a turn open with nothing heard from its agent and no question open for" +
                        $" {DeafAfter.TotalMinutes:0}+ min; nothing is ended");
                }
                now[session] = new(Channels.ReleaseOf(request), older.Contains(request), deaf);
            }
        }
        var changed = new List<string>();
        foreach (var (session, keeper) in now)
        {
            if (!shownKeepers.TryGetValue(session, out var was) || was != keeper) { shownKeepers[session] = keeper; changed.Add(session); }
        }
        foreach (var session in shownKeepers.Keys.Where(s => !now.ContainsKey(s)).ToList())
        {
            if (shownKeepers.TryRemove(session, out _)) { changed.Add(session); }
        }
        return changed;
    }

    Dictionary<Guid, string> Connected(InboxStore current) => Channels.Connected()
        .Select(r => current.Launch(r) is { Registered: true, Keeper: { } k, Session: not null } ? (r, k) : default)
        .Where(k => k.k is not null).ToDictionary(k => k.r, k => k.k);

    // #8864, a person's update, before the delivery fence (so a turn that needs a delivery or a commit to finish is never held up by it): each
    // keeper is held as soon as it is between turns, so no new turn starts there, and the rest are waited for up to the bound; no turn is cut.
    // Past it, every hold is given back and TurnsBusyException says how many were still in a turn. Disposing the hold gives them back too.
    public async Task<TurnHold> HoldTurnsAsync(TimeSpan wait, CancellationToken ct = default)
    {
        if (Existing() is not { } current) { return new(this, null, []); }
        List<KeeperHold> holds = [];
        try
        {
            var (until, busy) = (clock() + wait, 0);
            while (true)
            {
                // The bound first (Q17): a last turn that ends only past it still refuses the stop.
                if (busy > 0 && clock() >= until)
                {
                    log($"not stopping for the update: {busy} headless session(s) still in a turn after {wait.TotalMinutes:0.#} min; none was interrupted");
                    throw new TurnsBusyException(busy, wait);
                }
                // Ha3Fr: a launch a refresh owns is left to it (its replacement may be registered but not yet named); the update's own
                // suspension waits on the refresh (suspending) and then finds it again.
                var (inTurn, held) = current.SuspendIdle([.. Connected(current)
                    .Where(k => !refreshOwned.ContainsKey(k.Key) && holds.All(h => h.Request != k.Key)).Select(k => (k.Key, k.Value))]);
                holds.AddRange(held);
                Holding(held);
                busy = inTurn.Count;
                TurnWaiting = busy == 0 ? null : (busy, until);
                if (busy == 0) { return new(this, current, holds); }
                await Task.Delay(KeeperCheck, ct);
            }
        }
        catch { GiveBack(current, holds); throw; }
        finally { TurnWaiting = null; }
    }

    public sealed class TurnHold(HeadlessLauncher owner, InboxStore? store, List<KeeperHold> holds) : IDisposable
    {
        List<KeeperHold>? holds = holds;
        internal IReadOnlyList<KeeperHold> Take() => Interlocked.Exchange(ref holds, null) ?? [];
        public void Dispose() { if (Interlocked.Exchange(ref holds, null) is { } given && store is not null) { owner.GiveBack(store, given); } }
    }
    // Holds taken while waiting out turns, given back: a row something else changed meanwhile is left to the usual resume of suspended rows.
    // One whose link ended meanwhile (its keeper refused at the old nonce, and exiting) stays suspended and is resumed once it has exited.
    void GiveBack(InboxStore current, IReadOnlyCollection<KeeperHold> holds)
    {
        var open = Channels.Connected();
        var lost = holds.Where(h => !open.Contains(h.Request) || (alive is { } a && Process(h.Keeper) is { } p && !a(p))).ToList();
        foreach (var h in holds.Except(lost))
        {
            try { if (!current.Unsuspend(h)) { log($"headless session {h.Session[..Math.Min(8, h.Session.Length)]} changed while held for the update; it is resumed as after an update"); } }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"a headless keeper held for the update could not be given back ({e.GetType().Name})"); }
        }
        foreach (var h in holds) { holding.TryRemove(h.Request, out _); }
        if (lost.Count == 0) { return; }
        log($"{lost.Count} headless session(s) lost their link while held for the update; they are resumed once their keepers exit");
        LinkLost?.Invoke([.. lost.Select(h => Process(h.Keeper)).OfType<KeeperProcess>()]);
    }
    void Holding(IEnumerable<KeeperHold> held) { foreach (var h in held) { holding[h.Request] = 0; } }
    // Given the keepers of sessions left suspended by GiveBack: the host resumes those sessions once they have exited.
    public Action<IReadOnlyList<KeeperProcess>>? LinkLost { get; set; }

    // While a person's update waits out turns (#8864): how many headless sessions are still in one, and until when it waits.
    public (int Busy, DateTimeOffset Until)? TurnWaiting { get; private set; }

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

// HeadlessLauncher.HoldTurnsAsync past its bound (#8864): how many headless sessions were still in a turn; every hold was given back.
// SuspendForUpdateAsync (#9039): the turn that refused the stop, named, rather than the plain DeliveryBusy.
public sealed class TurnsBusyException : Exception
{
    public TurnsBusyException(int busy, TimeSpan wait) : base(HostStopRequest.TurnsBusy(busy, wait)) { Busy = busy; }
    public TurnsBusyException(int busy, string why, bool resumed = false) : base(HostStopRequest.TurnBusyNow(why, resumed)) { Busy = busy; }
    public int Busy { get; }
}
