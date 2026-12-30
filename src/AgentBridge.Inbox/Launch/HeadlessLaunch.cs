using AgentBridge.Inbox.Store;

namespace AgentBridge.Inbox.Launch;

// Starts a keeper process for one launch request with its nonce; the keeper answers by registering (HeadlessLaunch.Register) over its pipe.
public interface IKeeperSpawner { Task SpawnAsync(Guid requestId, Guid nonce, CancellationToken ct); }

public enum LaunchStatus { Starting, Registered, Refused }
public sealed record LaunchReply(LaunchStatus Status, string? Refused = null);

// f2 launch once (§7.6) over the account store. INERT: nothing constructs it yet; the keeper process, its pipe and authentication, and
// activation (r-t) are later cuts. Narrowest readings, open:
// - the keeper identity passed to Register is already authenticated by the transport;
// - a failed first spawn leaves the row starting for the next reattach's sweep, which gives it up;
// - Reattach runs before this incarnation launches anything and snapshots the rows still starting; from RegistrationGrace later the sweep
//   gives up exactly those (keeper reconnect, MESSAGING and LANE-NATIVE, Dec 14): their spawn parameters are never persisted, so a row a host
//   restart left starting is never replaced, and the person launches again. A launch of this incarnation is never touched. A candidate
//   leaves the snapshot only once handled, so a failed sweep resumes on the next call.

public sealed class HeadlessLaunch(InboxStore store, IKeeperSpawner spawner, Func<DateTimeOffset> clock)
{
    public static readonly TimeSpan RegistrationGrace = TimeSpan.FromSeconds(10);
    readonly Lock gate = new();

    readonly Queue<(Guid Request, Guid Nonce)> candidates = [];
    DateTimeOffset? reattachedAt;
    bool sweeping;

    // Persists starting before the spawn; a known request ID never spawns again and answers its current status.
    public async Task<LaunchReply> LaunchAsync(Guid requestId, CancellationToken ct = default)
    {
        var nonce = Guid.NewGuid();
        var refused = store.BeginLaunch(requestId, nonce);
        if (refused is not (null or "known-request")) { return new(LaunchStatus.Refused, refused); }
        if (refused is null) { await Spawn(requestId, nonce, ct); }
        return Status(requestId);
    }

    // After an app update: a suspended row takes a fresh nonce and its keeper is spawned at it (InboxStore.Resume). False when the row is not
    // suspended or the spawn failed. holder (#8257 review): read inside the nonce update; its refusal is reported to refused and the row is
    // left suspended at its nonce.
    public async Task<bool> ResumeAsync(Guid requestId, Guid nonce, CancellationToken ct = default, Func<string?>? holder = null, Action<string>? refused = null)
    {
        if (holder is null) { return store.Resume(requestId, nonce) && await Spawn(requestId, nonce, ct); }
        return Claim(requestId, nonce, holder, refused) is null && await Spawn(requestId, nonce, ct);
    }

    // The two halves of ResumeAsync, for a caller that claims the row under its own lock (#8976) and spawns outside it. Claim: null once
    // the row took the nonce, else why not ("not-suspended", or the holder's refusal, also reported to refused).
    public string? Claim(Guid requestId, Guid nonce, Func<string?>? holder = null, Action<string>? refused = null)
    {
        if (holder is null) { return store.Resume(requestId, nonce) ? null : "not-suspended"; }
        string? held = null;
        var said = store.Resume(requestId, nonce, () => held = holder());
        if (said is not null && said == held) { refused?.Invoke(said); }
        return said;
    }
    public Task<bool> SpawnResumedAsync(Guid requestId, Guid nonce, CancellationToken ct = default) => Spawn(requestId, nonce, ct);

    // Headless resume of an ended headless session (ruling A): the new request is born suspended with the session as the source launch is given
    // up (InboxStore.Adopt with from, one transaction), and its keeper is spawned at the nonce. A replay of the same request while its row is
    // still suspended (the spawn failed or the host restarted before it registered) turns the nonce over and spawns again; a registered row
    // answers its status, a failed one resume-failed. Returns the nonce spawned at, for FailResume when the keeper exits without loading.
    public async Task<(LaunchReply Reply, Guid? Nonce)> ResumeEndedAsync(Guid requestId, string session, AdoptSource from, CancellationToken ct = default, Func<string?>? holder = null)
    {
        var nonce = Guid.NewGuid();
        var refused = store.Adopt(requestId, nonce, session, from, holder);
        if (refused == "known-request")
        {
            // #8257 review: a request id whose row names another session answers nothing of that row.
            if (store.Launch(requestId) is not { } row || row.Session != session) { return (new(LaunchStatus.Refused, "stale-source"), null); }
            if (!row.Suspended) { return (Status(requestId), null); }
            if (store.Resume(requestId, nonce, holder ?? (() => null)) is { } why) { return (new(LaunchStatus.Refused, why == "not-suspended" ? "stale-source" : why), null); }
        }
        else if (refused is not null) { return (new(LaunchStatus.Refused, refused), null); }
        await Spawn(requestId, nonce, ct);
        // Status reads a suspended row as Registered (an app update's launch did start); this row has not registered its new keeper yet.
        return (store.Launch(requestId) is { Suspended: true } ? new(LaunchStatus.Starting) : Status(requestId), nonce);
    }

