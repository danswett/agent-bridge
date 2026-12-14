using System.Collections.Concurrent;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Inbox.Launch;
using AgentBridge.Inbox.Store;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// L3c-2 of headless launch (inbox-contract §6 and §7.6; Eng's L5 ruling, Dec 13): the host's headless path, composed. A settled launch
// (LaunchService.HeadlessAsync) starts one keeper, `agent-bridge-host keeper`, with nothing inherited and the session's environment, the
// launch's account in it. The keeper registers (KeeperRegistration admits only the process spawned here for that request and nonce), starts
// Copilot over ACP, and names its session (keeper.session); the session is inbox-owned before the launch answers started with it. Admitted
// only while the person's agents.headless.copilot is on, and the refusal names it. The store is the signed-in account's (HostInbox.OrCreate,
// MESSAGING's L5 seam); input ownership is HostInbox's, read whatever this switch says.
public sealed class HeadlessLauncher : IHeadlessLauncher
{
    public const string Off = "agents.headless.copilot is off on this host";

    readonly Func<bool> enabled;
    readonly Func<InboxStore?> store;
    readonly Func<string?> account;
    readonly string root;
    readonly Func<string?> copilot;
    readonly Func<HeadlessStart, IReadOnlyList<string>, KeeperProcess> startKeeper;
    readonly Func<DateTimeOffset> clock;
    readonly Action<string> log;
    readonly Lock gate = new();
    // Until its keeper names a session, however long that takes: a commit after the launch stopped waiting still hands over the first prompt.
    readonly ConcurrentDictionary<Guid, Pending> pending = new();
    (InboxStore Store, HeadlessLaunch Launch, KeeperRegistration Registration)? composed;

    sealed record Pending(HeadlessStart Start, TaskCompletionSource<string> Session);

    // The keeper starts Copilot and ACP negotiates before it can name a session; past this the launch answers unconfirmed.
    public TimeSpan CommitWait { get; init; } = TimeSpan.FromSeconds(90);
    // After a composition over a store, when the rows a host restart left starting are given up (HeadlessLaunch's registration grace).
    public TimeSpan SweepAfter { get; init; } = HeadlessLaunch.RegistrationGrace;
    // What the sweep waits on before it runs (tests release it); by default SweepAfter.
    internal Func<Task>? SweepDelay { get; init; }

    // A session's keeper channel (L4): StopOptions.InboxEnd and the inbox's wake reach the keeper through it.
    public KeeperChannels Channels { get; }

    // The first prompt goes through the inbox, never typed (MESSAGING's HostInboxDelivery): held before the keeper is started, then delivered,
    // keyed by the launch request so a repeat is the same operation, on every keeper.session ack (retries included). Unset: nothing is held.
    public Action<Guid, string, string>? HoldFirstPrompt { get; set; }
    public Func<Guid, string, CancellationToken, Task>? DeliverFirstPrompt { get; set; }

    // store: the signed-in account's store, opened on demand; copilot: the Copilot CLI this host launches; startKeeper: starts
    // `agent-bridge-host keeper <arguments>` for a launch and returns the process it started (KeeperProcesses.Start).
    public HeadlessLauncher(Func<bool> enabled, Func<InboxStore?> store, Func<string?> account, string root, Func<string?> copilot,
        Func<HeadlessStart, IReadOnlyList<string>, KeeperProcess> startKeeper, Func<DateTimeOffset>? clock = null, Action<string>? log = null)
    {
        this.enabled = enabled;
        this.store = store;
        this.account = account;
        this.root = root;
        this.copilot = copilot;
        this.startKeeper = startKeeper;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.log = log ?? (_ => { });
        Channels = new(session => Existing()?.LaunchOf(session));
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

    // The store, made on demand only while the switch is on. Off, the keeper ops and the channels read a store a launch already made (a keeper
    // admitted before the switch went off still registers and names its session), and a host that never ran the pilot gets none: dark is dark.
    InboxStore? Existing() =>
        enabled() || account() is { Length: > 0 } signedIn && File.Exists(InboxStore.FileOf(root, signedIn)) ? store() : null;

    // At host start: composes over a store a launch already made (never making one), so a restart's starting rows are swept even if nothing
    // launches or registers afterwards.
    // A store that cannot be opened (corrupt, locked, a newer schema) never stops the host starting: only this pass is lost, and the launch
    // and keeper ops that need the store refuse as before.
    public void Recover()
    {
        try { Compose(); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"headless: the inbox store could not be opened at host start ({e.GetType().Name}); restart recovery waits for the next composition"); }
    }

