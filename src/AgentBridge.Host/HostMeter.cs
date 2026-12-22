using System.Collections.Concurrent;
using System.Text.Json;

namespace AgentBridge.Host;

// B1 (#7696; efficiency design slice 3a, #2305): the host's in-process meter, read over the local pipe (host.meter) by
// `agent-bridge-host meter`. Counts only, never content:
//   * timers created and fired, per owner, through CountingTimeProvider wherever the composition passes it (an owner is the name the
//     composition gives, or else the callback's type name);
//   * calls by verb, on the local pipe and the relay (a name that is not an op's shape, or one past MaxVerbs distinct names, counts as
//     "other", so a caller cannot grow it);
//   * bytes allocated and GC collections by generation, read when asked.
// Unread, it costs an interlocked increment per timer created or fired and per call.
public sealed class HostMeter
{
    public const string Op = "host.meter";
    public const int Schema = 1;
    public const int MaxVerbs = 256;
    public const int MaxOwners = 256;
    public const string Other = "other";

    readonly ConcurrentDictionary<string, long> calls = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, TimerCounts> timers = new(StringComparer.Ordinal);
    readonly DateTimeOffset since;
    readonly long started;
    // A new name is admitted under this, so the bounds hold however many arrive at once; a known one is counted without it.
    readonly Lock admit = new();

    public CountingTimeProvider Time { get; }

    public HostMeter(TimeProvider? inner = null)
    {
        Time = new(inner ?? TimeProvider.System, this, null);
        since = Time.GetUtcNow();
        started = Time.GetTimestamp();
    }

    internal sealed class TimerCounts { public long Created; public long Fired; }

    public void Call(string op)
    {
        var verb = IsVerb(op) ? op : Other;
        if (!calls.ContainsKey(verb))
        {
            lock (admit)
            {
                if (!calls.ContainsKey(verb) && verb != Other && calls.Count(static c => c.Key != Other) >= MaxVerbs) { verb = Other; }
                calls.TryAdd(verb, 0);
            }
        }
        calls.AddOrUpdate(verb, 1, static (_, n) => n + 1);
    }

    internal TimerCounts Owner(string owner)
    {
        if (timers.TryGetValue(owner, out var known)) { return known; }
        lock (admit)
        {
            if (timers.TryGetValue(owner, out known)) { return known; }
            var name = owner != Other && timers.Count(static t => t.Key != Other) >= MaxOwners ? Other : owner;
            return timers.GetOrAdd(name, static _ => new());
        }
    }

    static bool IsVerb(string op) => op.Length is > 0 and <= 64
        && op.All(static c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or '-');

    // The handler with every call counted by its verb before it runs.
    public Func<TChannel, string, JsonElement, Task<object?>> Counted<TChannel>(Func<TChannel, string, JsonElement, Task<object?>> handler) =>
        (channel, op, data) => { Call(op); return handler(channel, op, data); };

    // Elapsed is on the monotonic clock, so a window between two snapshots holds however the wall clock is set meanwhile.
    public HostMeterSnapshot Snapshot() => new(Schema, since, Time.GetUtcNow(), Time.GetElapsedTime(started).TotalSeconds, GC.GetTotalAllocatedBytes(),
        [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)],
        [.. calls.OrderBy(static c => c.Key, StringComparer.Ordinal).Select(static c => new HostMeterCalls(c.Key, c.Value))],
        [.. timers.OrderBy(static t => t.Key, StringComparer.Ordinal)
            .Select(static t => new HostMeterTimers(t.Key, Interlocked.Read(ref t.Value.Created), Interlocked.Read(ref t.Value.Fired)))]);
}

// Elapsed is null from a schema-1 host older than it, which then measures no window.
public sealed record HostMeterSnapshot(int Schema, DateTimeOffset Since, DateTimeOffset At, double? Elapsed, long AllocatedBytes, int[] Collections,
    HostMeterCalls[] Calls, HostMeterTimers[] Timers);
public sealed record HostMeterCalls(string Verb, long Count);
public sealed record HostMeterTimers(string Owner, long Created, long Fired);

// The inner clock exactly (due times, periods and readings unchanged), with each timer counted when created and each time it fires.
public sealed class CountingTimeProvider : TimeProvider
{
    readonly TimeProvider inner;
    readonly HostMeter meter;
    readonly string? owner;

    internal CountingTimeProvider(TimeProvider inner, HostMeter meter, string? owner) => (this.inner, this.meter, this.owner) = (inner, meter, owner);

    // The same clock, its timers counted under this owner.
    public CountingTimeProvider For(string owner) => new(inner, meter, owner);

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
    public override long GetTimestamp() => inner.GetTimestamp();
    public override long TimestampFrequency => inner.TimestampFrequency;
    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var counts = meter.Owner(owner ?? OwnerOf(callback));
        Interlocked.Increment(ref counts.Created);
        return inner.CreateTimer(s => { Interlocked.Increment(ref counts.Fired); callback(s); }, state, dueTime, period);
    }

    // A lambda's compiler-made class names its outer type.
    static string OwnerOf(TimerCallback callback)
    {
        var type = callback.Method.DeclaringType;
        while (type is { DeclaringType: { } outer } && type.Name.StartsWith('<')) { type = outer; }
        return type?.Name is { Length: > 0 } name && !name.StartsWith('<') ? name : "unknown";
    }
}
