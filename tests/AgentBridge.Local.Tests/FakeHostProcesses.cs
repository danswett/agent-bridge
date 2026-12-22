using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

// A clock that moves only when it is told to. A timer fires on the thread that moves the clock, at exactly its time.
// Two clocks, as a machine has: the one that only goes forward (GetTimestamp, and what timers run on) and the wall
// clock, which SetWall puts forward or back without a timer noticing.
sealed class FakeClock : TimeProvider
{
    sealed class Timer(FakeClock clock, TimerCallback callback, object? state) : ITimer
    {
        public TimeSpan? Due;
        public void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) { lock (clock.timers) { Due = dueTime < TimeSpan.Zero ? null : clock.elapsed + dueTime; } return true; }
        public void Dispose() { lock (clock.timers) { clock.timers.Remove(this); } }
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }

    static readonly DateTimeOffset Began = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    readonly List<Timer> timers = [];
    TimeSpan elapsed, wall;

    public TimeSpan Elapsed { get { lock (timers) { return elapsed; } } }
    public override DateTimeOffset GetUtcNow() { lock (timers) { return Began + elapsed + wall; } }
    public override long GetTimestamp() => Elapsed.Ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public void Advance(TimeSpan by) { lock (timers) { elapsed += by; } }
    public void SetWall(TimeSpan by) { lock (timers) { wall += by; } }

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
            if (next.Due > elapsed) { elapsed = next.Due.Value; }
            next.Due = null;
        }
        next.Fire();
        return true;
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
    }

    // The power going off: every later call into the machine throws this out of the switcher.
    public sealed class Crashed : Exception;

    public static readonly Proof Serving = new(true, true, true, true, []);
    public readonly FakeClock Time = new();
    public readonly DateTimeOffset Began;
    public readonly List<Running> Processes = [];
    public readonly List<string> Journal = [];
    public readonly List<string> Log = [];
    public InstallState Record;
    public bool RecordCannotBeWritten;
    // What the old host does with the ask. The default is the worst polite answer: yes, and then it stays.
    public Func<Running, CancellationToken, Task> OnAsk = (_, _) => Task.CompletedTask;
    // What a host of a version says of itself, by how long it has run; versions not listed serve at once.
    public readonly Dictionary<string, Func<TimeSpan, Task<Proof?>>> ProofOf = [];
    public readonly HashSet<string> CannotStart = [], ExitsAtStart = [];
    // "<effect>:<n>", as in Journal: the machine dies just after the nth such effect.
    public string? CrashAfter;
    readonly Dictionary<string, int> done = [];
    bool crashed;
    int nextPid = 100;

    public FakeHostProcesses(InstallState record) { Record = record with { Generation = 1 }; Began = Time.GetUtcNow(); }

    public TimeSpan Elapsed => Time.Elapsed;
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

    // Calls run in place by default. With Blocks set each call runs on a pool thread, as in the product, and the
    // sequence gets control back when the call returns or when it blocks, whichever comes first: every time in Journal
    // stays exact.
    public HostSwitcher Switcher() => new(this, Write, Time, Log.Add)
        { MovePointer = PointerFollows ? MovePointer : null, Run = Blocks is null && Slow is null ? work => work() : OnPool };
    // The halt list the observer reads; Seen hands it to the planner, and the tests to RunAsync.
    public List<Halt> Halts = [];

    // active-slot.json, for the tests that give the switcher its writer.
    public bool PointerFollows, PointerCannotMove;
    public VersionRef? Pointer, PointerPrevious;

    bool MovePointer(VersionRef to, VersionRef? previous)
    {
        Guard();
        if (PointerCannotMove) { return false; }
        (Pointer, PointerPrevious) = (to, previous);
        Did("pointer");
        return true;
    }

    // The call ("ask", "end", "start", "start <version>", "alive", "alive <version>" or "proof") that blocks before it returns, until the test is over; and one that
    // takes a second, on the pool, as a real one does.
    public string? Blocks, Slow;
    public int WritesAllowed = int.MaxValue;
    readonly ManualResetEventSlim over = new();
    [ThreadStatic] static ManualResetEventSlim? blocked;
    [ThreadStatic] static bool woken;
    int inFlight;

    void OnPool(Action work)
    {
        var entered = new ManualResetEventSlim();
        var call = Task.Run(() =>
        {
            blocked = entered;
            try { work(); }
            finally
            {
                blocked = null;
                if (woken) { woken = false; Interlocked.Decrement(ref inFlight); }
            }
        });
        WaitHandle.WaitAny([((IAsyncResult)call).AsyncWaitHandle, entered.WaitHandle]);
    }

    void Block(string call)
    {
        if (Slow == call && blocked is { } entered)
        {
            // Back to the sequence at once, with the call's own second already on the clock. The timer marks the call
            // in flight on the thread that moves the clock, so no later timer fires before the call has returned.
            var woke = new ManualResetEventSlim();
            using var second = Time.CreateTimer(_ => { Interlocked.Increment(ref inFlight); woke.Set(); }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            entered.Set();
            woke.Wait();
            woken = true;
            return;
        }
        if (Blocks != call) { return; }
        lock (Journal) { Journal.Add($"{Elapsed.TotalSeconds:0.000} {call} blocks"); }
        Wait();
    }

    // What a blocked call or callback does: nothing, until the test is over. One left on the sequence's own thread
    // (a sequence that did not run it off itself) is marked and then fails, so a caller that swallows the failure
    // (the ask, never awaited) is still caught.
    public bool HeldTheSequence { get; private set; }

    public void Wait()
    {
        blocked?.Set();
        if (blocked is null) { HeldTheSequence = true; }
        if (!over.Wait(TimeSpan.FromSeconds(blocked is null ? 5 : 60))) { throw new TimeoutException("a blocked call held the sequence"); }
    }

    public void Over() => over.Set();

    public void PowerBackOn() { crashed = false; CrashAfter = null; }

    // Drives the sequence: the clock moves only when the sequence waits on it, straight to the time it waits for, so
    // every time in Journal is exact. A sequence that waits on anything no clock ends has no timer to fire, and is
    // caught here (after ten real seconds of nothing) instead of hanging the run.
    public T Pump<T>(Task<T> task)
    {
        var (idle, from) = (System.Diagnostics.Stopwatch.StartNew(), Elapsed);
        // With the test runner's context on this thread, what a fired timer continues is queued to the pool, and a
        // second timer waiting beside it (a bound beside a poll) could then fire before the sequence had moved on.
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            while (!task.IsCompleted)
            {
                if (Volatile.Read(ref inFlight) > 0) { Thread.Yield(); continue; }
                if (Time.FireNext()) { idle.Restart(); continue; }
                Assert.True(idle.Elapsed < TimeSpan.FromSeconds(10), "the sequence awaits something that no clock ends");
                Assert.True(Elapsed - from < TimeSpan.FromMinutes(2), "the sequence is still waiting after two minutes of fake time");
                Thread.Yield();
            }
        }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
        return task.GetAwaiter().GetResult();
    }

    public InstallState? Write(InstallState expected, InstallState next)
    {
        Guard();
        if (RecordCannotBeWritten || expected != Record || WritesAllowed-- <= 0) { return null; }
        Record = next with { Generation = Record.Generation + 1 };
        Did("write");
        return Record;
    }

    public Task AskHandOver(HostSeen host, CancellationToken ct)
    {
        Block("ask");
        // Not Guard: the switcher swallows whatever an ask throws, as it must. The next call dies instead.
        Did($"ask {host.Pid}", "ask");
        return OnAsk(Processes.Single(p => p.Seen == host), ct);
    }

    public bool Alive(int pid, long started)
    {
        Guard();
        // "alive 0.1.4" blocks the check on that version's host only.
        var version = Processes.FirstOrDefault(p => p.Seen.Pid == pid && p.Seen.Started == started)?.Version.Version;
        Block(Blocks == $"alive {version}" ? Blocks : "alive");
        return AliveNow.Any(p => p.Seen.Pid == pid && p.Seen.Started == started);
    }

    public bool End(int pid, long started)
    {
        Guard();
        Block("end");
        var process = Processes.SingleOrDefault(p => p.Seen.Pid == pid && p.Seen.Started == started);
        if (process is { CannotBeEnded: true }) { Journal.Add($"{Elapsed.TotalSeconds:0.000} end refused {pid}"); return false; }
        if (process is not null && AliveNow.Contains(process)) { process.Ended = true; Did($"end {pid}", "end"); }
        return true;
    }

    public HostSeen? Start(string profile, VersionRef version)
    {
        Guard();
        Block(Blocks == $"start {version.Version}" ? Blocks : "start");   // "start 0.1.4" blocks that version's start only
        Assert.DoesNotContain(AliveNow, p => p.Seen.Profile == profile);   // two hosts of one profile never run
        if (CannotStart.Contains(version.Version)) { Journal.Add($"{Elapsed.TotalSeconds:0.000} start refused {version.Version}"); return null; }
        var seen = Run(profile, version);
        if (ExitsAtStart.Contains(version.Version)) { Processes[^1].ExitsAt = Time.GetUtcNow(); }
        Did($"start {version.Version}", "start");
        return seen;
    }

    // Handed each proof read's token, as a host's own read would register on it.
    public Action<CancellationToken>? OnRead;

    public async Task<Proof?> ReadProof(HostSeen host, CancellationToken ct)
    {
        Block("proof");
        OnRead?.Invoke(ct);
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
        lock (Journal) { Journal.Add($"{Elapsed.TotalSeconds:0.000} {effect}"); }
        if (CrashAfter == $"{kind}:{done[kind]}") { crashed = true; }
        if (CancelAfter == $"{kind}:{done[kind]}") { Cancelled.Cancel(); }
    }

    // "<effect>:<n>", as CrashAfter: the switch's caller cancels just after the nth such effect.
    public string? CancelAfter;
    public readonly CancellationTokenSource Cancelled = new();

    // What an observer would hand the planner right now: the record, every folder verifying, the hosts that run.
    public Observed Seen(string profile, VersionRef? offered, params VersionRef[] folders) => new(StateRead.Ok, Record, null,
        [.. folders.Select(f => new FolderSeen(f, true))], [profile], [.. AliveNow.Select(p => p.Seen)], offered, Time.GetUtcNow(),
        Pointer is null ? null : new(Pointer, PointerPrevious), PointerFollows, Halts);
}
