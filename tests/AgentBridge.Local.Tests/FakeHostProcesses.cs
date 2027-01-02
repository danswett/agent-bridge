using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

// A clock that moves only when it is told to. A timer fires on the thread that moves the clock, at exactly its time.
// Elapsed time (timestamps and timers) and the wall clock are apart, as on a machine: Step sets the wall clock alone.
sealed class FakeClock : TimeProvider
{
    sealed class Timer(FakeClock clock, TimerCallback callback, object? state) : ITimer
    {
        public TimeSpan? Due;
        public void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) { lock (clock.timers) { Due = dueTime < TimeSpan.Zero ? null : clock.now + dueTime; } return true; }
        public void Dispose() { lock (clock.timers) { clock.timers.Remove(this); } }
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }

    readonly List<Timer> timers = [];
    TimeSpan now, stepped;
    static readonly DateTimeOffset Origin = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() { lock (timers) { return Origin + now + stepped; } }
    public override long GetTimestamp() { lock (timers) { return now.Ticks; } }
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public void Advance(TimeSpan by) { lock (timers) { now += by; } }
    public void Step(TimeSpan by) { lock (timers) { stepped += by; } }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        lock (timers) { timers.Add(timer); }
        timer.Change(dueTime, period);
        return timer;
    }

    // Moves the clock to the earliest waiting timer and fires it; false when nothing waits on the clock.
    public bool FireNext()
    {
        Timer? next;
        lock (timers)
        {
            next = timers.Where(t => t.Due is not null).MinBy(t => t.Due);
            if (next is null) { return false; }
            if (next.Due > now) { now = next.Due.Value; }
            next.Due = null;
        }
        next.Fire();
        return true;
    }
}

// Where the switcher's host calls run in the tests: each on a thread of its own, which the switcher's thread waits for, so
// the call has returned before the switcher awaits it and the sequence goes on, inline, on its own thread. A call the test
// holds (Hold) stops being waited for: the switcher then awaits it as it would a call that never returns, and Pump moves
// the clock past it.
sealed class HostCalls
{
    [ThreadStatic] static ManualResetEventSlim? returned;
    int running;
    public bool Idle => Volatile.Read(ref running) == 0;
    // Called by a call the test keeps from returning: the clock goes on without it.
    public void Hold() => returned?.Set();

    public void Run(Action call)
    {
        Interlocked.Increment(ref running);
        using var done = new ManualResetEventSlim();
        new Thread(() => { returned = done; try { call(); } finally { if (!done.IsSet) { done.Set(); } } }) { IsBackground = true }.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(30)), "a host call neither returned nor was held");
        Interlocked.Decrement(ref running);
    }
}

// A machine for HostSwitcher: host processes, the record, and one clock for all of it. Nothing here waits on real
// time or a real process. Every effect is written to Journal with the fake time it happened at.
sealed class FakeHostProcesses : IHostProcesses
{
    public sealed class Running
    {
        public required HostSeen Seen;
        public required VersionRef Version;
        public required DateTimeOffset StartedAt;
        public DateTimeOffset? ExitsAt;
        public bool Ended;
        public bool CannotBeEnded { get; set; }
        public Lease? Lease;
    }

    // The power going off: every later call into the machine throws this out of the switcher.
    public sealed class Crashed : Exception;

    public static readonly Proof Serving = new(true, true, true, true, []);
    public readonly FakeClock Time = new();
    public readonly HostCalls Calls = new();
    public readonly DateTimeOffset Began;
    public readonly List<Running> Processes = [];
    public readonly List<string> Journal = [];
    public readonly List<string> Log = [];
    public readonly List<Lease> Leases = [];
    public InstallState Record;
    public bool RecordCannotBeWritten;
    // What the old host does with the ask. The default is the worst polite answer: yes, and then it stays.
    public Func<Running, CancellationToken, Task> OnAsk = (_, _) => Task.CompletedTask;
    // What a host of a version says of itself, by how long it has run; versions not listed serve at once.
    public readonly Dictionary<string, Func<TimeSpan, Task<Proof?>>> ProofOf = [];
    public readonly HashSet<string> CannotStart = [], ExitsAtStart = [], FailsVerification = [];
    // "<effect>:<n>", as in Journal: the machine dies just after the nth such effect.
    public string? CrashAfter;
    readonly Dictionary<string, int> done = [];
    bool crashed;
    int nextPid = 100;

    public FakeHostProcesses(InstallState record) { Record = record with { Generation = 1 }; Began = Time.GetUtcNow(); }

    public TimeSpan Elapsed => Time.GetElapsedTime(0);
    // Journal times are written and read in the invariant culture, so At parses them on a comma-decimal machine too.
    string Stamp => Elapsed.TotalSeconds.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
    public IEnumerable<Running> AliveNow => Processes.Where(p => !p.Ended && !(p.ExitsAt <= Time.GetUtcNow()));
    public IEnumerable<string> Effects => Journal.Select(line => line[(line.IndexOf(' ') + 1)..]);
    public TimeSpan At(string effect) => TimeSpan.FromSeconds(double.Parse(Journal.Single(line => line.EndsWith(' ' + effect)).Split(' ')[0],
        System.Globalization.CultureInfo.InvariantCulture));

