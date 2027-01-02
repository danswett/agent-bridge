using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

// #8398: the host's own record of every stop and start: every call notes a time and returns, the rest is behind it.
public sealed class HostSwitchTests : IDisposable
{
    static readonly string Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
    readonly string root = Directory.CreateTempSubdirectory("host-switch-").FullName;
    readonly FakeClock clock = new();
    readonly List<string> logged = [];
    readonly TaskCompletionSource window = new();
    static readonly TimeSpan Prompt = TimeSpan.FromSeconds(20);

    public void Dispose() => Directory.Delete(root, recursive: true);

    string Path_ => InstallStateFile.ProfilePath(root, "host-switch", "default", ".host")!;
    void After(double seconds) => clock.Advance(TimeSpan.FromSeconds(seconds));

    // Read behind the caller, like every write and every log line: waited for here so each test starts from a known record.
    // A host on the file leaves with a long ExitWait, so a loaded machine never drops the departure the next host reads;
    // one on a stub store keeps the product's 250 ms, which Leaving_waits_a_quarter_second... pins.
    HostSwitch Host(string run, string version = "0.1.2", ISwitchStore? store = null, Action<string>? log = null, TimeSpan? exitWait = null)
    {
        HostSwitch Make(TimeSpan? wait) => wait is { } w
            ? new(store ?? new SwitchFile(Path_), version, log ?? logged.Add, "slot", clock.GetUtcNow(), clock, (_, _) => window.Task, run) { ExitWait = w }
            : new(store!, version, log ?? logged.Add, "slot", clock.GetUtcNow(), clock, (_, _) => window.Task, run);
        var host = Make(exitWait ?? (store is null ? Prompt : null));
        if (store is null && log is null) { host.Flushed.Wait(Prompt); }
        return host;
    }

    // What the host that left wrote: asked for an update by the app with two keepers and five sessions, then gone.
    void Left(double exitedAfter = 0.5)
    {
        var at = (double s) => new SwitchMark(clock.GetUtcNow().AddSeconds(s), "old", (long)((clock.GetElapsedTime(0).TotalSeconds + s) * 1000));
        Assert.True(SwitchRecord.Write(Path_, new SwitchEntry { Cause = "update", By = "app", From = "0.1.1", KeepersBefore = 2, SessionsBefore = 5 }
            .With(SwitchRecord.Asked, at(-0.2)).With(SwitchRecord.Closed, at(0)).With(SwitchRecord.Exited, at(exitedAfter))));
        After(exitedAfter);
    }

    [Fact]
    public async Task The_next_host_completes_the_departure_it_finds_in_one_fixed_line_once_its_keepers_are_back()
    {
        Left();
        After(1.9);
        var back = Host("new");
        var told = 0;
        back.Changed = () => told++;
        After(2.1);
        back.Mark(SwitchRecord.Pipe);
        After(2.6);
        back.Mark(SwitchRecord.Stores, 5);
        After(3.0);
        back.Mark(SwitchRecord.Relay);
        back.Mark(SwitchRecord.Pipe);   // only the first time counts: a relay reconnect, say, moves nothing
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        back.Keeper(first);
        back.Keeper(first);
        await back.Flushed;
        Assert.False(back.Done);
        After(1.1);
        back.Keeper(second);
        await back.Flushed;

        Assert.Equal((true, 3), (back.Done, told));   // told behind the write: back, relay, final
        var line = $"switch: host away 6.6 s, slow (over 5 s) (hand-over 0.7 of 3: ask->stop 0.2, stop->exit 0.5; exit->start 1.9, start->pipe 2.1, pipe->stores 2.6, start->proof ? of 20; "
            + $"relay +3.0; keepers 2/2 by +4.1; sessions 5/5) 0.1.1 -> 0.1.2 cause=update by=app layout=slot arch={Arch}";
        Assert.Equal(line, Assert.Single(logged, l => l.StartsWith("switch: host away", StringComparison.Ordinal)));
        Assert.Equal(line, SwitchRecord.Summarize(SwitchRecord.Read(Path_)!).Line);
        Assert.Equal(line, SwitchRecord.Summarize(Assert.Single(SwitchRecord.History(Path_))).Line);
        Assert.Equal(["started", "pipe", "stores", "relay", "keeper1"], logged.Where(l => l.StartsWith("switch: phase ", StringComparison.Ordinal)).Select(l => l.Split(' ')[2]));
    }