    // The caller acks the keeper only on null: the identity is committed first, and a same nonce and identity retry is acked again.
    public string? Register(Guid requestId, Guid nonce, string keeper) => store.Register(requestId, nonce, keeper);

    // L3 (keeper.session, agreed with MESSAGING Dec 13 17:57): after ACP session/new the registered keeper of a request names its session, and
    // the session's input is inbox-owned from then on, persisted before anything is published or any prompt goes in. The caller acks only on
    // null; the same keeper naming the same session again (a retry after a lost ack, or a reattach after a host restart) is acked again.
    public string? CommitSession(Guid requestId, string keeper, string session) => store.NameSession(requestId, keeper, session);

    // The session this keeper named for the request (keeper.attention), else null.
    public string? SessionOf(Guid requestId, string keeper) => store.Launch(requestId) is { Keeper: { } named, Session: { } session } && named == keeper ? session : null;

    // Whether the session's input is still inbox-owned: not once it ended or moved back to the console (keeper.session's session-released).
    public bool Owns(string session) => store.OwnerOf(session) == InputOwner.Inbox;

    // Headless ask_user Q3 (keeper.question): whether this keeper is the one registered for the request, with this session named and still
    // inbox-owned, so only it says what its session asks.
    public bool Keeps(Guid requestId, string keeper, string session) =>
        store.Launch(requestId) is { Registered: true } row && row.Keeper == keeper && row.Session == session && store.OwnerOf(session) == InputOwner.Inbox;

    public LaunchReply Status(Guid requestId) => store.Launch(requestId) switch
    {
        null => new(LaunchStatus.Refused, "unknown-request"),
        { GivenUp: true } => new(LaunchStatus.Refused, "host-restarted"),
        // A suspended launch started and stays its session's (it is resumed); one whose resume failed is not served again.
        { Registered: true } or { Suspended: true } or { Loading: true } => new(LaunchStatus.Registered),
        { ResumeFailed: true } => new(LaunchStatus.Refused, LaunchRow.ResumeFailedCode),
        _ => new(LaunchStatus.Starting),
    };

    // Registered keepers are adopted as they are: their retries are acked from the row. Snapshots the unregistered ones and starts the grace clock.
    public void Reattach()
    {
        lock (gate)
        {
            if (reattachedAt is not null) { return; }
            reattachedAt = clock();
            foreach (var (request, row) in store.StartingLaunches()) { candidates.Enqueue((request, row.Nonce)); }
        }
    }

    // Rows snapshotted at Reattach not yet handled: a sweep before the grace (a wall clock set back) handles none.
    public bool Waiting { get { lock (gate) { return candidates.Count > 0; } } }

    // After the grace, each row still starting at Reattach is given up by compare-and-set (InboxStore.GiveUpStarting): it answers refused
    // "host-restarted" from then on, and a late original keeper is refused "given-up". Losing the compare-and-set means the row registered or
    // was given up meanwhile: leave it. Returns how many were given up.
    public Task<int> SweepAsync(CancellationToken ct = default)
    {
        lock (gate)
        {
            if (sweeping || reattachedAt is not { } started || clock() < started + RegistrationGrace) { return Task.FromResult(0); }
            sweeping = true;
        }
        var givenUp = 0;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                (Guid Request, Guid Nonce) c;
                lock (gate) { if (!candidates.TryPeek(out c)) { break; } }
                if (store.GiveUpStarting(c.Request, c.Nonce)) { givenUp++; }
                lock (gate) { candidates.Dequeue(); }
            }
        }
        finally { lock (gate) { sweeping = false; } }
        return Task.FromResult(givenUp);
    }

    async Task<bool> Spawn(Guid requestId, Guid nonce, CancellationToken ct)
    {
        try { await spawner.SpawnAsync(requestId, nonce, ct); return true; }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; } // the row stays starting; see the header
    }
}
