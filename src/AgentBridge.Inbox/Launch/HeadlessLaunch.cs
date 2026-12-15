using AgentBridge.Inbox.Store;

namespace AgentBridge.Inbox.Launch;

// Starts a keeper process for one launch request with its nonce; the keeper answers by registering (HeadlessLaunch.Register) over its pipe.
public interface IKeeperSpawner { Task SpawnAsync(Guid requestId, Guid nonce, CancellationToken ct); }

public enum LaunchStatus { Starting, Registered, Refused }
public sealed record LaunchReply(LaunchStatus Status, string? Refused = null);

// f2 launch once (§7.6) over the account store. INERT: nothing constructs it yet; the keeper process, its pipe and authentication, and
// activation (r-t) are later cuts. Narrowest readings, open:
// - the keeper identity passed to Register is already authenticated by the transport;
// - a failed first spawn leaves the row starting for the next reattach's sweep; a failed replacement spawn keeps its candidate for the next
//   sweep call, same nonce: should the failed spawn have started a keeper after all, the identity compare-and-set admits only one of them;
// - Reattach runs before this incarnation launches anything and snapshots the rows still starting, each with its replacement nonce; from
//   RegistrationGrace later the sweep works through that snapshot only, so neither a replacement still starting (the §7 budget allows it
//   15 s) nor a launch of this incarnation is replaced. A candidate leaves it only once handled, so a failed sweep resumes on the next call.

public sealed class HeadlessLaunch(InboxStore store, IKeeperSpawner spawner, Func<DateTimeOffset> clock)
{
    public static readonly TimeSpan RegistrationGrace = TimeSpan.FromSeconds(10);
    readonly Lock gate = new();

    readonly Queue<(Guid Request, Guid Old, Guid Fresh)> candidates = [];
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

    public LaunchReply Status(Guid requestId) => store.Launch(requestId) switch
    {
        null => new(LaunchStatus.Refused, "unknown-request"),
        { Registered: true } => new(LaunchStatus.Registered),
        _ => new(LaunchStatus.Starting),
    };

    // Registered keepers are adopted as they are: their retries are acked from the row. Snapshots the unregistered ones and starts the grace clock.
    public void Reattach()
    {
        lock (gate)
        {
            if (reattachedAt is not null) { return; }
            reattachedAt = clock();
            foreach (var (request, row) in store.StartingLaunches()) { candidates.Enqueue((request, row.Nonce, Guid.NewGuid())); }
        }
    }

    // After the grace, each row still starting at Reattach gets its fresh nonce by compare-and-set and one replacement under the same
    // request ID. Losing the compare-and-set means the original registered: adopt it. A late original then fails the nonce check. A row
    // already at the fresh nonce and unregistered is this sweep's own commit whose spawn was lost to a failure: spawn it now.
    public async Task<int> SweepAsync(CancellationToken ct = default)
    {
        lock (gate)
        {
            if (sweeping || reattachedAt is not { } started || clock() < started + RegistrationGrace) { return 0; }
            sweeping = true;
        }
        var spawned = 0;
        try
        {
            while (true)
            {
                (Guid Request, Guid Old, Guid Fresh) c;
                lock (gate) { if (!candidates.TryPeek(out c)) { break; } }
                if (store.ReplaceNonce(c.Request, c.Old, c.Fresh) || store.Launch(c.Request) is { Registered: false } row && row.Nonce == c.Fresh)
                {
                    if (!await Spawn(c.Request, c.Fresh, ct)) { break; }
                    spawned++;
                }
                lock (gate) { candidates.Dequeue(); }
            }
        }
        finally { lock (gate) { sweeping = false; } }
        return spawned;
    }

    async Task<bool> Spawn(Guid requestId, Guid nonce, CancellationToken ct)
    {
        try { await spawner.SpawnAsync(requestId, nonce, ct); return true; }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; } // the row stays starting; see the header
    }
}