    public HostSeen Run(string profile, VersionRef version)
    {
        var seen = new HostSeen(profile, nextPid++, Time.GetUtcNow().Ticks + nextPid, version.Version, version.Folder);
        Processes.Add(new() { Seen = seen, Version = version, StartedAt = Time.GetUtcNow() });
        return seen;
    }

    public bool Verifies(VersionRef version) => !FailsVerification.Contains(version.Version);

    public HostSwitcher Switcher() => new(this, Write, Time, Log.Add) { Calls = Calls.Run };

    public void PowerBackOn() { crashed = false; CrashAfter = null; }

    // Drives the sequence: the clock moves only when the sequence waits on it, straight to the time it waits for, so
    // every time in Journal is exact. A sequence that waits on anything no clock ends has no timer to fire, and is
    // caught here (after ten real seconds of nothing) instead of hanging the run.
    public T Pump<T>(Task<T> task)
    {
        var (idle, from) = (System.Diagnostics.Stopwatch.StartNew(), Elapsed);
        while (!task.IsCompleted)
        {
            // Checked before firing: a sequence that keeps scheduling retries always has a timer to fire.
            Assert.True(Elapsed - from < TimeSpan.FromMinutes(2), "the sequence is still waiting after two minutes of fake time");
            if (Calls.Idle && Time.FireNext()) { idle.Restart(); continue; }
            Assert.True(idle.Elapsed < TimeSpan.FromSeconds(10), "the sequence awaits something that no clock ends");
            Thread.Yield();
        }
        return task.GetAwaiter().GetResult();
    }

    public InstallState? Write(InstallState expected, InstallState next)
    {
        Guard();
        if (RecordCannotBeWritten || expected != Record) { return null; }
        Record = next with { Generation = Record.Generation + 1 };
        Did("write");
        return Record;
    }

    public Task AskHandOver(HostSeen host, CancellationToken ct)
    {
        // Not Guard: the switcher swallows whatever an ask throws, as it must. The next call dies instead.
        Did($"ask {host.Pid}", "ask");
        return OnAsk(Processes.Single(p => p.Seen == host), ct);
    }

    public bool Alive(int pid, long started)
    {
        Guard();
        return AliveNow.Any(p => p.Seen.Pid == pid && p.Seen.Started == started);
    }

    public bool End(int pid, long started)
    {
        Guard();
        var process = Processes.SingleOrDefault(p => p.Seen.Pid == pid && p.Seen.Started == started);
        if (process is { CannotBeEnded: true }) { Journal.Add($"{Stamp} end refused {pid}"); return false; }
        if (process is not null && AliveNow.Contains(process)) { process.Ended = true; process.Lease?.Dispose(); Did($"end {pid}", "end"); }
        return true;
    }

    public HostSeen? Start(string profile, VersionRef version, IDisposable pinned)
    {
        Guard();
        Assert.DoesNotContain(AliveNow, p => p.Seen.Profile == profile);   // two hosts of one profile never run
        var lease = Assert.IsType<Lease>(pinned);
        Assert.Equal((version, false), (lease.Version, lease.Released));
        if (CannotStart.Contains(version.Version)) { lease.Dispose(); Journal.Add($"{Stamp} start refused {version.Version}"); return null; }
        var seen = Run(profile, version);
        Processes[^1].Lease = lease;
        if (ExitsAtStart.Contains(version.Version)) { Processes[^1].ExitsAt = Time.GetUtcNow(); }
        Did($"start {version.Version}", "start");
        return seen;
    }

    // The payload check and hold (SupervisorHosts reads every file of the folder here); Leases are all it handed out.
    public IDisposable? Pin(VersionRef version)
    {
        Guard();
        if (FailsVerification.Contains(version.Version)) { Journal.Add($"{Stamp} pin refused {version.Version}"); return null; }
        Did($"pin {version.Version}", "pin");
        Leases.Add(new(version));
        return Leases[^1];
    }

    public sealed class Lease(VersionRef version) : IDisposable
    {
        public VersionRef Version => version;
        public bool Released { get; private set; }
        public void Dispose() => Released = true;
    }

    public async Task<Proof?> ReadProof(HostSeen host, CancellationToken ct)
    {
        Guard();
        var process = Processes.Single(p => p.Seen == host);
        var proof = ProofOf.TryGetValue(process.Version.Version, out var says) ? await says(Time.GetUtcNow() - process.StartedAt) : Serving;
        if (proof is { Serving: true }) { Did($"proof {process.Version.Version}", "proof"); }
        return proof;
    }

    void Guard() { if (crashed) { throw new Crashed(); } }

    void Did(string effect, string? kind = null)
    {
        kind ??= effect;
        done[kind] = done.GetValueOrDefault(kind) + 1;
        Journal.Add($"{Stamp} {effect}");
        if (CrashAfter == $"{kind}:{done[kind]}") { crashed = true; }
    }

    // What an observer would hand the planner right now: the record, every folder verifying, the hosts that run.
    public Observed Seen(string profile, VersionRef? offered, params VersionRef[] folders) => new(StateRead.Ok, Record, null,
        [.. folders.Select(f => new FolderSeen(f, Verifies(f)))], [profile], [.. AliveNow.Select(p => p.Seen)], offered, Time.GetUtcNow());
}
