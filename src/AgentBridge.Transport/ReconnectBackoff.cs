namespace AgentBridge.Transport;

// How long a relay client waits before it tries again (#578). Full jitter: a uniform wait
// between 0 and min(30 s, 1 s * 2^attempt). Without it every host and app retried at the same
// 1, 2, 4... s marks after a deploy closed them all at once: a reconnect storm the relay
// brought on itself, which also tripped its per-IP connect limit for devices behind one NAT.
// A relay restarting (1012) gets the same schedule, so its first retry comes at once, within
// a second (owner, Dec 12: one replica and no drain, so clients come back quickly rather than
// spread out). The PWA keeps the same policy in pwa/js/backoff.js.
public sealed class ReconnectBackoff
{
    public static readonly TimeSpan Base = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan Cap = TimeSpan.FromSeconds(30);

    readonly Func<double> random;
    int attempt;

    // random: uniform in [0, 1); injectable so a test can pin the schedule.
    public ReconnectBackoff(Func<double>? random = null) => this.random = random ?? Random.Shared.NextDouble;

    // Retries since the last successful connection.
    public int Attempt => attempt;

    // Only after a successful connection, never after a failed try.
    public void Reset() => attempt = 0;

    // The wait before the next try, whatever closed the last connection.
    public TimeSpan Next()
    {
        var ceiling = Ceiling(attempt);
        if (attempt < int.MaxValue) { attempt++; }
        var r = random();
        // A source outside [0, 1) must not stretch the wait past its ceiling or make it negative.
        if (!(r >= 0) || r >= 1) { r = 0; }
        return TimeSpan.FromTicks((long)(ceiling.Ticks * r));
    }

    // min(cap, base * 2^attempt), without overflowing however many attempts there have been.
    public static TimeSpan Ceiling(int attempt) =>
        attempt >= 32 ? Cap : TimeSpan.FromTicks(Math.Min(Cap.Ticks, Base.Ticks << Math.Max(0, attempt)));
}