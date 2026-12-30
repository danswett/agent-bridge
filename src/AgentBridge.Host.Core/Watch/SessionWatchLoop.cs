using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Watch;

// The host's watch loop (docs/design/session-watch.md, "Placement" and "When the watch itself fails"). A pass reads the live sessions, asks
// SessionWatch what to notice, and sends ONE digest. A pass that throws is survived once per hour; a second failure inside the hour sends
// ONE "stopped" notice and ends the loop until the host restarts. LastPass is the heartbeat: it moves on every pass, quiet or held.
public sealed class SessionWatchLoop(Func<IReadOnlyList<Session>> snapshot, Func<bool> held, SessionWatch watch,
    Action<string, string, IReadOnlyList<WatchNotice>?> notify, Func<DateTimeOffset> now, Action<string> log,
    Func<DateTimeOffset, IReadOnlyList<WatchNotice>>? host = null)
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(60);
    static readonly TimeSpan Window = TimeSpan.FromHours(1);
    readonly List<DateTimeOffset> failures = [];

    // With no owners nobody owns anything, so R2 and R3 stay silent whatever the rules say (#6584 turns them on behind sessionWatch.ownerRules).
    // launched is independent of owners: agent-launched sessions never get R4, owner rules on or off (#10326).
    public static SessionWatchLoop Create(Func<IReadOnlyList<Session>> snapshot, Func<bool> held, WatchSettings settings,
        Action<string, string, IReadOnlyList<WatchNotice>?> notify, Func<DateTimeOffset> now, Action<string> log, WatchOwners? owners = null,
        Func<DateTimeOffset, IReadOnlyList<WatchNotice>>? host = null, Func<string, bool>? launched = null) =>
        owners is null
            ? new(snapshot, held, new SessionWatch(settings, _ => null, launched: launched), notify, now, log, host)
            : new(() => { var live = snapshot(); owners.Observe(live, held()); return live; }, held,
                new SessionWatch(settings, owners.OwnerOf, owners.Ended, launched), notify, now, log, host);

    public static Task Start(Func<IReadOnlyList<Session>> snapshot, Func<bool> held, WatchSettings settings,
        Action<string, string, IReadOnlyList<WatchNotice>?> notify, Action<string> log, CancellationToken ct,
        Func<DateTimeOffset>? now = null, Func<CancellationToken, Task>? wait = null, WatchOwners? owners = null,
        Func<DateTimeOffset, IReadOnlyList<WatchNotice>>? host = null, Func<string, bool>? launched = null) =>
        Create(snapshot, held, settings, notify, now ?? TimeProvider.System.GetUtcNow, log, owners, host, launched)
            .RunAsync(wait ?? (token => Task.Delay(Tick, token)), ct);

    public static Task? StartIfEnabled(bool enabled, bool pushAvailable, Func<IReadOnlyList<Session>> snapshot, Func<bool> held,
        WatchSettings settings, Action<string, string, IReadOnlyList<WatchNotice>?> notify, Action<string> log, CancellationToken ct,
        Func<DateTimeOffset>? now = null, Func<CancellationToken, Task>? wait = null, WatchOwners? owners = null,
        Func<DateTimeOffset, IReadOnlyList<WatchNotice>>? host = null, Func<string, bool>? launched = null) =>
        enabled && pushAvailable ? Start(snapshot, held, settings, notify, log, ct, now, wait, owners, host, launched) : null;

    long lastPassTicks;

    // Read from other threads (host health), so the ticks are written and read volatile. UTC; 0 means no pass yet.
    public DateTimeOffset? LastPass => Volatile.Read(ref lastPassTicks) is var t and not 0 ? new DateTimeOffset(t, TimeSpan.Zero) : null;

    public void Pass()
    {
        // R5 (#6579) in the same pass and the same digest; a throw here is a failed pass like any other.
        var at = now();
        var notices = host is null ? watch.Evaluate(snapshot(), at, held()) : [.. watch.Evaluate(snapshot(), at, held()), .. host(at)];
        if (WatchDigest.Compose(notices, WatchDigest.SessionLabel) is { } digest) { notify(digest.Title, digest.Body, notices); }
        Volatile.Write(ref lastPassTicks, now().UtcTicks);
    }

    public async Task RunAsync(Func<CancellationToken, Task> wait, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { Pass(); }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                var at = now();
                failures.RemoveAll(f => at - f > Window);
                failures.Add(at);
                log($"session watch: a pass failed ({e.GetType().Name})");
                if (failures.Count >= 2)
                {
                    try { notify("Session watch stopped", "The host stopped watching for stuck sessions. Restart the host to start it again.", null); }
                    catch (Exception n) when (n is not OperationCanceledException) { log($"session watch: the stopped notice failed ({n.GetType().Name})"); }
                    return;
                }
            }
            try { await wait(ct); }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { log($"session watch: waiting for the next pass failed ({e.GetType().Name})"); return; }
        }
    }
}