    // #9222 item 5: stores open and the relay up, with no keepers to wait for, is still not back without the pipe.
    [Fact]
    public async Task A_host_whose_stores_open_first_is_back_only_once_its_pipe_listens_and_the_pipe_is_then_measured()
    {
        Left();
        Assert.True(SwitchRecord.Write(Path_, SwitchRecord.Read(Path_)! with { KeepersBefore = 0 }));
        var back = Host("new");
        After(1);
        back.Mark(SwitchRecord.Stores, 5);
        back.Mark(SwitchRecord.Relay);
        await back.Flushed;
        Assert.False(back.Done);
        Assert.Null(back.View);

        After(2);
        back.Mark(SwitchRecord.Pipe);
        await back.Flushed;
        Assert.True(back.Done);
        Assert.Equal(TimeSpan.FromSeconds(3), SwitchRecord.Summarize(back.View!.Entry).Away);
    }

    // A store whose read is held until the test lets it go, then answers as the file does.
    sealed class Slow(string path) : ISwitchStore
    {
        public readonly ManualResetEventSlim Release = new();
        public SwitchEntry? Read() { Release.Wait(Prompt); return SwitchRecord.Read(path); }
        public bool Write(SwitchEntry entry) => SwitchRecord.Write(path, entry);
        public bool Append(SwitchEntry entry) => SwitchRecord.Append(path, entry);
    }

    // #9222 item 2: the departure read after the host is back changes what the status shows, so whoever shows it is told.
    [Fact]
    public async Task A_departure_read_after_the_host_is_back_is_told_to_whoever_shows_the_status()
    {
        Left();
        var slow = new Slow(Path_);
        var back = Host("new", store: slow);
        var seen = new List<string>();
        back.Changed = () => { lock (seen) { seen.Add(back.View!.Entry.Cause); } };
        back.Mark(SwitchRecord.Pipe);
        back.Mark(SwitchRecord.Stores, 5);
        while (true) { lock (seen) { if (seen.Count > 0) { break; } } await Task.Delay(5); }

        slow.Release.Set();
        await back.Flushed.WaitAsync(Prompt);

        Assert.Equal(["unknown", "update"], seen);
    }

    [Fact]
    public async Task Keepers_that_do_not_all_come_back_are_counted_when_the_minute_ends()
    {
        Left();
        var back = Host("new");
        var final = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        back.Changed = () => { if (back.Done) { final.TrySetResult(); } };
        back.Mark(SwitchRecord.Pipe);
        back.Mark(SwitchRecord.Stores, 5);
        back.Keeper(Guid.NewGuid());
        await back.Flushed;
        Assert.False(back.Done);

        window.SetResult();   // the minute ends; the line is waited for by its notice, never by polling (#9222 item 6)
        await final.Task.WaitAsync(Prompt);
        await back.Flushed;

        Assert.Contains(logged, l => l.StartsWith("switch: host away 0.0 s (", StringComparison.Ordinal) && l.Contains("keepers 1/2 by +0.0;"));
    }

    // A store that never answers: every read, write and append waits until the test ends.
    sealed class Stuck : ISwitchStore, IDisposable
    {
        readonly ManualResetEventSlim release = new();
        public int Waiting;
        // Set as the first call enters the store: the record's queue has reached it.
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        T Wait<T>(T value) { Interlocked.Increment(ref Waiting); Entered.TrySetResult(); release.Wait(); return value; }
        public SwitchEntry? Read() => Wait<SwitchEntry?>(null);
        public bool Write(SwitchEntry entry) => Wait(true);
        public bool Append(SwitchEntry entry) => Wait(true);
        public void Dispose() => release.Set();
    }