    async Task SweepAsync(HeadlessLaunch launch)
    {
        // A failed pass resumes where it stopped (HeadlessLaunch keeps its candidates): tried three times, a grace apart.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await (SweepDelay?.Invoke() ?? Task.Delay(SweepAfter));
                if (await launch.SweepAsync() is > 0 and var given) { log($"headless: {given} launch(es) a host restart left starting were given up (relaunch them)"); }
                return;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                log(attempt < 3 ? $"headless: the restart sweep failed ({e.GetType().Name}); retrying"
                    : $"headless: the restart sweep failed ({e.GetType().Name}); it runs again at the next host start or sign-in");
            }
        }
    }

    public HeadlessLaunch? Launch() => Compose()?.Launch;
    public KeeperRegistration? Registration() => Compose()?.Registration;

    // What a registered keeper is told: the account, the store and the Copilot CLI it runs (none of it secret). Known after a host restart,
    // so a keeper that outlived it registers again.
    public KeeperHostDetails? Details() =>
        account() is { Length: > 0 } signedIn && copilot() is { Length: > 0 } cli ? new(signedIn, root, cli) : null;

    public async Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct)
    {
        if (!enabled()) { return new(LaunchOutcome.Refused, Off); }
        if (Launch() is not { } headless) { return new(LaunchOutcome.Refused, "this host is not signed in to an account, so no headless session was started"); }
        // A replay of a launch whose keeper had already named its session (after a host restart, say) answers with it and hands nothing over
        // again. Read before anything is started, so a keeper of this attempt naming its session early is never taken for one.
        if (store()?.Launch(start.Key) is { Session: { } named }) { return new(LaunchOutcome.Started) { Session = named }; }
        var waiting = new Pending(start, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!pending.TryAdd(start.Key, waiting)) { return new(LaunchOutcome.Refused, "this launch request is already starting"); }
        if (start.Request.Prompt is { Length: > 0 } prompt) { HoldFirstPrompt?.Invoke(start.Key, prompt, start.Peer); }
        var reply = await headless.LaunchAsync(start.Key, ct);
        if (reply.Status == AgentBridge.Inbox.Launch.LaunchStatus.Refused)
        {
            pending.TryRemove(new(start.Key, waiting));
            return new(LaunchOutcome.Refused, $"the headless launch was refused ({reply.Refused})");
        }
        try { return new(LaunchOutcome.Started) { Session = await waiting.Session.Task.WaitAsync(CommitWait, ct) }; }
        catch (TimeoutException)
        {
            log($"launch {start.Key.ToString("D")[..8]}: headless keeper named no session within {CommitWait.TotalSeconds:0} s");
            return new(LaunchOutcome.Unconfirmed, "the headless keeper started, but its session was not seen in time; check the host log");
        }
    }

    // keeper.session acked (each ack, a retry's too): the session is inbox-owned now, and its held first prompt is delivered.
    public void Committed(Guid request, string session)
    {
        if (pending.TryRemove(request, out var waiting)) { waiting.Session.TrySetResult(session); }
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
        var arguments = new KeeperArguments(request, nonce, start.Directory, start.AllowAll ? AcpPermissions.AllowAll : AcpPermissions.Ask, start.Model);
        return startKeeper(start, arguments.ToArguments());
    }
}