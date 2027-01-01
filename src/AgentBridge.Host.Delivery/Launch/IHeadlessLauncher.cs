using AgentBridge.Protocol;
using AgentBridge.Host.Core;

namespace AgentBridge.Host.Delivery.Launch;

// L3 of headless launch (inbox-contract §6, r-t): the host's headless path. A request with headless set never reaches the console launcher:
// LaunchService settles it as it would a console launch (workspace, model, permissions, the launch's Copilot account) and hands the result
// here, or refuses it when no path is composed.
public interface IHeadlessLauncher
{
    Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct);

    // The session this launch's keeper already named (a replay after a host restart), else null: nothing is prepared again for it.
    string? Named(Guid key) => null;

    // Whether a registered process is the one this launch's keeper runs: under that keeper in the process tree (no console starter
    // proves it, as for a console launch). False when it cannot be told.
    bool Owns(Guid key, SessionProcess process) => false;
    // S59: the launch whose keeper named this session and runs this process (Owns), so a record made for it can follow its next resume.
    Guid? KeeperOf(string session, SessionProcess process) => null;

    // Why a new headless launch could not begin now (the switch, the account, the inbox side, the launch store's room), read without starting
    // or persisting anything; null when it could. A defaulted launch goes typed instead (#7634).
    string? Admits() => null;

    // Whether the keeper this launch's row registered still runs (after a host restart, one not yet named may still name its session).
    bool KeeperAlive(Guid key) => false;

    // Whether the inbox side that delivers a first prompt is bound; until then a new headless launch is refused and not advertised.
    bool Composed { get; }

    // N7c2: whether this path's keepers report their permission prompts to be answered through the inbox (N7c1). A path that does not
    // runs Allow all only (#8539): an Ask session would wait on its first prompt for good.
    bool AnswersPermissions => false;

    // After an app update (inbox-contract §7.6): the launches whose keepers it suspended, with what each was spawned with.
    IReadOnlyList<HeadlessSuspended> Suspended() => [];
    // #8439 part 2: the one launch a keeper refresh suspended, which Suspended leaves out so only the refresh resumes it.
    HeadlessSuspended? Refreshed(Guid key) => Suspended().FirstOrDefault(s => s.Key == key);
    // Every session a launch suspended or left failed, on any account's store, read only and giving nothing up (ResumableRetention
    // protects them). Null when a store could not be read.
    IReadOnlySet<string>? SuspendedSessions() => Suspended().Select(s => s.Session).ToHashSet(StringComparer.OrdinalIgnoreCase);
    // Spawns a keeper that loads the suspended session (start: its settled spawn, the account and credential made again, never persisted).
    // Null once the keeper named the session again; else why not (given up unless held: then suspended). start.Holder (#8257 review) is read
    // inside the nonce update: its refusal is returned as it is and the row is left suspended, for the caller to decide.
    Task<string?> ResumeAsync(HeadlessStart start, string session, CancellationToken ct) => Task.FromResult<string?>("unsupported");
    // A resume of a launch already starting: nothing is given up (the starting one owns the row).
    const string AlreadyStarting = "its launch is already starting";
    // Whether this request's row is a suspended one (an adoption, or an update's keeper, not yet resumed): RecoverHeadless keeps its record.
    bool Adopting(Guid key) => false;
    // #8257 review: whether this request's resume is still owned (suspended, or claimed by an attempt whose keeper is loading the session): an
    // unbound adoption record is dropped only when its row recorded a terminal failure, never under a winner that has yet to bind it.
    bool ResumeOwned(Guid key) => Adopting(key);
    // Whether this request already has a launch row (any state): an audited retry after a restart is reconciled with it, never launched anew.
    bool HasLaunch(Guid key) => false;
    // A suspended launch that is not resumed: marked resume-failed, logged with a fixed code, and the session raises an error.
    void GiveUpResume(Guid key, string session, string reason) { }
    // Convert to headless: a typed session whose console has exited, made a launch born suspended with these spawn settings, its input the
    // inbox's. Null, or why not (then nothing is kept).
    string? Adopt(HeadlessSuspended s) => "unsupported";
    // #10076: an ended session's kept settings (or why not); Reopen adopts them under key, giving the old launch up atomically.
    (HeadlessSuspended? Kept, string? Refusal) Reopenable(string session) => (null, "unsupported");
    string? Reopen(Guid key, HeadlessSuspended kept, Func<string?>? holder = null) => "unsupported";
}

// A suspended launch: what its first keeper was spawned with (persisted at that spawn: nothing secret), and its session.
// Effort and context are null when the launch had none (and in a spawn file kept before they were).
public sealed record HeadlessSuspended(Guid Key, string Session, string Directory, string? Model, bool AllowAll, int Depth,
    string? Effort = null, string? Context = null);

// What a keeper is started with: the settled launch. Environment is the session's (the account's token included, never logged); Copilot is
// the CLI the keeper runs over ACP.
public sealed record HeadlessStart(LaunchRequest Request, Guid Key, string Peer, string Directory, string Copilot, string? Model,
    bool AllowAll, IReadOnlyDictionary<string, string?> Environment)
{
    // The keeper named its session (its first keeper.session ack, a late one too): LaunchService follows the session's registration.
    public Action<string>? Committed { get; init; }
    // The keeper is gone without naming a session: nothing was started, and what the launch prepared is given up.
    public Action? Ended { get; init; }
    // The launch's effort and context (#8288 row 5): the keeper applies them after its session starts. Null: the runtime's default.
    public string? Effort { get; init; }
    public string? Context { get; init; }
    // The keeper process started (pid and start time): the launch's agent credential is bound to it (H2).
    public Action<int, DateTimeOffset>? Spawned { get; init; }
    // A remote launch's slot proof (#7338 follow-up), asked again just before the keeper is spawned: a refusal there starts no keeper.
    public Func<string?>? StillFresh { get; init; }
    // A stuck turn's resume that will be tried again (KeeperTurnWatch): a keeper that fails to load the session leaves the launch suspended,
    // its nonce turned over, and the failure is returned with RetryPrefix instead of being given up.
    public bool Retry { get; init; }
    public const string RetryPrefix = "retry: ";
    // A resume's current holder (why another runtime may hold its session), read in the store and at the spawn, last thing before the adopt
    // commits: held, it stays suspended and adopts nothing.
    public Func<string?>? Holder { get; init; }
    // The session's agent depth (an agent's launch 1, a person's 0), kept with the spawn so a resume issues its credential at the same depth.
    public int Depth { get; init; }
}
