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
    // Null once the keeper named the session again; otherwise why not, and the launch was given up (GiveUpResume), unless start.Holder
    // held its session: then it stays suspended.
    Task<string?> ResumeAsync(HeadlessStart start, string session, CancellationToken ct) => Task.FromResult<string?>("unsupported");
    // A suspended launch that is not resumed: marked resume-failed, logged with a fixed code, and the session raises an error.
    void GiveUpResume(Guid key, string session, string reason) { }
    // Convert to headless: a typed session whose console has exited, made a launch born suspended with these spawn settings, its input the
    // inbox's. Null, or why not (then nothing is kept).
    string? Adopt(HeadlessSuspended s) => "unsupported";
    // #10076: a headless session whose keeper is proven gone (an update, a crash or a reboot), its input still the inbox's, with the spawn
    // settings its launch kept (Key: that launch); else why not, a fixed code: live and keeper-unknown while its keeper may still run.
    (HeadlessSuspended? Kept, string? Refusal) Reopenable(string session) => (null, "unsupported");
    // #10076: that session made a launch born suspended under key with kept's settings, its ended launch given up in one transaction, so its
    // input stays the inbox's; the caller then resumes it as an update's (ResumeAsync). Null, or why not (then nothing changed). holder, when
    // given, is read in that transaction, last before it commits: its words refuse it.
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
    // A resume's (#10078 review): what holds its session now, read in the store's resume and again just before the keeper is spawned. A
    // holder there starts no keeper and gives nothing up: the launch stays suspended, and ResumeAsync answers the holder's words.
    public Func<string?>? Holder { get; init; }
    // The session's agent depth (an agent's launch 1, a person's 0), kept with the spawn so a resume issues its credential at the same depth.
    public int Depth { get; init; }
}