    [Fact]
    public async Task A_store_that_never_answers_delays_no_mark_and_no_log_line_and_one_that_fails_is_said_once()
    {
        var said = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using (var stuck = new Stuck())
        {
            var host = await Task.Run(() =>
            {
                var h = Host("new", store: stuck, log: said.Enqueue);
                h.Mark(SwitchRecord.Pipe);
                h.Mark(SwitchRecord.Stores, 2);
                h.Mark(SwitchRecord.Relay);
                return h;
            }).WaitAsync(Prompt);
            Assert.True(host.View is { Entry.Sessions: 2 });
            using var patience = new CancellationTokenSource(Prompt);
            while (!said.Any(l => l.StartsWith("switch: phase relay", StringComparison.Ordinal)) || Volatile.Read(ref stuck.Waiting) == 0) { await Task.Delay(5, patience.Token); }
            Assert.Equal(1, Volatile.Read(ref stuck.Waiting));   // the record's queue is one call deep, still at the read
        }

        Directory.Delete(root);   // nowhere to write: the measurement is lost, said once, and nothing else changes
        var lost = Host("lost");
        lost.Mark(SwitchRecord.Pipe);
        lost.Mark(SwitchRecord.Stores, 3);
        await lost.Flushed;
        Directory.CreateDirectory(root);
        Assert.Single(logged, l => l.StartsWith("switch: not measured: the record could not be written", StringComparison.Ordinal));
        Assert.NotNull(lost.View);
    }

    // A host that served, was asked to leave for an update with two keepers and five sessions, and left.
    async Task LeftAsync(string cause = "update")
    {
        var old = Host("old", "0.1.1");
        old.Mark(SwitchRecord.Pipe);
        old.Mark(SwitchRecord.Stores, 5);
        After(30);
        old.Counts = () => (2, 5);
        old.Asked(cause, "app");
        After(0.2);
        old.Held();
        old.Counts = () => (0, 5);   // suspended behind the fence: what there was is what was read as it was taken
        After(0.3);
        old.Closed();
        After(0.5);
        old.Exited();
        await old.Flushed;
        logged.Clear();
    }

    [Fact]
    public async Task A_host_that_leaves_writes_the_departure_the_next_one_completes()
    {
        await LeftAsync();
        After(1.9);
        var back = Host("new");
        back.Mark(SwitchRecord.Pipe);
        back.Mark(SwitchRecord.Stores, 5);
        await back.Flushed;

        var entry = back.View!.Entry;
        Assert.Equal(("update", "app", "0.1.1", 2, 5), (entry.Cause, entry.By, entry.From, entry.KeepersBefore, entry.SessionsBefore));
        Assert.Equal(TimeSpan.FromSeconds(1.9), SwitchRecord.Summarize(entry).Away);
        Assert.StartsWith("switch: host away 1.9 s (hand-over 1.0 of 3: ask->stop 0.2, stop->exit 0.8;", SwitchRecord.Summarize(entry).Line);

        // That host killed with no departure: the switch it came back from is over, and the next start measures nothing.
        var again = Host("after-a-kill");
        again.Mark(SwitchRecord.Pipe);
        again.Mark(SwitchRecord.Stores, 5);
        await again.Flushed;
        Assert.Equal(("unknown", null), (again.View!.Entry.Cause, SwitchRecord.Summarize(again.View.Entry).Away));
    }

