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
public sealed class HeadlessLauncher : IHeadlessLauncher, ITurnWaiting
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
    // Proven gone (true), proven running (false), or not known (null): what a headless resume is admitted on (KeeperProcesses.Exited).
    readonly Func<KeeperProcess, bool?>? exited;
    // #9855 review: whether a keeper is proven exited; one that cannot be read is not. Null: from alive (a test's exact fake).
    readonly Func<KeeperProcess, bool>? gone;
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
    // #10374: each with when it was first held, for MaxHeld, and the hold, whose keeper discovery reads (#10714).
    readonly ConcurrentDictionary<Guid, (DateTimeOffset Since, KeeperHold Hold)> holding = new();
    // #10374: keepers an update gave back early (Wake, MaxHeld), each with its session: not held again while that session is Undrained.
    readonly ConcurrentDictionary<Guid, (string Session, DateTimeOffset At)> released = new();
    // #10374: held keepers a person's message asked to wake; the update's wait gives them back at its next check.
    readonly ConcurrentDictionary<Guid, byte> waking = new();
    // Launches given up (one byte each, for the host's life): a late keeper.session is refused (GivenUp), never committed after the give-up.
    readonly ConcurrentDictionary<Guid, byte> abandoned = new();
    // Launches suspended for a stuck turn whose keeper may still be running; no other resume takes them until it has exited.
    readonly ConcurrentDictionary<Guid, byte> recovering = new();
    (InboxStore Store, HeadlessLaunch Launch, KeeperRegistration Registration)? composed;

    sealed record Pending(HeadlessStart Start, TaskCompletionSource<string> Session)
    {
        public volatile KeeperProcess? Keeper;
        public volatile bool SpawnFailed;
        // The launch's slot proof went stale before its keeper was spawned: refused with the proof's words, nothing started.
        public volatile string? Refusal;
        // A resume's session was held at the spawn (HeadlessStart.Holder): nothing started, the launch left suspended.
        public volatile string? Held;
        // A resume's: the suspended session its keeper loads.
        public string? Resume { get; init; }
        // A headless resume of an ended session (ruling A): the nonce its keeper was spawned at, from which a failed load is marked.
        public Guid? ResumeNonce;
        // That resume's: its spawn settings are kept as a new launch's are, so an app update can resume it again.
        public bool Reopens { get; init; }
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
    // #8257 review: lets go of a held first prompt when the launch is refused after the hold, so it stops counting against the inbox.
    public Action<Guid>? ReleaseFirstPrompt { get; set; }
    // Whether a first prompt is held for the launch already, so an attempt refused after HoldFirstPrompt lets go only of a hold it took.
    public Func<Guid, bool>? FirstPromptHeld { get; set; }
    // #8288 row 11: a launch with attachments holds them with its first prompt (claimed now, staged into its append); null when held, else
    // why not, and the launch is refused before a keeper is started. Unset: this host's inbox side takes none, so such a launch is refused.
    public Func<Guid, string, string, IReadOnlyList<AttachmentRef>, string?>? HoldAttachedFirstPrompt { get; set; }
    public Func<Guid, string, CancellationToken, Task>? DeliverFirstPrompt { get; set; }
    public bool Composed => HoldFirstPrompt is not null && DeliverFirstPrompt is not null;
    // N7c2: this release's keepers take a person's answer to a permission prompt through the inbox (N7c1), so Ask runs headless, but
    // only while the host takes those answers (AnswerService.ApprovesPermissions: permissions.remoteApproval on). With it off an Ask
    // session would wait on its first prompt for good, so it is refused, typed or not converted as on a path that cannot answer (#8539).
    // Unset: never.
    public Func<bool>? ApprovesPermissions { get; set; }
    public bool AnswersPermissions => ApprovesPermissions?.Invoke() == true;

    // store: the signed-in account's store, opened on demand; copilot: the Copilot CLI this host launches; startKeeper: starts
    // `agent-bridge-host keeper <arguments>` for a launch and returns the process it started (KeeperProcesses.Start); alive: whether that
    // keeper still runs (null: not known, so a launch that never names a session is not given up); terminate: ends that keeper.
    public HeadlessLauncher(Func<bool> enabled, Func<InboxStore?> store, Func<string?> account, string root, Func<string?> copilot,
        Func<HeadlessStart, IReadOnlyList<string>, KeeperProcess> startKeeper, Func<DateTimeOffset>? clock = null, Action<string>? log = null,
        Func<KeeperProcess, bool>? alive = null, Func<int, ProcessAncestry>? ancestry = null, Func<KeeperProcess, bool>? terminate = null,
        Func<KeeperProcess, bool?>? exited = null, Func<KeeperProcess, bool>? gone = null)
    {
        this.exited = exited;
        this.enabled = enabled;
        this.store = store;
        this.account = account;
        this.root = root;
        this.copilot = copilot;
        this.startKeeper = startKeeper;
        this.alive = alive;
        this.gone = gone ?? (alive is { } a ? k => !a(k) : null);
        this.terminate = terminate;
        this.ancestry = ancestry ?? ProcessChain.Read;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.log = log ?? (_ => { });
        Channels = new(session => Existing()?.LaunchOf(session)) { Log = this.log };
    }

    // N8: the session a launch's keeper named, if any.
    public string? SessionOf(Guid request) => Existing()?.Launch(request)?.Session;

    // The launch path over the current store; a sign-in to another account composes it again over that account's store.
    (InboxStore Store, HeadlessLaunch Launch, KeeperRegistration Registration)? Compose()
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
                _ = SweepAsync(launch, current);
            }
            return held;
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

    async Task SweepAsync(HeadlessLaunch launch, InboxStore current)
    {
        // #9855: a resume a host restart left loading is given up once its keeper is proven exited; while one still loads, the sweep keeps
        // watching it (each pass a grace apart), so no row is left inbox-owned forever.
        // A failed pass resumes where it stopped (HeadlessLaunch keeps its candidates): tried three times, a grace apart. A pass that ran
        // before the grace (the wall clock set back meanwhile) handles none and leaves them waiting: it is waited out again, not counted.
        // #8257 review: loading rows are looked at every pass until each confirms or its keeper is proven gone; a failed read is retried.
        var loading = true;
        var inherited = current.LoadingLaunches().Select(l => l.Row.Nonce).ToHashSet();
        for (var failures = 0; failures < 3;)
        {
            try
            {
                await (SweepDelay?.Invoke() ?? Task.Delay(SweepAfter));
                if (loading) { loading = RecoverLoading(); }
                if (await launch.SweepAsync() is > 0 and var given) { log($"headless: {given} launch(es) a host restart left starting were given up (relaunch them)"); }
                if (!launch.Waiting) { break; }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                failures++;
                log(failures < 3 ? $"headless: the restart sweep failed ({e.GetType().Name}); retrying"
                    : $"headless: the restart sweep failed ({e.GetType().Name}); it runs again at the next host start or sign-in");
            }
        }
        try
        {
            while (inherited.Count > 0 && Loading(current, inherited) > 0) { await Task.Delay(KeeperCheck); }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"headless: watching the resumes a restart left loading failed ({e.GetType().Name}); it runs again at the next host start"); }
    }

    // #9855: the resumes still loading (registered, the session not yet named). With inherited (the rows a restart left loading; this
    // incarnation's own resumes are watched by ResumeAsync), only those count, and one whose keeper is proven exited is given up
    // (resume-failed, the session's error raised) instead of counted. Without a liveness check every loading row counts.
    int Loading(InboxStore current, IReadOnlySet<Guid>? inherited = null)
    {
        var n = 0;
        foreach (var (request, row) in current.LoadingLaunches())
        {
            if (inherited is not null && !inherited.Contains(row.Nonce)) { continue; }
            // Ha3Fr: a refresh's replacement is the refresh's to name; an update waits on the refresh, not on it.
            if (inherited is null && refreshing.ContainsKey(request)) { continue; }
            if (gone is not null && row.Keeper is { } k && Process(k) is { } p && gone(p))
            {
                if (inherited is not null) { GiveUpResume(request, row.Session ?? "", "its keeper exited while loading the resumed session", row.Nonce); }
                continue;
            }
            n++;
        }
        return n;
    }

    public HeadlessLaunch? Launch() => Compose()?.Launch;

    // #8257 review: after a restart, each resume whose keeper registered but never confirmed its load, and whose keeper is gone, is marked
    // resume-failed, so it is neither reported running nor left resuming. One whose keeper may still run is left to confirm (or end).
    // True while any is still loading (its keeper may still run), so the sweep looks again.
    bool RecoverLoading()
    {
        if (Existing() is not { } current) { return false; }
        var rows = current.LoadingLaunches();
        var failed = rows.Count(x => FailedLoading(x.Request, x.Row));
        if (failed > 0) { log($"headless: {failed} resume(s) a host restart left loading had ended unconfirmed and are marked {LaunchRow.ResumeFailedCode}"); }
        return rows.Count > failed;
    }

    public KeeperRegistration? Registration() => Compose()?.Registration;

    // What a registered keeper is told (none of it secret), known after a host restart so a keeper that outlived it registers again.
    public KeeperHostDetails? Details() =>
        account() is { Length: > 0 } signedIn && copilot() is { Length: > 0 } cli ? new(signedIn, root, cli) : null;

    public string? Named(Guid key) => Existing()?.Launch(key) is { Registered: true, Session: { } named } ? named : null;

    // The identity of the keeper registered for a session's launch now: a new one after every resume, so a turn is known by its keeper too.
    public string? KeeperOf(string session) =>
        Existing() is { } current && current.LaunchOf(session) is { } key ? current.Launch(key)?.Keeper : null;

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
            // #10714: a keeper an update holds runs on with its row suspended, so its identity is read from the hold.
            var named = (Existing()?.NamedKeepers() ?? []).Select(n => (n.Keeper, n.Session)).Concat(holding.Values.Select(h => (h.Hold.Keeper, h.Hold.Session)));
            var kept = named.Select(n => (Keeper: Process(n.Keeper), n.Session)).Where(n => n.Keeper is not null).ToList();
            if (kept.Count == 0) { sessionsUnread = false; return found; }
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
        if (Compose() is not var (home, headless, _)) { return new(LaunchOutcome.Refused, "this host is not signed in to an account, so no headless session was started"); }
        // #8257 review: a request id whose row names another session (reused after a restart) never answers or acts for that row.
        if (start.Request.Resume is { } asked && store()?.Launch(start.Key) is { Session: { } held } && !string.Equals(held, asked, StringComparison.OrdinalIgnoreCase))
        { return new(LaunchOutcome.Refused, ResumeRefusal("stale-source")!); }
        // A replay of a launch whose keeper already named its session answers with it, read before anything of this attempt is started. A
        // resume's row holds its session from birth (born suspended), so it counts only once a keeper registered at its nonce.
        if (store()?.Launch(start.Key) is { Session: { } named } replayed && (start.Request.Resume is null || replayed.Registered))
        { return new(LaunchOutcome.Started) { Session = named }; }
        // #8257 review: a resume whose keeper registered but never confirmed its load (a host restart lost that wait) never reports success:
        // its keeper gone, the row is failed now; else it is still loading.
        if (start.Request.Resume is not null && store()?.Launch(start.Key) is { Loading: true } loading && !pending.ContainsKey(start.Key))
        {
            return FailedLoading(start.Key, loading) ? new(LaunchOutcome.Failed, ResumeRefusal(LaunchRow.ResumeFailedCode)!)
                : new(LaunchOutcome.Unconfirmed, "the resumed headless keeper has not confirmed its session loaded yet; check again later");
        }
        // Headless resume (ruling A): only an ended headless session, whose launch holds no live keeper; checked before anything is held.
        AdoptSource source = default;
        if (start.Request.Resume is { } reopened && store()?.Launch(start.Key) is null)
        {
            var (why, from) = ResumeSource(reopened);
            // No store or nothing composed: refused below as NotComposed, as before.
            if (why is not null and not "no-store") { return new(LaunchOutcome.Refused, ResumeRefusal(why) ?? why); }
            // Its holders read last (nothing awaits from here to the adopt): a session another runtime holds now stays under its old launch.
            if (start.Holder?.Invoke() is { } holder) { return new(LaunchOutcome.Refused, holder); }
            source = from;
        }
        // A new launch's first prompt would be dropped while the inbox side is unbound: refused before anything is held or started.
        if (!Composed) { return new(LaunchOutcome.Refused, NotComposed); }
        // #8257 review: a replayed resume whose request already has a row spawns with the settings that row was adopted with, never the replay's.
        // One whose settings cannot be read is refused, as recovery refuses that row, never spawned with the replay's.
        if (start.Request.Resume is { } resuming && Existing()?.Launch(start.Key) is { Suspended: true })
        {
            if (ReadSpawn(start.Key, resuming) is not { } kept) { return new(LaunchOutcome.Refused, "its spawn settings were not kept, so it was not resumed"); }
            // #8257 review: the folder and depth LaunchService checked and issued the credential at must be the kept ones; never swapped after.
            if (!string.Equals(Path.TrimEndingDirectorySeparator(kept.Directory), Path.TrimEndingDirectorySeparator(start.Directory), StringComparison.OrdinalIgnoreCase)
                || kept.Depth != start.Depth)
            { return new(LaunchOutcome.Refused, "its kept folder or depth differs from the checked one, so it was not resumed"); }
            // #9860 review: LaunchService checked the replay's own permissions; the kept ones decide, so a resume kept to ask needs a host that answers.
            if (!kept.AllowAll && !AnswersPermissions)
            { return new(LaunchOutcome.Refused, "a headless session cannot answer permission prompts yet; its kept permissions ask, so it was not resumed"); }
            start = start with { Directory = kept.Directory, Model = kept.Model, AllowAll = kept.AllowAll, Depth = kept.Depth };
        }
        var waiting = new Pending(start, new(TaskCreationOptions.RunContinuationsAsynchronously)) { Resume = start.Request.Resume, Reopens = start.Request.Resume is not null };
        if (!pending.TryAdd(start.Key, waiting)) { return new(LaunchOutcome.Refused, "this launch request is already starting"); }
        abandoned.TryRemove(start.Key, out _);
        // #8257 review: whether this attempt is the one taking the first prompt's hold, so a refusal below lets go of a hold it took (a replay
        // of a row whose original never held one too) but never of one an earlier attempt still owes its row.
        var tookHold = start.Request.Prompt is { Length: > 0 } && FirstPromptHeld is { } isHeld && !isHeld(start.Key);
        // #7803: a prompt that was not held (the account signed out under the launch, or as many launches as are kept already wait for
        // their keepers) was only logged, and the launch went on to answer Started for a session that then sat idle with no instructions.
        if (start.Request.Attachments is { Count: > 0 } refs)
        {
            var refusal = HoldAttachedFirstPrompt is { } attach ? attach(start.Key, start.Request.Prompt ?? "", start.Peer, refs) : LaunchProtocol.NoHeadlessAttachments("copilot");
            if (refusal is not null)
            {
                pending.TryRemove(new(start.Key, waiting));
                return new(LaunchOutcome.Refused, refusal);
            }
        }
        else if (start.Request.Prompt is { Length: > 0 } prompt && HoldFirstPrompt?.Invoke(start.Key, prompt, start.Peer) == false)
        {
            pending.TryRemove(new(start.Key, waiting));
            return new(LaunchOutcome.Refused, NotHeld);
        }
        LaunchReply reply;
        string? heldLate = null;
        if (start.Request.Resume is { } session)
        {
            // #8257 review: one guard from the claim to the adopt, so a store or holder failure anywhere before the keeper starts leaves no claim
            // behind, and an adoption that did not commit leaves no prompt or settings.
            // HwXmu: the claim is let go last, so a retry arriving during the cleanup is refused rather than losing its prompt or settings to it.
            // #9860 review (P1): only the store this attempt adopts into proves the adoption did not commit; once another account's is current
            // (a sign-in meanwhile disposes it) or it cannot be read, nothing is proven and the settings the suspended row needs are kept.
            bool Unadopted()
            {
                try { return ReferenceEquals(Existing(), home) && home.Launch(start.Key) is null; }
                catch (Exception e) when (e is not OutOfMemoryException) { return false; }
            }
            void Unclaim()
            {
                try
                {
                    var fresh = Unadopted();
                    if (fresh || tookHold) { ReleaseFirstPrompt?.Invoke(start.Key); }
                    if (fresh)
                    {
                        try { File.Delete(SpawnFile(start.Key)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    }
                }
                finally { pending.TryRemove(new(start.Key, waiting)); }
            }
            Guid? nonce;
            try
            {
                // Kept before the adopt commits, so a host that stops after it resumes the row at its next start as an update's (ResumeSuspended):
                // a crash anywhere leaves the session ended-and-resumable under its old launch, or adopted and resumable under this one.
                // #8257 review: only a fresh adoption writes them; a replay of a request already adopted keeps the settings its row was adopted
                // with, and the adopt below answers it (stale-source for another session) without touching them.
                if (Existing()?.Launch(start.Key) is null && !KeepSpawn(new(start.Key, "", start.Directory, start.Model, start.AllowAll, start.Depth, start.Effort, start.Context)))
                {
                    Unclaim();
                    return new(LaunchOutcome.Refused, "its spawn settings could not be kept, so it was not resumed");
                }
                // #8257 review: its holders and slot proof read again after the prompt hold and the kept spawn, for a replay too, last before
                // the adopt commits, so a stale one leaves the source (or the suspended row) intact rather than refusing after the handover.
                if ((start.Holder?.Invoke() ?? start.StillFresh?.Invoke()) is { } holderNow)
                {
                    // A replay's row may still owe the original its prompt; Unclaim releases a fresh adoption's, or a hold this attempt took.
                    Unclaim();
                    return new(LaunchOutcome.Refused, holderNow);
                }
                // #8257 review: the same holder and freshness reads run again inside the store's transaction, after any store wait.
                string? Recheck() => heldLate = start.Holder?.Invoke() ?? start.StillFresh?.Invoke();
                (reply, nonce) = await headless.ResumeEndedAsync(start.Key, session, source, ct, Recheck);
            }
            catch
            {
                Unclaim();
                throw;
            }
            waiting.ResumeNonce = nonce;
            if (nonce is null && Unadopted())
            {
                try { File.Delete(SpawnFile(start.Key)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        else { reply = await headless.LaunchAsync(start.Key, ct); }
        if (waiting.Refusal is { } refused) { return new(LaunchOutcome.Refused, refused); }
        if (waiting.SpawnFailed) { return new(LaunchOutcome.Failed, "the headless keeper could not be started"); }
        if (reply.Status == AgentBridge.Inbox.Launch.LaunchStatus.Refused)
        {
            try
            {
                if (start.Request.Resume is not null && (tookHold || Existing()?.Launch(start.Key) is null)) { ReleaseFirstPrompt?.Invoke(start.Key); }
            }
            finally { pending.TryRemove(new(start.Key, waiting)); }
            if (start.Request.Resume is not null && reply.Refused is { } said && said == heldLate) { return new(LaunchOutcome.Refused, said); }
            return new(LaunchOutcome.Refused, ResumeRefusal(reply.Refused) ?? $"the headless launch was refused ({reply.Refused})");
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
                return FailedLoad(start.Key, waiting) ? new(LaunchOutcome.Failed, ResumeRefusal(LaunchRow.ResumeFailedCode)!) : new(LaunchOutcome.Failed, KeeperEnded);
            }
            if (!deadline.IsCompleted) { continue; }
            log($"launch {start.Key.ToString("D")[..8]}: headless keeper named no session within {CommitWait.TotalSeconds:0} s");
            _ = WatchAsync(start.Key, waiting);
            return new(LaunchOutcome.Unconfirmed, "the headless keeper started, but its session was not seen in time; check the host log");
        }
        return new(LaunchOutcome.Started) { Session = await waiting.Session.Task };
    }

    public const string KeeperEnded = "the headless keeper ended without naming a session";

    // #8257 review: a resume's keeper counts as gone only once it is proven exited (a failed open is not proof), since a resume's end is
    // recorded permanently as resume-failed. Proven by exited when wired, else by gone (#10271: a keeper still ending or unreadable is not gone).
    bool Gone(Pending waiting) => waiting.Keeper is { } keeper && alive is not null && !alive(keeper)
        && (!(waiting.Reopens || waiting.Resume is not null) || (exited is null ? gone?.Invoke(keeper) == true : exited(keeper) == true));

    // A headless resume's keeper gone before naming its session could not load it: its row, at the nonce it was spawned at, is marked
    // resume-failed (FailResume), so it is never loaded again. False for a new launch, or once another state won.
    bool FailedLoad(Guid request, Pending waiting)
    {
        if (!waiting.Reopens || waiting.ResumeNonce is not { } nonce) { return false; }
        try { if (Existing()?.FailResume(request, nonce) != true) { return false; } }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch {request.ToString("D")[..8]}: its row could not be marked resume-failed: {e.GetType().Name}"); return false; }
        var resumed = waiting.Resume ?? "";
        log($"launch {request.ToString("D")[..8]}: session {resumed[..Math.Min(8, resumed.Length)]} could not be loaded, so it is marked {LaunchRow.ResumeFailedCode}");
        // #8257 review: the prompt held for it is never delivered, so it is released, not left held.
        ReleaseFirstPrompt?.Invoke(request);
        return true;
    }

    // A loading row (a resumed keeper registered, its load unconfirmed) whose keeper has exited, with no wait of this host on it: marked
    // resume-failed at the row's nonce, its spawn settings removed and its session's error raised (as GiveUpResume). False while its keeper
    // may still run (or cannot be told), or once another state won. exited when wired, else gone (ResumeSource).
    bool FailedLoading(Guid request, LaunchRow row)
    {
        if (pending.ContainsKey(request) || row.Keeper is not { } identity || Process(identity) is not { } keeper
            || (exited is not null ? exited(keeper) : gone?.Invoke(keeper)) != true) { return false; }
        try { if (Existing()?.FailResume(request, row.Nonce) != true) { return false; } }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch {request.ToString("D")[..8]}: its row could not be marked resume-failed: {e.GetType().Name}"); return false; }
        var session = row.Session ?? "";
        log($"launch {request.ToString("D")[..8]}: session {session[..Math.Min(8, session.Length)]} was not confirmed loaded before its keeper ended, so it is marked {LaunchRow.ResumeFailedCode}");
        try { File.Delete(SpawnFile(request)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        try { ResumeFailed?.Invoke(session, "its keeper ended before the resumed session was confirmed loaded"); }
        catch (Exception e) { log($"launch {request.ToString("D")[..8]}: its session's error could not be raised: {e.GetType().Name}"); }
        return true;
    }

    // Where an ended headless session's resume comes from: the one launch that names it, read as the store holds it, and only while no keeper
    // of it can be running; else why not, as a refusal code (ResumeRefusal). Eng's conditions 1, 5 and 7 (m827).
    (string? Refusal, AdoptSource Source) ResumeSource(string session)
    {
        if (Compose() is null || Existing() is not { } current) { return ("no-store", default); }
        if (current.LaunchOf(session) is not { } request || current.Launch(request) is not { Keeper: { } column, Session: { } named } row || named != session)
        { return ("not-headless", default); }
        if (current.OwnerOf(session) != InputOwner.Inbox) { return ("session-released", default); }
        if (row.ResumeFailed || row.Loading && FailedLoading(request, row)) { return (LaunchRow.ResumeFailedCode, default); }
        if (row.Loading || pending.ContainsKey(request)) { return ("resuming", default); }
        KeeperProcess? keeper;
        if (row.Registered) { keeper = Stored(request); }
        // #10372 review (Jvzvx): a reopen's adoption left suspended (refused, or cut off by a restart) is taken over by a live retry, but only
        // with no keeper started for it, or the one started proven gone; one marked but not recorded, or a spawn file not read, is unknown.
        else if (!row.Suspended) { return ("resuming", default); }
        else if (Spawned(request) is not { } spawned) { return ("keeper-unknown", default); }
        else if (spawned is not (true, var started)) { return ("resuming", default); }
        else if (started is null) { return (null, new(request, $"{column} {named}")); }
        else { keeper = Process(started); }
        if (keeper is null) { return ("keeper-unknown", default); }
        // exited when wired (unknown stays unknown); else gone, which proves only an end, never liveness.
        bool? ended = exited is not null ? exited(keeper) : gone?.Invoke(keeper);
        if (ended is not { } over) { return ("keeper-unknown", default); }
        if (!over) { return (exited is not null || alive?.Invoke(keeper) == true ? "live" : "keeper-unknown", default); }
        return (null, new(request, $"{column} {named}")); // the keeper column as stored: identity, then session
    }

    // Each refusal of a headless resume in words (Eng's condition 7: named answers), led by its code.
    static string? ResumeRefusal(string? code) => code switch
    {
        "not-headless" => "not-headless: that session was never a headless session here, so it cannot be resumed headless; resume it typed, or convert it to headless first",
        "session-released" => "session-released: that session's input went back to its console, so it cannot be resumed headless; resume it typed",
        LaunchRow.ResumeFailedCode => "resume-failed: that session's last resume could not load it, so it is not loaded again",
        "resuming" => "resuming: that session is being resumed already",
        "keeper-unknown" => "keeper-unknown: this host cannot tell whether that session's keeper still runs, so it was not resumed",
        "live" => "live: that session's keeper is still running; two keepers on one session would corrupt it",
        "stale-source" => "stale-source: that session's launch changed while the resume was asked; ask again",
        _ => null,
    };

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
        var arguments = new KeeperArguments(request, nonce, start.Directory, start.AllowAll ? AcpPermissions.AllowAll : AcpPermissions.Ask, start.Model, waiting.Resume,
            Effort: start.Effort, Context: start.Context);
        // The source's slot proof, checked again last thing: stale now, no keeper is started and the launch is refused (it answers that itself,
        // so it is not told Ended, which means a keeper that was started) (#7338 follow-up). #8257 review: a resume's proof was checked inside
        // the adopt's transaction, its commit fence; once committed its keeper is owed, so a refusal here would leave its row unrecoverable.
        if (waiting.Resume is null && start.StillFresh?.Invoke() is { } stale && pending.TryRemove(new(request, waiting)))
        {
            waiting.Refusal = stale;
            log($"launch {request.ToString("D")[..8]}: its slot proof is no longer fresh; no headless keeper was started");
            throw new InvalidOperationException("the launch's slot proof is no longer fresh");
        }
        if ((start.Holder?.Invoke() ?? (waiting.Resume is not null ? start.StillFresh?.Invoke() : null)) is { } holder && pending.TryRemove(new(request, waiting)))
        {
            waiting.Held = holder;
            log($"launch {request.ToString("D")[..8]}: its session is held ({holder}); no headless keeper was started and it stays suspended");
            throw new InvalidOperationException("the launch's session is held");
        }
        KeeperProcess keeper;
        try
        {
            // A reopen's resume marks its spawn file before the keeper starts, so a restart never takes for none a keeper it may have started.
            if (waiting.Resume is not null) { MarkKeeper(start.Key, ""); }
            keeper = startKeeper(start, arguments.ToArguments());
        }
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
        if (waiting.Resume is null) { KeepSpawn(new(start.Key, "", start.Directory, start.Model, start.AllowAll, start.Depth, start.Effort, start.Context)); }
        else
        {
            try { MarkKeeper(start.Key, keeper.Identity); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException) { log($"launch {request.ToString("D")[..8]}: its keeper could not be recorded, so it is not taken over: {e.GetType().Name}"); }
        }
        try { start.Spawned?.Invoke(keeper.Pid, keeper.StartedAt); }
        catch (Exception e) { log($"launch {request.ToString("D")[..8]}: its launch could not be told the keeper started: {e.GetType().Name}"); }
        return waiting.Keeper = keeper;
    }

    // What a keeper was spawned with, kept for a resume after an app update: the folder, permissions, model, effort, context and depth only
    // (the environment, the account's token and the agent credential are made again then, never written). Best effort: one not kept is not
    // resumed. Effort and context are written only when set, so a file kept before them reads as none.
    string SpawnFile(Guid key) => Path.Combine(root, "launches", key.ToString("N") + ".json");

    bool KeepSpawn(HeadlessSuspended s, bool adopted = false)
    {
        var key = s.Key;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "launches"));
            var json = new JsonObject { ["cwd"] = s.Directory, ["model"] = s.Model, ["allowAll"] = s.AllowAll, ["depth"] = s.Depth };
            if (adopted) { json["adopted"] = true; }
            if (s.Effort is not null) { json["effort"] = s.Effort; }
            if (s.Context is not null) { json["context"] = s.Context; }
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
    public string? Adopt(HeadlessSuspended s) => Adopt(s, null, null);

    string? Adopt(HeadlessSuspended s, AdoptSource? from, Func<string?>? holder)
    {
        string? refused;
        try
        {
            if (Compose() is null || Existing() is not { } current) { return "no inbox store is open"; }
            refused = KeepSpawn(s, from is not null)
                ? current.Adopt(s.Key, Guid.NewGuid(), s.Session, from, holder) : "its spawn settings could not be kept";
        }
        catch (Exception e) when (e is not OutOfMemoryException) { refused = $"the inbox store could not adopt it ({e.GetType().Name})"; }
        if (refused is not null)
        {
            try { File.Delete(SpawnFile(s.Key)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return refused;
    }

    // #10076: an ended headless session's kept spawn settings, or a fixed code why not.
    public (HeadlessSuspended? Kept, string? Refusal) Reopenable(string session)
    {
        try
        {
            var (why, from) = ResumeSource(session);
            return why is not null ? (null, why) : ReadSpawn(from.Request, session) is { } kept ? (kept, null) : (null, "spawn-not-kept");
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"headless: session {session[..Math.Min(8, session.Length)]} could not be read ({e.GetType().Name})"); return (null, "keeper-unknown"); }
    }

    // #10076: adopts it as a suspended launch, its ended launch given up atomically (InboxStore.Adopt).
    public string? Reopen(Guid key, HeadlessSuspended kept, Func<string?>? holder = null)
    {
        try
        {
            var (why, from) = ResumeSource(kept.Session);
            // A known key is refused before its spawn file is written.
            why ??= from.Request != kept.Key ? "stale-source" : key == from.Request || Existing()?.Launch(key) is not null ? "known-request" : null;
            if ((why ?? Adopt(kept with { Key = key }, from, holder)) is { } refused) { return refused; }
            try { File.Delete(SpawnFile(from.Request)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return null;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return $"the inbox store could not adopt it ({e.GetType().Name})"; }
    }

    // A reopen's spawn file (adopted) and the keeper a resume of it started: none, "" before its start, then its identity. Only a missing file
    // reads as not adopted; one that cannot be read throws (#10372 review Jxzv5), so it is never taken for a file with no keeper started.
    (bool Adopted, string? Keeper) SpawnedKeeper(Guid key)
    {
        string text;
        try { text = File.ReadAllText(SpawnFile(key)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (false, null); }
        var json = JsonNode.Parse(text);
        return (json?["adopted"]?.GetValue<bool>() == true, json?["keeper"]?.GetValue<string>());
    }

    // SpawnedKeeper, or null when its spawn file cannot be read.
    (bool Adopted, string? Keeper)? Spawned(Guid key)
    {
        try { return SpawnedKeeper(key); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException) { return null; }
    }

    // A spawn file that cannot be read throws (SpawnedKeeper): before the start the keeper is then not started, after it it stays unknown.
    void MarkKeeper(Guid key, string keeper)
    {
        if (SpawnedKeeper(key) is not (true, _) || JsonNode.Parse(File.ReadAllText(SpawnFile(key))) is not JsonObject json) { return; }
        json["keeper"] = keeper;
        File.WriteAllText(SpawnFile(key), json.ToJsonString());
    }

    HeadlessSuspended? ReadSpawn(Guid key, string session)
    {
        try
        {
            var json = JsonNode.Parse(File.ReadAllText(SpawnFile(key)));
            // Effort and context are optional: one that is blank or not a string reads as none (logged) and the session resumes with the
            // defaults. Giving it up would mark the resume given up for good, so only the required members make the file unreadable.
            string? effort = Optional(json, "effort", key), context = Optional(json, "context", key);
            return json?["cwd"]?.GetValue<string>() is { } cwd && Path.IsPathFullyQualified(cwd) && json["allowAll"]?.GetValue<bool>() is { } allowAll
                && json["depth"]?.GetValue<int>() is { } depth and (0 or 1)
                ? new(key, session, cwd, json["model"]?.GetValue<string>() is { Length: > 0 } model ? model : null, allowAll, depth, effort, context) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException) { return null; }
    }

    public bool Adopting(Guid key) => Existing()?.Launch(key) is { Suspended: true };
    public bool ResumeOwned(Guid key) => Existing()?.Launch(key) is { Suspended: true } or { Loading: true };
    public bool HasLaunch(Guid key) => Existing()?.Launch(key) is not null;

    string? Optional(JsonNode? json, string name, Guid key)
    {
        if (json?[name] is not { } node) { return null; }
        if (node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)) { return text; }
        log($"launch {key.ToString("D")[..8]}: its kept {name} could not be read; it resumes with the default");
        return null;
    }

    // The launches an app update suspended, each with its spawn settings; one whose settings were not kept is given up here.
    // Q25: one an update suspended whose keeper is still alive (ending, or unreached and maybe in a turn) is left out until it has exited.
    public IReadOnlyList<HeadlessSuspended> Suspended() => SuspendedWhere(key => !refreshing.ContainsKey(key) && !Awaited(key));
    public HeadlessSuspended? Refreshed(Guid key) => SuspendedWhere(k => k == key).FirstOrDefault();

    IReadOnlyList<HeadlessSuspended> SuspendedWhere(Func<Guid, bool> take)
    {
        if (Existing() is not { } current) { return []; }
        var found = new List<HeadlessSuspended>();
        foreach (var (key, session) in current.SuspendedLaunches())
        {
            // #8257 review: an adopted row is suspended until its keeper registers; one a launch here still waits on is not recovery's.
            if (holding.ContainsKey(key) || pending.ContainsKey(key) || recovering.ContainsKey(key) || !take(key)) { continue; }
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
        // Another attempt owns the row (a resume waiting on its keeper): it is left as it is, never failed under a fresh nonce.
        if (!pending.TryAdd(start.Key, waiting)) { return IHeadlessLauncher.AlreadyStarting; }
        abandoned.TryRemove(start.Key, out _);
        var nonce = Guid.NewGuid();
        bool started;
        string? held = null;
        // #8257 review: the session's holders are read inside the nonce update, so one that took it after the caller's check refuses here.
        try { started = await headless.ResumeAsync(start.Key, nonce, ct, start.Holder, said => held = said); }
        catch
        {
            // The row was not changed (or only its nonce): it stays suspended, for the next host start.
            pending.TryRemove(new(start.Key, waiting));
            throw;
        }
        if (held is not null)
        {
            // Its row is left suspended, untouched: the caller decides whether a holder gives it up.
            pending.TryRemove(new(start.Key, waiting));
            return held;
        }
        if (!started)
        {
            pending.TryRemove(new(start.Key, waiting));
            // Held, stale or cancelled at the spawn: nothing started, the row stays suspended.
            if ((held ?? waiting.Held) is { } holder) { return holder; }
            if (waiting.Refusal is { } stale) { return stale; }
            ct.ThrowIfCancellationRequested();
            return Failed("its keeper could not be started", nonce);
        }
        var until = clock() + ResumeWait;
        while (!waiting.Session.Task.IsCompleted)
        {
            await Task.WhenAny(waiting.Session.Task, Task.Delay(KeeperCheck, ct));
            if (waiting.Session.Task.IsCompleted) { break; }
            var why = Gone(waiting) ? "its keeper ended without loading the session"
                : clock() >= until ? $"it was not loaded within {ResumeWait.TotalSeconds:0} s" : null;
            // A commit that won the race (accepted under the claim, or Committed removed it first) is a resume, not a failure.
            // r5082180867: the claim holds pending until Failed's nonce-fenced resuspend, so a loading recovery never fails a row this attempt owns.
            if (why is not null && Abandon(start.Key, waiting) && pending.TryGetValue(start.Key, out var mine) && ReferenceEquals(mine, waiting))
            {
                // Still loading past ResumeWait: its keeper is ended too, so it never names the session it gave up.
                // A keeper not proven exited may still load (termination is async; unreadable is unknown): a retry would start a second load,
                // so the row is left as it is.
                if (!Gone(waiting) && waiting.Keeper is { } slow)
                {
                    End(start.Key, slow, "loaded no session in time");
                    if (start.Retry)
                    {
                        for (var i = 0; i < 5 && !Gone(waiting); i++) { await Task.WhenAny(Task.Delay(KeeperCheck, ct)); }
                        if (!Gone(waiting))
                        {
                            log($"launch {start.Key.ToString("D")[..8]}: its still loading keeper is not proven ended; its row is left as it is");
                            pending.TryRemove(new(start.Key, waiting));
                            return why + "; its keeper could not be ended";
                        }
                    }
                }
                try { return Failed(why, nonce); } finally { pending.TryRemove(new(start.Key, waiting)); }
            }
        }
        return null;

        string Failed(string why, Guid? at = null)
        {
            if (!start.Retry) { GiveUpResume(start.Key, session, why, at); return why; }
            try // A retried resume stays suspended for the next attempt: a keeper that registered is put back, the nonce is turned over.
            {
                if (Existing() is { } s && !(at is { } nonceAt && s.Resuspend(start.Key, nonceAt, Guid.NewGuid()))
                    && s.Launch(start.Key) is { Suspended: true } row && (at is null || row.Nonce == at)) { s.Resume(start.Key, row.Nonce, Guid.NewGuid()); }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"launch {start.Key.ToString("D")[..8]}: its suspended row could not be kept ({e.GetType().Name})"); }
            log($"launch {start.Key.ToString("D")[..8]}: not resumed yet, {why}");
            return HeadlessStart.RetryPrefix + why;
        }
    }

    // A row a pending attempt owns (a resume waiting on its keeper) is not given up from outside it: that attempt marks its own failure.
    // #8257 review: the give-up holds the request's claim while it marks the row, so a replay arriving meanwhile is refused as already
    // starting, never left running an attempt whose nonce the give-up then fails.
    public void GiveUpResume(Guid key, string session, string reason)
    {
        var reserved = new Pending(new HeadlessStart(new LaunchRequest { Request = key.ToString("D") }, key, "", "", "", null, false, new Dictionary<string, string?>()),
            new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!pending.TryAdd(key, reserved)) { log($"launch {key.ToString("D")[..8]}: not given up, a launch here still waits on it ({reason})"); return; }
        try { GiveUpResume(key, session, reason, null); }
        finally { pending.TryRemove(new(key, reserved)); }
    }

    // An app update's stop, deliveries already held: the keepers it stops are suspended and asked to end, so the update can replace their
    // files; the new host resumes their sessions. The end is sent before the stop is accepted (the host's stop closes the pipes). A keeper the
    // end does not reach stays suspended and the stop is refused (Complete false), all then resumed as after an abandoned stop. Null if the
    // keepers could not be suspended. Unattended (held null, #9043): every connected keeper, all or none (SuspendAll); a turn refuses the stop,
    // throwing TurnsBusyException naming it (#9039), and the updater tries again (Chief, Dec 15). A person's press (held, #8864; owner, Dec 18)
    // never refuses for a turn: past its bound a keeper still in a turn outside the installation is left running (it registers again with the
    // new host); one inside it (or unreadable), and one not connected (Q2), is suspended over its turn for the new host to resume.
    // #8396: every connected keeper, with its turn and its process (its identity on the launch row, read before any is suspended), is kept
    // for the next host to say what became of it (UpdateTurns); kept only once the stop goes ahead, so a refused one leaves no record.
    public async Task<KeeperSuspension?> SuspendForUpdateAsync(TurnHold? held = null, CancellationToken ct = default)
    {
        UpdateTurns.Write(root, null, [], log);
        var serving = account();
        List<UpdateTurn> kept = [];
        try
        {
            var now = clock();
            if (Existing() is { } current)
            {
                // A keeper a person's press holds between turns is kept with what its hold read of its row (a held row is not registered).
                var heldNow = held?.Held ?? [];
                kept = [.. heldNow.Select(h => new UpdateTurn(h.Request, h.Session, Channels.TurnOf(h.Session, now)?.Turn.Turn, h.Keeper)),
                    .. Channels.Connected().Where(r => heldNow.All(h => h.Request != r)).Select(r => current.Launch(r) is { Registered: true, Keeper: { } k, Session: { } s }
                        ? new UpdateTurn(r, s, Channels.TurnOf(s, now)?.Turn.Turn, k) : null).OfType<UpdateTurn>()];
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"the turns running across the update could not be read ({e.GetType().Name})"); }
        var suspension = await SuspendKeepersForUpdateAsync(held, ct);
        if (suspension is { Complete: true }) { UpdateTurns.Write(root, serving, kept, log); }
        return suspension;
    }

    async Task<KeeperSuspension?> SuspendKeepersForUpdateAsync(TurnHold? held, CancellationToken ct)
    {
        if (!suspending.Wait(0)) { held?.Dispose(); log("not stopping for the update yet: a headless keeper is being refreshed"); return null; }
        List<KeeperHold> holds = [];
        try
        {
            // Holds an earlier refused update kept are given back first, before the keepers are listed (Q23): this stop suspends every
            // keeper itself, and a keeper still held then would be left out of it.
            if (held is null && TakeCarried() is { } carry) { GiveBack(carry.Store, carry.Holds); }
            if (Existing() is not { } current) { return new([], true); }
            // #9855: a keeper still loading a resumed session is not connected yet, so it would be left out; the update waits for it.
            if (Loading(current) is > 0 and var loading)
            {
                log($"not stopping for the update yet: {loading} headless session(s) still loading a resumed session");
                if (held is not null) { GiveBack(current, [.. held.Take()]); }
                throw new TurnsBusyException(loading,
                    $"{loading} headless session{(loading == 1 ? " is" : "s are")} still loading a resumed session", resumed: held is not null);
            }
            var earlier = StillAwaited([]);
            var keepers = Connected(current);
            List<KeeperHold> suspended;
            List<Guid> unlinked = [];
            if (held is null)
            {
                if (keepers.Count == 0) { return Earlier(earlier); }
                // Q25 thread 5052338544: rows are awaited from the moment they are suspended, so no earlier keeper's recovery resumes them
                // while this attempt's keepers are still being asked to end.
                var pre = keepers.Where(k => Process(k.Value) is { } keeper && awaited.TryAdd(k.Key, keeper)).Select(k => k.Key).ToList();
                var (busy, all) = current.SuspendAll([.. keepers.Select(k => (k.Key, k.Value))]);
                Track(current, all);
                foreach (var k in pre.Where(k => all.All(h => h.Request != k))) { awaited.TryRemove(k, out _); }
                if (busy is not null)
                {
                    var why = $"headless session {busy[..Math.Min(8, busy.Length)]} {InTurn(busy)}";
                    log($"not stopping for the update yet: {why}");
                    throw new TurnsBusyException(1, why, inTurn: [busy]);
                }
                suspended = [.. all];
            }
            else
            {
                holds.AddRange(held.Take());
                var late = keepers.Where(k => holds.All(h => h.Request != k.Key)).ToList();
                var (busy, lateHeld, stale) = current.SuspendIdle([.. late.Select(k => (k.Key, k.Value))], Between(current, late.Select(k => k.Key), clock()), clock() - StaleTurn);
                Stale(stale);
                holds.AddRange(lateHeld);
                Holding(lateHeld);
                // Q2: a keeper that registered and began a turn after an unattended hold refuses the stop; no turn is cut without a press.
                if (!held.OverTurns && busy.Count > 0)
                {
                    log($"not stopping for the update yet: {busy.Count} headless session(s) began a turn while it waited");
                    GiveBack(current, holds);
                    throw new TurnsBusyException(busy.Count,
                        $"{busy.Count} headless session{(busy.Count == 1 ? "" : "s")} began a turn while the update waited", resumed: true, inTurn: busy);
                }
                // 7HWbt-: a press gives back an idle keeper outside the installation, as it leaves one in a turn there running (it registers
                // again with the new host); only one inside it (or unreadable) is suspended and asked to end.
                if (held.OverTurns && InPackage is { } package && holds.Where(h => Process(h.Keeper) is { } p && !package(p)).ToList() is { Count: > 0 } outside)
                {
                    GiveBack(current, outside);
                    holds.RemoveAll(outside.Contains);
                    foreach (var h in outside) { keepers.Remove(h.Request); }
                    log($"{outside.Count} idle headless session(s) running outside the installation left running (they register again with the new host)");
                }
                foreach (var h in holds) { keepers[h.Request] = h.Keeper; }
                // Q2: a press suspends a registered keeper not connected but still running (not asked to end); an exited (ended) one, never.
                foreach (var n in held.OverTurns ? current.NamedKeepers() : []) { if (alive is not null && Process(n.Keeper) is { } p && alive(p) && keepers.TryAdd(n.Request, n.Keeper)) { unlinked.Add(n.Request); } }
                suspended = [.. holds];
                var inTurn = keepers.Where(k => suspended.All(h => h.Request != k.Key)).ToList();
                var inside = inTurn.Where(k => InPackage is not { } package || Process(k.Value) is not { } p || package(p)).ToList();
                if (inside.Count > 0)
                {
                    // Awaited before they are suspended, as above (Q25), so no earlier keeper's recovery resumes them in this stopping host.
                    var pre = inside.Where(k => Process(k.Value) is { } keeper && awaited.TryAdd(k.Key, keeper)).Select(k => k.Key).ToList();
                    var over = current.SuspendAll([.. inside.Select(k => (k.Key, k.Value))], overTurns: true).Suspended;
                    suspended.AddRange(over);
                    foreach (var k in pre.Where(k => over.All(h => h.Request != k))) { awaited.TryRemove(k, out _); }
                }
                if (inTurn.Count > 0)
                {
                    log($"stopping for the update over {inTurn.Count} headless session(s) still in a turn: {inTurn.Count - inside.Count} left running"
                        + $" (they register again with the new host), {inside.Count} running from the installation suspended for the new host to resume");
                }
                Track(current, suspended);
                foreach (var h in holds) { holding.TryRemove(h.Request, out _); }
                holds = [];
                if (suspended.Count == 0) { return Earlier(earlier); }
            }
            using var bound = new CancellationTokenSource(EndSend);
            // 7HWbua: a press never refuses for a missed end or an open turn; each keeper suspended here runs from the installation (or is
            // unreadable), so it is sent keeper.end outright (over its turn), the install ends it, and its row stays suspended for the new host
            // to resume. A keeper registered but not connected (unlinked) is not asked. An unattended install still refuses.
            var press = held?.OverTurns == true;
            var asked = suspended.Where(h => !unlinked.Contains(h.Request)).ToList();
            var sent = await Task.WhenAll(asked.Select(h => press ? PressEndAsync(h.Request, bound.Token) : EndForUpdateAsync(h.Request, bound.Token, ct)));
            if (asked.Zip(sent).Where(s => s.Second.Open).ToList() is { Count: > 0 } open)
            {
                // #9148: a keeper answered that a turn began after the rows were read. Its session is given back as it was; the rest (ending,
                // unanswered or unreached), and any given back whose link was lost, stay suspended and are resumed together, in one recovery,
                // once their keepers exit, as after an abandoned stop. The update waits and tries again.
                var lost = Release(current, [.. open.Select(o => o.First)]) ?? [];
                Track(current, suspended);
                // Q25: a retry that finds only turns open, its links kept, raises no recovery (an empty one would resume every session).
                if ((KeeperProcess[])[.. lost, .. suspended.Except(open.Select(o => o.First)).Select(h => Process(h.Keeper)).OfType<KeeperProcess>()] is { Length: > 0 } recover)
                {
                    LinkLost?.Invoke(recover);
                }
                var (first, answer) = open[0];
                var why = $"headless session {first.Session[..Math.Min(8, first.Session.Length)]} found turn {answer.Turn ?? "?"} open"
                    + (open.Count > 1 ? $" (and {open.Count - 1} more)" : "");
                log($"not stopping for the update yet: {why}");
                throw new TurnsBusyException(open.Count, why, resumed: true);
            }
            Track(current, suspended);
            earlier = StillAwaited([.. suspended.Select(h => h.Request)]);
            var missed = sent.Count(s => !s.Sent);
            var ended = suspended.Select(h => Process(h.Keeper)).OfType<KeeperProcess>().ToList();
            log(missed == 0 ? $"suspended {ended.Count} headless keeper(s) for the update; the new host resumes their sessions"
                : press ? $"stopping for the update: {missed} suspended headless keeper(s) could not be asked to end; the install ends them and the new host resumes their sessions"
                : $"not stopping for the update yet: {missed} suspended headless keeper(s) could not be asked to end; all are resumed once they have exited");
            if (earlier.Count > 0) { return press ? new([.. ended, .. earlier], true) : Earlier([.. ended, .. earlier]); }
            return new(ended, missed == 0 || press);
        }
        catch (Exception e) when (e is not OutOfMemoryException and not TurnsBusyException)
        {
            if (holds.Count > 0 && Existing() is { } current) { GiveBack(current, holds); }
            log($"not stopping for the update yet: headless keepers could not be suspended ({e.GetType().Name})");
            return null;
        }
        finally { suspending.Release(); }
    }
    // Whether a keeper runs from the installation, which an update replaces (Program: KeeperImage.Replaceable); looked at only for a
    // person's press over a turn. Null: every keeper is taken as inside it.
    public Func<KeeperProcess, bool>? InPackage { get; set; }
    // How long the new host gives the keepers that were in a turn to register again before it says which did.
    public TimeSpan CameBackWithin { get; init; } = TimeSpan.FromMinutes(2);
    // After an update's restart: the sessions that had a turn running across it, or whose keeper is gone, and what became of each keeper.
    public Action<IReadOnlyList<(UpdateTurn Turn, KeeperFate Fate, string What)>>? TurnsAcrossUpdate { get; set; }

    // An update's stop given back: the host keeps running, so there is nothing for a next host to say.
    public void UpdateAbandoned() => UpdateTurns.Write(root, null, [], log);

    // The new host, once its pipe serves: what the last one kept of the keepers it stopped over is read once and said. A keeper still
    // alive reconnects within its backoff (30 s at most); one that has not by CameBackWithin is said so, its turn's outcome unknown: its
    // receipt stays as its keeper left it, never called processed and never sent again from here.
    public async Task ReportUpdateTurnsAsync(CancellationToken ct)
    {
        // Review of #8396: the record is profile-wide, so it is said only to the account that kept it, the same one still after the wait.
        var serving = account();
        if (UpdateTurns.Take(root, serving, log) is not { Count: > 0 } turns) { return; }
        var until = clock() + CameBackWithin;
        // Review of #8396: the turn went on only in the very process that held it; a newly registered row is a resumed session, whose turn
        // did not carry over. A row still suspended, or loading (registered at its resume nonce, its session not yet committed), is not yet
        // resumed (Q2). Gone only once its keeper is proven exited: one not back may still run, since KeeperLink retries forever (Silent).
        KeeperFate Fate(UpdateTurn t) => Existing() is not { } store ? Ended(t, null)
            : store.Launch(t.Request) is { GivenUp: false, Ended: false } own ? Judge(t, t.Request, own)
            // A session resumed from Launch moved to a new request (InboxStore.Adopt): it is judged there.
            : store.LaunchOf(t.Session) is { } moved && moved != t.Request && store.Launch(moved) is { GivenUp: false, Ended: false } now ? Judge(t, moved, now) : Ended(t, null);
        KeeperFate Judge(UpdateTurn t, Guid request, LaunchRow row) => row.ResumeFailed ? KeeperFate.Failed
            : row.Suspended || row.Loading ? KeeperFate.Resuming : !Channels.Connected().Contains(request) ? Ended(t, row)
            : row.Keeper == t.Keeper ? KeeperFate.Same : KeeperFate.Resumed;
        // A row registered to another keeper is a replacement not connected at the moment, so not gone either.
        KeeperFate Ended(UpdateTurn t, LaunchRow? row) => t.Keeper is not { } identity ? (row is null ? KeeperFate.Gone : KeeperFate.Silent)
            : row is { Keeper: { } replacement } && replacement != identity ? KeeperFate.Silent
            : Process(identity) is { } keeper && (exited is not null ? exited(keeper) : gone?.Invoke(keeper)) == true ? KeeperFate.Gone : KeeperFate.Silent;
        // A keeper that comes back may hold a turn that never ends: only what it reports over the new connection is said, so that is waited for.
        bool Unsaid(UpdateTurn t) => Fate(t) is KeeperFate.Gone or KeeperFate.Resuming or KeeperFate.Silent || (Fate(t) == KeeperFate.Same && t.Turn is not null && !Channels.Heard(t.Request));
        while (turns.Any(Unsaid) && clock() < until) { await Task.Delay(KeeperCheck, ct); }
        var said = turns.Select(t => (t, Fate(t))).Where(t => t.t.Turn is not null || t.Item2 is KeeperFate.Gone or KeeperFate.Failed or KeeperFate.Silent).Select(t => (t.t, t.Item2, t.Item2 switch
        {
            KeeperFate.Same => "its keeper is connected again; " + (!Channels.Heard(t.t.Request) ? "it has not yet reported whether the turn that was running is still open"
                : Channels.TurnOf(t.t.Session, clock())?.Turn.Turn == t.t.Turn ? "the turn that was running is still open" : "the turn that was running has since ended"),
            KeeperFate.Resumed => "the session was resumed under a new keeper; the turn that was running did not carry over, and its outcome is unknown",
            KeeperFate.Resuming => "its session has not been resumed yet; the turn that was running did not carry over, and its outcome is unknown",
            KeeperFate.Failed => "its session could not be resumed" + (t.t.Turn is null ? "" : "; the turn's outcome is unknown"),
            KeeperFate.Silent => $"its keeper has not connected again in {CameBackWithin.TotalSeconds:0} s and may still be running"
                + (t.t.Turn is null ? "" : "; its turn's outcome is unknown"),
            _ => $"its keeper has not connected again in {CameBackWithin.TotalSeconds:0} s and is gone; the session is not running"
                + (t.t.Turn is null ? "" : ", the turn's outcome is unknown") + "; resume it from Launch",
        })).ToList();
        if (said.Count == 0) { return; }
        if (account() != serving) { log(UpdateTurns.OtherAccount); return; }
        foreach (var (t, _, what) in said)
        {
            log($"[keeper-update-turn] session {t.Session[..Math.Min(8, t.Session.Length)]} " + (t.Turn is null ? "had no turn running" : $"had turn {t.Turn} running")
                + $" when the host restarted for the update: {what}");
        }
        try { TurnsAcrossUpdate?.Invoke(said); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"the turns running across the update could not be said: {e.GetType().Name}"); }
    }

    // #9148: a keeper that said it can be asked is asked to end only between turns (KeeperChannels.EndIfBetweenAsync); any other is sent
    // keeper.end, both within EndSend. Sent: it is ending. Open: it answered that a turn is open; it is not ending. Neither (unreached, no
    // answer in time, or cancelled): it may be ending, so it stays suspended and is resumed once it exits.
    // Q25: keepers an update's attempt suspended and left suspended, by launch; a retry is not complete, and no recovery resumes their
    // sessions, while one is alive (it may be ending or, unreached, still in a turn).
    readonly ConcurrentDictionary<Guid, KeeperProcess> awaited = new();
    bool Awaited(Guid key) => awaited.TryGetValue(key, out var keeper) && alive is not null && alive(keeper);

    void Track(InboxStore current, IEnumerable<KeeperHold> suspended)
    {
        foreach (var h in suspended)
        {
            if (current.Launch(h.Request) is { Suspended: true } && Process(h.Keeper) is { } keeper) { awaited[h.Request] = keeper; }
            else { awaited.TryRemove(h.Request, out _); }
        }
    }

    List<KeeperProcess> StillAwaited(IReadOnlyCollection<Guid> except)
    {
        foreach (var key in awaited.Keys.Where(k => !Awaited(k)).ToList()) { awaited.TryRemove(key, out _); }
        return [.. awaited.Where(e => !except.Contains(e.Key)).Select(e => e.Value)];
    }

    KeeperSuspension Earlier(List<KeeperProcess> ended)
    {
        if (ended.Count == 0) { return new([], true); }
        log("not stopping for the update yet: headless keepers an earlier attempt suspended have not exited; their sessions resume once they do");
        return new(ended, false);
    }

    // A person's press: keeper.end outright, over any turn (#9043).
    async Task<(bool Sent, bool Open, string? Turn)> PressEndAsync(Guid request, CancellationToken bound)
    {
        try { return (await Channels.EndAsync(request, bound), false, null); }
        catch (Exception e) when (e is not OutOfMemoryException) { return (false, false, null); }
    }

    async Task<(bool Sent, bool Open, string? Turn)> EndForUpdateAsync(Guid request, CancellationToken bound, CancellationToken ct)
    {
        try
        {
            if (!Channels.EndsBetween(request)) { return (await Channels.EndAsync(request, bound), false, null); }
            using var within = CancellationTokenSource.CreateLinkedTokenSource(bound, ct);
            return await Channels.EndIfBetweenAsync(request, within.Token) switch
            {
                { Ending: true } => (true, false, null),
                { Answered: true } a => (false, true, a.Turn),
                _ => (false, false, null),
            };
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return (false, false, null); }
    }

    // How long a keeper asked to end for a stuck turn may take to exit before that is logged (KeeperTurnWatch); it is never ended by its pid.
    public TimeSpan StuckExit { get; init; } = TimeSpan.FromSeconds(60);

    // KeeperTurnWatch: the keeper still reporting this turn is suspended alone, asked to end and waited out; then what its runtime ingested is
    // closed by the host. Null, nothing changed, unless it still reports that turn and idle (a fresh reading) agrees; not reached, it is
    // registered again and failed told why.
    public async Task<HeadlessSuspended?> SuspendStuckAsync(string session, string turn, CancellationToken ct, Func<DateTimeOffset, bool>? idle = null,
        Action<string>? failed = null, string? turnKeeper = null, DateTimeOffset? turnSince = null, Func<HeadlessSuspended, Task>? resume = null,
        Func<string?>? readOnly = null)
    {
        if (Existing() is not { } current || current.LaunchOf(session) is not { } request
            || Channels.TurnOf(session, clock())?.Turn is not { } open || open.Turn != turn
            // #8458 review: the same turn id under another keeper, or begun at another time, is not the turn the watch saw stuck.
            || turnSince is { } at && open.Since != at || turnKeeper is not null && (KeeperOf(session) ?? "") != turnKeeper
            || idle?.Invoke(open.Since) == false
            || current.Launch(request) is not { Registered: true, Keeper: { } keeper, Session: { } named, Nonce: var was } || named != session) { return null; }
        var (tag, since) = (request.ToString("D")[..8], open.Since);
        // Eng R5 (18:53): a launch that could not be resumed is never suspended, so nothing is left for a give-up.
        if (ReadSpawn(request, session) is null)
        {
            log($"launch {tag}: its stuck turn {turn} was left alone: its spawn settings were not kept");
            failed?.Invoke("its spawn settings were not kept");
            return null;
        }
        // #10414 review: the session's delivery claim is held from the suspension through the resume (as a refresh's, Ha3Ek), so a person's end
        // meanwhile is busy rather than satisfied by this keeper's exit and then undone by the resume; a session claimed now is tried again.
        var claim = Guid.NewGuid();
        if (Gate is { } claims && !claims.TryClaim(session, claim))
        {
            failed?.Invoke("its session is busy (a delivery or an end holds it)");
            return null;
        }
        var claimed = Gate is not null;
        try
        {
        // A keeper already asked to end (by a person's end, claimed and released first, or an earlier try whose send may have reached it) is
        // exiting or unreached: never suspended or resumed here; tried again once it reconnects, and left once it closes.
        if (!Channels.Live(request))
        {
            failed?.Invoke("its keeper was already asked to end");
            return null;
        }
        // #10639: asked to end only that turn (KeeperEndIfBetween.Judging), which a keeper that cannot be asked so would never be.
        if (!Channels.EndsBetween(request))
        {
            failed?.Invoke("its keeper cannot be asked to end only that turn");
            return null;
        }
        if (!current.Suspend(request, keeper, out var suspended)) { return null; }
        recovering[request] = 0;
        try
        {
            // #10414 review (G5): read-only can begin after the sweep began; then nothing is ended.
            var why = readOnly?.Invoke() is { } reason ? $"the host serves read-only ({reason})" : null;
            KeeperEndAnswer? answer = null;
            if (why is null)
            {
                // #10639: the keeper ends only while this turn, by id and start, is still the one open: one that ended, or a turn the runtime
                // started since, is live work and refused. Nothing is marked ending unless it answers ending, so a try that timed out is retried.
                try { answer = await Channels.EndIfBetweenAsync(request, ct, judged: (turn, since)); }
                catch (OperationCanceledException) { }
                log($"launch {tag}: suspended for its stuck turn {turn}; its keeper {answer switch { null => "was not reached", { Ending: true } => "is ending", { Answered: false } => "did not answer", var a => $"found turn {a.Turn ?? "?"} open" }}");
            }
            if (answer is not { Ending: true })
            {
                var undone = current.Unsuspend(request, keeper, was, suspended);
                log($"launch {tag}: {(undone ? "registered to its keeper again" : "its suspension had already changed")}; its stuck turn {turn} is tried again later");
                failed?.Invoke(why ?? answer switch
                {
                    null => "its keeper could not be reached to end it",
                    { Answered: false } => "its keeper did not answer whether it ended that turn",
                    var a => $"its keeper has another turn open ({a.Turn ?? "starting"})",
                });
                return null;
            }
            // Never ended by its pid: only its own graceful end withdraws what it held behind the turn as proven no-effect.
            // #10414 review: not seen alive is not proof (one that cannot be opened reads so); exited, when wired, else gone, proves it.
            if (Process(keeper) is { } process && alive is not null)
            {
                var waited = System.Diagnostics.Stopwatch.StartNew();
                var told = false;
                while (!(exited is not null ? exited(process) == true : gone is not null ? gone(process) : !alive(process)))
                {
                    if (!told && waited.Elapsed >= StuckExit) { told = true; log($"launch {tag}: its keeper has not exited since its stuck turn was suspended; the session resumes once it does"); }
                    // #10414 review: never past RefreshExit holding the claim; left suspended, as a refresh's, until the next host start.
                    if (waited.Elapsed >= StuckExit + RefreshExit)
                    {
                        refreshing[request] = 0;
                        log($"launch {tag}: its keeper has still not exited; its session resumes at the next host start");
                        failed?.Invoke("its keeper did not exit after it was asked to end");
                        return null;
                    }
                    await Task.Delay(KeeperCheck, ct);
                }
            }
            // Its keeper gone, the turn is over: only what reached RuntimeIngested is closed; one left keeper:submitting is the journal reconcile's.
            if (current.CloseTurnByHost(session, since) is > 0 and var closed)
            {
                log($"launch {tag}: {closed} message(s) its runtime ingested in stuck turn {turn} marked closed by the host (outcome unknown)");
            }
            if (ReadSpawn(request, session) is { } kept)
            {
                if (resume is not null) { await resume(kept); }
                return kept;
            }
            GiveUpResume(request, session, "its spawn settings were not kept");
            return null;
        }
        finally { recovering.TryRemove(request, out _); }
        }
        finally { if (claimed) { Gate!.Release(session, claim); } }
    }

    // #8439 part 2: taken by an update's suspension and by a refresh, so one keeper at most is refreshed at a time and never beside an update.
    readonly SemaphoreSlim suspending = new(1, 1);
    // Older keepers seen in a turn, from when; one past NeverIdleAfter is reported once (reported), never ended (#8600 open).
    readonly ConcurrentDictionary<Guid, DateTimeOffset> notIdle = new();
    readonly ConcurrentDictionary<Guid, byte> reported = new();
    // Launches a refresh suspended; Suspended leaves them out until their own keeper exited and the refresh resumed them (or the host restarts).
    readonly ConcurrentDictionary<Guid, byte> refreshing = new();
    // Launches a refresh passed over because their spawn settings were not kept (reported once each).
    readonly ConcurrentDictionary<Guid, byte> unkept = new();
    // The host's delivery gate (Program); null in tests that do not share one.
    public DeliveryGate? Gate { get; init; }
    public static readonly TimeSpan NeverIdleAfter = TimeSpan.FromMinutes(30);
    // How long a refreshed keeper has to exit after its end before the refresh stops waiting (the session then resumes at the next host start).
    public TimeSpan RefreshExit { get; init; } = TimeSpan.FromMinutes(1);

    // #8439 part 2: one connected keeper on a release older than current, between turns, is suspended (none while its session has a turn in
    // flight), asked to end and, once it has exited, resumed alone by resume. The launch refreshed, or null. A keeper in a turn is left
    // as it is; one never between turns past NeverIdleAfter is reported once. Null too when the keeper had not exited in RefreshExit.
    public async Task<Guid?> RefreshAsync(string current, Func<Guid, CancellationToken, Task> resume, CancellationToken ct)
    {
        if (!suspending.Wait(0)) { return null; }
        try
        {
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
                // Ha3Ek: the session's delivery claim is held from the suspension to the resume, so a person's end (StopService) is busy
                // meanwhile rather than satisfied by this keeper's exit and then undone by the resume.
                var claim = Guid.NewGuid();
                if (Gate is { } claims && !claims.TryClaim(session, claim)) { continue; }
                var claimed = Gate is not null;
                try
                {
                    // Q2: the candidate was taken before the claim; a keeper a person's end (claimed and released first) already asked to end, or
                    // that closed since, is exiting, never resumed. A reconnect since on the current release needs no refresh.
                    if (!Channels.Releases(current).Older.Contains(request)) { continue; }
                    if (Channels.Idle(request, now) is { } idle)
                    {
                        // Owned by this refresh before it is suspended: a bulk resume (the ending keeper's LinkLost) never starts it too.
                        // #9368: given up on any outcome but a keeper still up (never exited, or a throw while it runs): that one resumes at the next host start.
                        refreshing[request] = 0;
                        var held = false;
                        KeeperHold? open = null;
                        try
                        {
                            var (busy, suspended) = store.SuspendAll([(request, keeper)]);
                            if (busy is null && suspended.Count == 1)
                            {
                                notIdle.TryRemove(request, out _);
                                bool? resumed = false;
                                try { resumed = await EndRefreshedAsync(request, keeper, idle, ct); }
                                // A throw (a send or a wait cancelled, a failed resume) keeps the launch while its keeper is still up, so a
                                // bulk resume never starts the session beside it; that one resumes at the next host start.
                                catch when (Process(keeper) is { } up && alive is not null && alive(up)) { held = true; throw; }
                                if (resumed is { } done) { held = !done; return done ? request : null; }
                                // Held before the refresh lets go of it, so no bulk resume starts the session beside its open turn meanwhile.
                                open = suspended[0];
                                Holding([open]);
                            }
                        }
                        finally { if (!held) { refreshing.TryRemove(request, out _); } }
                        // #9148: its keeper found a turn open; the session is given back as it was and counts as not between turns.
                        if (open is not null) { GiveBack(store, [open]); }
                    }
                }
                finally { if (claimed) { Gate!.Release(session, claim); } }
                var since = notIdle.GetOrAdd(request, now);
                if (now - since >= NeverIdleAfter && reported.TryAdd(request, 0))
                {
                    log($"[keeper-release] launch {request:D} on release {Channels.ReleaseOf(request) ?? "unknown"} has not been between turns for" +
                        $" {(now - since).TotalMinutes:0} min; it is not refreshed while a turn is open");
                }
            }
            return null;

            // True once resumed; false when its keeper had not exited in RefreshExit (the launch then stays the refresh's). Null when a keeper
            // that can be asked to end only between turns (#9148) answered that a turn is open: it is not ending. Asked or sent, the end is
            // bounded by EndSend; unanswered or unreached, the keeper may be ending, so its exit is waited for as after keeper.end.
            async Task<bool?> EndRefreshedAsync(Guid request, string keeper, AgentBridge.Transport.IProtocolChannel idle, CancellationToken ct)
            {
                async Task<KeeperEndAnswer?> AskAsync()
                {
                    using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    bound.CancelAfter(EndSend);
                    try { return await Channels.EndIfBetweenAsync(request, bound.Token, idle); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return KeeperEndAnswer.Unanswered; }
                }
                var release = Channels.ReleaseOf(request) ?? "unknown";
                if (!Channels.EndsBetween(request))
                {
                    using var bound = new CancellationTokenSource(EndSend);
                    // #10271 Q36: a connection that replaced the idle one since is not between turns as far as the host knows.
                    if (await Channels.EndAsync(request, idle, bound.Token) is null)
                    {
                        log($"[keeper-release] launch {request:D}: its keeper reconnected; it is not refreshed now");
                        return null;
                    }
                }
                else if (await AskAsync() is { Answered: true, Ending: false } answer)
                {
                    log($"[keeper-release] launch {request:D}: its keeper found turn {answer.Turn ?? "?"} open; it is not refreshed now");
                    return null;
                }
                if (Process(keeper) is { } process && alive is not null)
                {
                    var until = clock() + RefreshExit;
                    while (alive(process))
                    {
                        if (clock() >= until)
                        {
                            log($"[keeper-release] launch {request:D}: its keeper on release {release} has not exited; its session resumes at the next host start");
                            return false;
                        }
                        await Task.Delay(KeeperCheck, ct);
                    }
                }
                log($"[keeper-release] launch {request:D}: its keeper on release {release} ended between turns; resuming it on {current}");
                await resume(request, ct);
                return true;
            }
        }
        finally { suspending.Release(); }
    }

    // Why a session holds an update, for the log the owner reads: its keeper's open turn, or work in flight its keeper has not said is done.
    // A turn report older than KeeperTurnReport.Stale is not said to be running: its keeper stopped confirming it.
    string InTurn(string session) => Channels.TurnOf(session, clock()) is { } open
        ? $"is in a turn (open since {open.Turn.Since.UtcDateTime:HH:mm:ss}Z)"
        : Channels.ReportedTurnOf(session) is { } last
            ? $"last reported a turn open since {last.Turn.Since.UtcDateTime:HH:mm:ss}Z and has since stopped confirming its state"
            : "has work in flight its keeper has not reported finished";
    Dictionary<Guid, string> Connected(InboxStore current) => Channels.Connected()
        .Select(r => current.Launch(r) is { Registered: true, Keeper: { } k, Session: not null } ? (r, k) : default)
        .Where(k => k.k is not null).ToDictionary(k => k.r, k => k.k);

    // #8864, a person's update, before the delivery fence (so a turn that needs a delivery or a commit to finish is never held up by it): each
    // keeper is held as soon as it is between turns, so no new turn starts there, and the rest are waited for up to the bound; no turn is cut.
    // Past it, a person's press (overTurns; owner, Dec 18: a press never refuses for a turn) keeps the holds and goes on, those still in a
    // turn left to SuspendForUpdateAsync. An unattended install throws TurnsBusyException saying how many were still in a turn, and the holds
    // are kept (P0, fleet rollout): the update's retry adopts them, so a host whose sessions are never all idle at once still drains to idle;
    // ones no retry adopts within CarryHolds are given back. Disposing the hold, or a cancelled wait, gives them back at once.
    public async Task<TurnHold> HoldTurnsAsync(TimeSpan wait, CancellationToken ct = default, bool overTurns = false)
    {
        var started = clock();
        var carry = TakeCarried();
        if (Existing() is not { } current)
        {
            if (carry is not null) { GiveBack(carry.Store, carry.Holds); }
            return new(this, null, [], overTurns);
        }
        if (carry is not null && carry.Store != current) { GiveBack(carry.Store, carry.Holds); carry = null; }
        List<KeeperHold> holds = [];
        if (carry is not null)
        {
            // One whose link ended since is given back (GiveBack resumes it once its keeper exits); the rest stay held.
            var open = Channels.Connected();
            var gone = carry.Holds.Where(h => !open.Contains(h.Request)).ToList();
            if (gone.Count > 0) { GiveBack(current, gone); }
            holds.AddRange(carry.Holds.Except(gone));
            log($"the update's retry keeps {holds.Count} headless session(s) held since its last try");
        }
        try
        {
            // busy names the sessions in a turn (#9044); total adds the resumes still loading (#9855), which have no name yet.
            var (until, busy, total) = (clock() + wait, (IReadOnlyList<string>)[], 0);
            while (true)
            {
                // The bound first (Q17): a last turn that ends only past it is gone over all the same.
                var at = clock();
                if (total > 0 && at >= until)
                {
                    // Q2: only a person's press (overTurns) goes on; an unattended install refuses, its holds kept for the retry, until its
                    // tries have refused for OverTurnsAfter (F3): then it goes on as a press does, naming the sessions that held it.
                    var since = refusing is { } run && started - run.Last <= CarryHolds ? run.Since : started;
                    var named = string.Concat(busy.Select(s => $"; {s[..Math.Min(8, s.Length)]} {InTurn(s)}"));
                    if (!overTurns && at - since < OverTurnsAfter)
                    {
                        log($"not stopping for the update: {total} headless session(s) still in a turn after {wait.TotalMinutes:0.#} min; none was interrupted, "
                            + $"and the {holds.Count} held stay held for its retry (up to {CarryHolds.TotalMinutes:0.#} min)" + named);
                        refusing = (since, at);
                        Carry(current, holds);
                        holds = [];
                        throw new TurnsBusyException(total, wait, busy);
                    }
                    if (!overTurns)
                    {
                        refusing = null;
                        log($"stopping for the update over turns: its tries have refused for {(at - since).TotalMinutes:0} min, {total} headless session(s) still in a turn" + named);
                        return new(this, current, holds, overTurns: true);
                    }
                    log($"stopping for the update: {total} headless session(s) still in a turn after {wait.TotalMinutes:0.#} min");
                    return new(this, current, holds, overTurns);
                }
                // Ha3Fr: a launch a refresh owns is left to it (its replacement may be registered but not yet named); the update's own
                // suspension waits on the refresh (suspending) and then finds it again. #10374: one given back early is waited for like a
                // turn until its mail is read, so the next try does not deafen it again. Freed after the bound, so a hold that reaches
                // MaxHeld as a press goes on (PersonTurnWait is MaxHeld too) is used rather than given back and taken again.
                holds = Free(current, holds, at);
                var keepers = Connected(current).Where(k => !refreshing.ContainsKey(k.Key) && holds.All(h => h.Request != k.Key)).ToList();
                var reading = keepers.Select(k => Reading(current, k.Key, at)).OfType<string>().ToList();
                var idle = keepers.Where(k => !released.ContainsKey(k.Key)).ToList();
                var (inTurn, held, stale) = current.SuspendIdle([.. idle.Select(k => (k.Key, k.Value))], Between(current, idle.Select(k => k.Key), at), at - StaleTurn);
                Stale(stale);
                holds.AddRange(held);
                Holding(held);
                busy = [.. inTurn, .. reading];
                total = busy.Count + Loading(current);
                TurnWaiting = total == 0 ? null : (total, until);
                if (total == 0) { return new(this, current, holds, overTurns); }
                await Task.Delay(KeeperCheck, ct);
            }
        }
        catch { GiveBack(current, holds); throw; }
        finally { TurnWaiting = null; }
    }

    // OverTurns: a person's press, consent to go over a turn (Q2). Without it a turn found at suspension refuses the stop, as before #9043.
    public sealed class TurnHold(HeadlessLauncher owner, InboxStore? store, List<KeeperHold> holds, bool overTurns = false) : IDisposable
    {
        internal bool OverTurns { get; } = overTurns;
        List<KeeperHold>? holds = holds;
        internal IReadOnlyList<KeeperHold> Take() => Interlocked.Exchange(ref holds, null) ?? [];
        internal IReadOnlyList<KeeperHold> Held => Volatile.Read(ref holds) ?? [];
        public void Dispose() { if (Interlocked.Exchange(ref holds, null) is { } given && store is not null) { owner.GiveBack(store, given); } }
    }
    // Holds taken while waiting out turns, given back: a row something else changed meanwhile is left to the usual resume of suspended rows.
    // One whose link ended meanwhile (its keeper refused at the old nonce, and exiting) stays suspended and is resumed once it has exited.
    void GiveBack(InboxStore current, IReadOnlyCollection<KeeperHold> holds)
    {
        if (Release(current, holds) is { } lost) { LinkLost?.Invoke(lost); }
    }
    // GiveBack without the notice: the keepers of the sessions left suspended, null if none, for the caller to resume in its own one.
    List<KeeperProcess>? Release(InboxStore current, IReadOnlyCollection<KeeperHold> holds)
    {
        var open = Channels.Connected();
        var lost = holds.Where(h => !open.Contains(h.Request) || (alive is { } a && Process(h.Keeper) is { } p && !a(p))).ToList();
        foreach (var h in holds.Except(lost))
        {
            try { if (!current.Unsuspend(h)) { log($"headless session {h.Session[..Math.Min(8, h.Session.Length)]} changed while held for the update; it is resumed as after an update"); } }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"a headless keeper held for the update could not be given back ({e.GetType().Name})"); }
        }
        foreach (var h in holds) { holding.TryRemove(h.Request, out _); waking.TryRemove(h.Request, out _); }
        if (lost.Count == 0) { return null; }
        log($"{lost.Count} headless session(s) lost their link while held for the update; they are resumed once their keepers exit");
        return [.. lost.Select(h => Process(h.Keeper)).OfType<KeeperProcess>()];
    }
    void Holding(IEnumerable<KeeperHold> held) { foreach (var h in held) { holding.TryAdd(h.Request, (clock(), h)); } }

    // #10374 (B, Eng R8): the longest an update holds a keeper, carried across its tries or not. Past it the keeper is given back to read its
    // mail; an unattended update that never finds every session idle at once held some sessions deaf for hours.
    public static readonly TimeSpan MaxHeld = TimeSpan.FromMinutes(10);

    // #10714 (F2, Eng R8): work in flight none of which has moved for this long, on a session whose keeper says it is between turns, is not
    // a turn: its runtime took it and never said so (a host, Dec 30: "acp-turn" receipts admitted hours before held every unattended update).
    public static readonly TimeSpan StaleTurn = TimeSpan.FromMinutes(30);

    // #10714 (F3, owner, Dec 30): how long an unattended update's tries may refuse for turns before one goes over them. A try that starts
    // more than CarryHolds after the last refusal begins a new run.
    public static readonly TimeSpan OverTurnsAfter = TimeSpan.FromHours(1);
    (DateTimeOffset Since, DateTimeOffset Last)? refusing;

    // The sessions whose keepers said, on their current connection, that they are between turns and end only between turns (ends: if-between,
    // #10724 review): such a keeper checks for itself before any end, so a turn it never reported is never cut short.
    HashSet<string> Between(InboxStore current, IEnumerable<Guid> requests, DateTimeOffset now) =>
        [.. requests.Where(Channels.EndsBetween).Select(r => current.Launch(r)?.Session).OfType<string>().Where(s => Channels.ReportOf(s, now) is (true, null))];
    void Stale(IReadOnlyList<string> stale)
    {
        foreach (var s in stale)
        {
            log($"headless session {s[..Math.Min(8, s.Length)]} held for the update: its keeper is between turns and its work in flight has not moved"
                + $" for {StaleTurn.TotalMinutes:0} min (left as it is)");
        }
    }

    // Holds past MaxHeld or woken by a person's message, given back and kept from the next hold until their mail is read; the rest returned.
    List<KeeperHold> Free(InboxStore current, List<KeeperHold> holds, DateTimeOffset now)
    {
        var free = holds.Where(h => waking.ContainsKey(h.Request) || (holding.TryGetValue(h.Request, out var held) && now - held.Since >= MaxHeld)).ToList();
        if (free.Count == 0) { return holds; }
        foreach (var h in free) { released[h.Request] = (h.Session, now); }
        log($"{free.Count} headless session(s) held for the update are given back to read their mail (a person wrote, or held {MaxHeld.TotalMinutes:0.#} min)");
        GiveBack(current, free);
        return [.. holds.Except(free)];
    }

    // The session of a keeper given back early whose mail is still unread (not to be held yet); null once it is read, and forgotten then.
    // Only for MaxHeld after its release: mail the dispatcher parks for good (a revision limit, a sequence gap) stays queued, and must not
    // refuse every later unattended update.
    string? Reading(InboxStore current, Guid request, DateTimeOffset now)
    {
        if (!released.TryGetValue(request, out var r)) { return null; }
        if (now - r.At < MaxHeld && current.Undrained(r.Session)) { return r.Session; }
        released.TryRemove(request, out _);
        return null;
    }

    // #10374 (A, Eng R8): a person's message to a session an update holds gives that hold back, at the wait's next check or, between an
    // unattended update's tries, now. Agent mail waits for the update (or MaxHeld) as before.
    public void Wake(string session)
    {
        if (Existing()?.LaunchOf(session) is not { } request || !holding.ContainsKey(request)) { return; }
        waking[request] = 0;
        // Under carryGate, so a retry adopting the carry meanwhile finds either all of it or what is still held, never none.
        lock (carryGate) { if (Interlocked.Exchange(ref carried, null) is { } carry) { Carry(carry.Store, Free(carry.Store, carry.Holds, clock())); } }
    }
    Carried? TakeCarried() { lock (carryGate) { return Interlocked.Exchange(ref carried, null); } }

    // Holds an update refused past its bound kept for its retry (the app retries within 5 min), so sessions held then start no turn
    // meanwhile; given back if no retry adopts them within CarryHolds, or by the first one's MaxHeld.
    public TimeSpan CarryHolds { get; set; } = TimeSpan.FromMinutes(10);
    sealed record Carried(InboxStore Store, List<KeeperHold> Holds);
    Carried? carried;
    readonly object carryGate = new();
    void Carry(InboxStore current, List<KeeperHold> holds)
    {
        if (holds.Count == 0) { return; }
        var carry = new Carried(current, holds);
        if (Interlocked.Exchange(ref carried, carry) is { } older) { GiveBack(older.Store, older.Holds); }
        var due = holds.Select(h => holding.TryGetValue(h.Request, out var held) ? held.Since + MaxHeld - clock() : CarryHolds).Append(CarryHolds).Min();
        _ = Task.Delay(due > TimeSpan.Zero ? due : TimeSpan.Zero).ContinueWith(_ =>
        {
            if (Interlocked.CompareExchange(ref carried, null, carry) != carry) { return; }
            log($"no retry of the update came within {due.TotalMinutes:0.#} min; the {carry.Holds.Count} headless session(s) held for it are given back");
            foreach (var h in carry.Holds) { released[h.Request] = (h.Session, clock()); }
            GiveBack(carry.Store, carry.Holds);
        }, TaskScheduler.Default);
    }
    // Given the keepers of sessions left suspended by GiveBack: the host resumes those sessions once they have exited.
    public Action<IReadOnlyList<KeeperProcess>>? LinkLost { get; set; }

    // While a person's update waits out turns (#8864): how many headless sessions are still in one, and until when it waits.
    public (int Busy, DateTimeOffset Until)? TurnWaiting
    {
        get => turnWaiting;
        private set
        {
            if (turnWaiting == value) { return; }
            turnWaiting = value;
            TurnWaitingChanged?.Invoke();
        }
    }
    (int Busy, DateTimeOffset Until)? turnWaiting;
    // host.status carries TurnWaiting (#10449), so the app's Updating screen says what it waits for.
    public event Action? TurnWaitingChanged;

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
                FailedLoad(request, waiting);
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

// HeadlessLauncher.HoldTurnsAsync past its bound (#8864): how many headless sessions were still in a turn; the holds are kept for the retry.
// SuspendForUpdateAsync (#9039): the turn that refused the stop, named, rather than the plain DeliveryBusy.
public sealed class TurnsBusyException : SessionsInTurnException
{
    // #9044: inTurn, the sessions in a turn by id, go beside the refusal's reason on the wire.
    public TurnsBusyException(int busy, TimeSpan wait, IReadOnlyList<string>? inTurn = null) : base(HostStopRequest.TurnsBusy(busy, wait), inTurn ?? []) { Busy = busy; }
    public TurnsBusyException(int busy, string why, bool resumed = false, IReadOnlyList<string>? inTurn = null)
        : base(HostStopRequest.TurnBusyNow(why, resumed), inTurn ?? []) { Busy = busy; }
    public int Busy { get; }
}

// HeadlessLauncher.SuspendForUpdateAsync: the suspended keepers' processes, and whether the stop goes ahead (every one asked to end, or a person's press).
public sealed record KeeperSuspension(IReadOnlyList<KeeperProcess> Ended, bool Complete);

// Where a keeper's program is: in a folder an update replaces, elsewhere (the runtime copy), or not readable.
public static class KeeperImage
{
    // Review of #8396: what an update replaces is every payload, <root>\current and all of <root>\slots (<root> above the host's own
    // payload), not the whole root, where the runtime copy may sit. No such layout: the host's folder.
    public static IReadOnlyList<string> Payloads(string own)
    {
        own = Path.TrimEndingDirectorySeparator(Path.GetFullPath(own));
        var parent = Path.GetDirectoryName(own);
        var installation = string.Equals(Path.GetFileName(own), "current", StringComparison.OrdinalIgnoreCase) ? parent
            : string.Equals(Path.GetFileName(parent), "slots", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(parent) : null;
        return installation is null ? [own] : [Path.Combine(installation, "current"), Path.Combine(installation, "slots")];
    }

    public static bool Replaceable(string image, string own) => Payloads(own).Any(folder => Under(image, folder));

    public static bool? InFolder(KeeperProcess keeper, string folder)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(keeper.Pid);
            // The pid may be another process's by now: only the one that started when the keeper did is read.
            if ((process.StartTime.ToUniversalTime() - keeper.StartedAt.UtcDateTime).Duration() > TimeSpan.FromSeconds(1) || process.MainModule?.FileName is not { } image) { return null; }
            return Replaceable(image, folder);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }

    // Review of #8396: a prefix test failed for a filesystem root (its separator kept, so "C:\\"); the relative path is read instead.
    public static bool Under(string image, string folder) =>
        Path.GetRelativePath(Path.GetFullPath(folder), Path.GetFullPath(image)) is var relative && relative != "." && !Path.IsPathRooted(relative)
            && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
}

// What became of a keeper across an update's restart: the same process connected again, another one resumed the session, or none
// (Gone: its process proven exited, or nothing left of it; Silent: not back, and it may still run).
public enum KeeperFate { Same, Resumed, Gone, Resuming, Failed, Silent }

// A headless session's keeper when the host stopped for an update: its launch, session, the turn it had running (null: none), and the
// keeper process itself, as its launch row named it (pid and start time), which a keeper resumed for the session never shares.
public sealed record UpdateTurn(Guid Request, string Session, string? Turn, string? Keeper = null);

// What a host stopping for an update keeps of its keepers, for the host that starts after it: one small file in the inbox folder, written
// before the stop is accepted and read once (then deleted). Not kept, the next host says nothing; nothing else depends on it.
public static class UpdateTurns
{
    public const string FileName = "update-turns.json";
    public const int MaxBytes = 256 * 1024;
    public const string OtherAccount = "the turns running across the update were for another account; not said";

    // What is kept: the account the stopping host served, and its keepers. An older bare list is no record.
    public sealed record Kept(string? Account, IReadOnlyList<UpdateTurn> Turns);

    // Letters, digits, and - . _ : only, 64 at most; null when nothing is left.
    public static string? Plain(string? text) =>
        text is null ? null : new string([.. text.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or ':').Take(64)]) is { Length: > 0 } plain ? plain : null;

    public static void Write(string folder, string? account, IReadOnlyList<UpdateTurn> turns, Action<string> log)
    {
        try
        {
            var path = Path.Combine(folder, FileName);
            if (turns.Count == 0) { File.Delete(path); return; }
            Directory.CreateDirectory(folder);
            File.WriteAllText(path, JsonSerializer.Serialize(new Kept(account, turns)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"the turns running across the update could not be kept ({e.GetType().Name}); the next host will not say them"); }
    }

    // Read and deleted: said once, by one host, and only for the account that kept it (none known on either side: not said).
    public static IReadOnlyList<UpdateTurn>? Take(string folder, string? account, Action<string> log)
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
            if (JsonSerializer.Deserialize<Kept>(text) is not { Turns: { } turns } kept) { return null; }
            if (account is not { Length: > 0 } || kept.Account != account) { log(OtherAccount); return null; }
            return turns.Where(t => t is not null && t.Request != Guid.Empty).Take(256)
                .Select(t => t with { Session = Plain(t.Session) ?? "", Turn = Plain(t.Turn) }).Where(t => t.Session.Length > 0).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // Review of #8396: a record that failed to read is still deleted where it can be, so no later host tries it again.
            try { File.Delete(path); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            log($"the turns running across the update could not be read ({e.GetType().Name})");
            return null;
        }
    }
}