    [Fact]
    public async Task A_host_that_never_served_leaves_the_departure_it_found_and_the_next_one_measures_from_the_first_stop()
    {
        await LeftAsync("restart");
        After(2);
        var never = Host("stopped-while-starting");
        never.Mark(SwitchRecord.Pipe);
        never.Mark(SwitchRecord.Relay);
        After(1);
        never.Exited();
        await never.Flushed;
        After(3);
        var back = Host("new");
        back.Mark(SwitchRecord.Pipe);
        back.Mark(SwitchRecord.Stores, 5);
        await back.Flushed;

        Assert.Equal(TimeSpan.FromSeconds(6), SwitchRecord.Summarize(back.View!.Entry).Away);
        Assert.Equal(("restart", "app", "0.1.1"), (back.View.Entry.Cause, back.View.Entry.By, back.View.Entry.From));
        Assert.DoesNotContain(logged, l => l.Contains("not measured", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_ask_while_a_stop_holds_its_fence_is_not_its_cause_and_a_fence_given_back_takes_its_ask_with_it()
    {
        var old = Host("old", "0.1.1");
        old.Mark(SwitchRecord.Pipe);
        old.Mark(SwitchRecord.Stores, 1);
        old.Asked("update", "home-assistant");   // an update's stop given back (the keepers were in a turn)
        old.Held();
        old.Released();
        After(1);
        old.Closed();
        await old.Flushed;
        Assert.Equal(("unknown", null), (SwitchRecord.Read(Path_)!.Cause, SwitchRecord.Read(Path_)!.By));

        var held = Host("held", "0.1.2");
        held.Mark(SwitchRecord.Pipe);
        held.Mark(SwitchRecord.Stores, 1);
        held.Asked("update", "app");
        held.Held();
        After(1);
        held.Asked("restart", "app-unasked");   // a restart, waiting behind the fence
        After(1);
        held.Closed();
        await held.Flushed;
        var left = SwitchRecord.Read(Path_)!;
        Assert.Equal(("update", "app", TimeSpan.Zero), (left.Cause, left.By, SwitchRecord.Between(left, SwitchRecord.Asked, SwitchRecord.Closed)));
    }

    // #9293 item 1: the age of an ask is on the monotonic clock. The wall clock set forward an hour does not make a
    // second-old ask stale, and one set back does not keep a 16-minute-old ask fresh.
    [Theory]
    [InlineData(1, 1.0, "update")]
    [InlineData(-1, 16 * 60, "unknown")]
    public async Task The_age_of_an_ask_is_timed_on_the_monotonic_clock_never_the_wall_clock(int hours, double later, string cause)
    {
        var host = Host("old", "0.1.1");
        host.Mark(SwitchRecord.Pipe);
        host.Mark(SwitchRecord.Stores, 1);
        host.Asked("update", "app");
        clock.Step(TimeSpan.FromHours(hours));
        After(later);
        host.Closed();
        await host.Flushed;
        Assert.Equal(cause, SwitchRecord.Read(Path_)!.Cause);
    }

    [Fact]
    public async Task Leaving_waits_a_quarter_second_at_most_for_a_store_that_never_answers_and_writes_nothing_after()
    {
        using var stuck = new Stuck();
        var host = await Task.Run(() =>
        {
            var h = Host("new", store: stuck, log: _ => { });
            h.Mark(SwitchRecord.Pipe);
            h.Mark(SwitchRecord.Stores, 2);
            h.Asked("update", "app");
            h.Held();
            h.Closed();
            return h;
        }).WaitAsync(Prompt);
        // The read is under way before the host leaves: otherwise it could start after Exited and never enter (#10804 review).
        using var patience = new CancellationTokenSource(Prompt);
        await stuck.Entered.Task.WaitAsync(patience.Token);

        var leaving = System.Diagnostics.Stopwatch.StartNew();
        await Task.Run(host.Exited).WaitAsync(Prompt);
        Assert.InRange(leaving.Elapsed, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(10));
        // The profile is the next host's: the writes queued behind the stuck read are not made over its record.
        stuck.Dispose();
        await host.Flushed.WaitAsync(Prompt);
        Assert.Equal(1, Volatile.Read(ref stuck.Waiting));
    }

    [Fact]
    public async Task A_log_that_never_returns_and_a_count_that_never_comes_hold_up_no_mark_and_no_read_of_the_view()
    {
        using var never = new ManualResetEventSlim();
        var host = await Task.Run(() =>
        {
            var h = Host("new", log: _ => never.Wait(Prompt));
            h.Mark(SwitchRecord.Pipe);
            h.Mark(SwitchRecord.Stores, 2);
            return h;
        }).WaitAsync(TimeSpan.FromSeconds(5));
        var counting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Counts = () => { counting.SetResult(); never.Wait(Prompt); return (1, 2); };
        var held = Task.Run(host.Held);
        try
        {
            await counting.Task.WaitAsync(Prompt);
            Assert.Equal((2, false), await Task.Run(() => (host.View!.Entry.Sessions, host.Done)).WaitAsync(Prompt));
            Assert.False(held.IsCompleted);
        }
        finally { never.Set(); await held.WaitAsync(Prompt); await host.Flushed; }
    }

    // The launcher's sight of the host's end, as LauncherExits writes it: the mark taken now, the file written behind.
    void Ended(int code, bool crash) => Assert.True(SwitchRecord.WriteExit(Path_, new(SwitchRecord.Now(clock, "launcher"), code, crash)));

    [Fact]
    public async Task A_crash_the_launcher_saw_is_a_departure_of_its_own_and_any_other_end_of_a_host_that_served_is_not()
    {
        var served = Host("served", "0.1.1");
        served.Mark(SwitchRecord.Pipe);
        served.Mark(SwitchRecord.Stores, 5);
        await served.Flushed;
        var running = File.ReadAllText(Path_);
        After(60);
        Ended(3, crash: false);   // a second host that found the profile taken, say
        Assert.Equal(running, File.ReadAllText(Path_));   // the launcher never writes the host's record
        var quiet = Host("after-a-code-3");
        quiet.Mark(SwitchRecord.Pipe);
        quiet.Mark(SwitchRecord.Stores, 5);
        await quiet.Flushed;
        Assert.Equal("unknown", quiet.View!.Entry.Cause);

        After(60);
        Ended(unchecked((int)0xE0434352), crash: true);
        After(3);
        var again = Host("after-a-crash");
        After(1);
        again.Mark(SwitchRecord.Pipe);
        again.Mark(SwitchRecord.Stores, 5);
        await again.Flushed;
        Assert.Equal(("crash", "0.1.2", "0xE0434352", (TimeSpan?)TimeSpan.FromSeconds(4)),
            (again.View!.Entry.Cause, again.View.Entry.From, again.View.Entry.Crash, SwitchRecord.Summarize(again.View.Entry).Away));
        Assert.EndsWith(" crash=0xE0434352", again.View.Summary.Line);
    }

    [Fact]
    public async Task A_start_that_crashed_before_it_served_keeps_the_first_departure_with_the_crash_beside_who_asked()
    {
        await LeftAsync("restart");
        After(2);
        var crashed = Host("crashed");
        crashed.Mark(SwitchRecord.Pipe);   // its stores never opened: it never served
        await crashed.Flushed;
        After(1);
        Ended(unchecked((int)0xE0434352), crash: true);
        var stale = SwitchRecord.ReadExit(Path_);
        After(3);
        var back = Host("new");
        back.Mark(SwitchRecord.Pipe);
        back.Mark(SwitchRecord.Stores, 5);
        await back.Flushed;

        var entry = back.View!.Entry;
        Assert.Equal(("restart", "app", "0xE0434352", (TimeSpan?)TimeSpan.FromSeconds(6)), (entry.Cause, entry.By, entry.Crash, SwitchRecord.Summarize(entry).Away));
        // And once the next host has written its record, the same sight is older than it, and changes nothing.
        Assert.Null(SwitchRecord.Unfinished(SwitchRecord.WithExit(SwitchRecord.Read(Path_), stale)));
    }
}
