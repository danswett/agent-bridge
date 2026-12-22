using AgentBridge.Host.Core.Switches;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Every switch measures itself (#8398): the host that leaves writes the record, the one that comes back completes it, and
// the headline numbers come out of it. A record that is missing, older, damaged or unwritable is no measurement, never a fault.
public sealed class SwitchRecordTests : IDisposable
{
    static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    static readonly string Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
    readonly string folder = Path.Combine(Path.GetTempPath(), "abs-" + Guid.NewGuid().ToString("N")[..8]);
    readonly FakeTimeProvider clock = new(T0);
    readonly List<string> logged = [];
    readonly TaskCompletionSource window = new();

    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    string File_ => Path.Combine(folder, SwitchRecord.HostFile);
    void After(double seconds) => clock.Advance(TimeSpan.FromSeconds(seconds));
    // Read behind the caller, like every write and every log line: waited for here so each test starts from a known record.
    HostSwitch Host(string run, string version = "0.1.2", string? at = null, FakeTimeProvider? time = null, ISwitchStore? store = null, Action<string>? log = null)
    {
        var host = new HostSwitch(at ?? folder, version, log ?? logged.Add, "slot", (time ?? clock).GetUtcNow(), time ?? clock, (_, _) => window.Task, run, store);
        if (store is null && log is null) { host.Flushed.Wait(); }
        return host;
    }

    // A host that served, was asked to leave for an update with two keepers and five sessions, and left.
    async Task<HostSwitch> LeftAsync(string cause = "update")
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
        After(0.3);   // an update's stop suspends the keepers behind the fence before it commits
        old.Closed();
        After(0.5);
        old.Exited();
        await old.Flushed;
        logged.Clear();
        return old;
    }

    [Fact]
    public async Task A_switch_is_written_by_the_host_that_leaves_and_completed_by_the_one_that_comes_back_in_one_fixed_line()
    {
        await LeftAsync();
        After(1.9);
        var back = Host("new");
        var told = 0;
        back.Changed = () => told++;
        Assert.Null(back.Last);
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
        Assert.DoesNotContain(logged, l => l.StartsWith("switch: host away", StringComparison.Ordinal));
        Assert.False(back.Done);
        After(1.1);
        back.Keeper(second);
        await back.Flushed;
        Assert.Equal((true, 3), (back.Done, told));   // whoever shows the status is told behind the write: back, relay, final

        var line = $"switch: host away 7.4 s (ask->stop 0.2; stop->exit 0.8, exit->start 1.9, start->pipe 2.1, pipe->stores 2.6; relay +3.0; keepers 2/2 by +4.1; sessions 5/5) 0.1.1 -> 0.1.2 cause=update by=app layout=slot arch={Arch}";
        Assert.Equal(line, Assert.Single(logged, l => l.StartsWith("switch: host away", StringComparison.Ordinal)));
        Assert.Equal(["started", "pipe", "stores", "relay", "keeper1"], logged.Where(l => l.StartsWith("switch: phase ", StringComparison.Ordinal)).Select(l => l.Split(' ')[2]));
        var summary = SwitchRecord.Summarize(back.Last!);
        Assert.Equal(TimeSpan.FromSeconds(7.4), summary.Away);
        Assert.Equal(TimeSpan.FromSeconds(10.4), summary.Relay);
        Assert.Equal(line, summary.Line);
        Assert.Equal(line, SwitchRecord.Summarize(SwitchRecord.Read(File_)!).Line);
        Assert.Equal(line, SwitchRecord.Summarize(Assert.Single(SwitchRecord.History(File_), e => e.Cause == "update")).Line);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Fact]
    public async Task Keepers_that_do_not_all_come_back_are_counted_when_the_minute_ends_and_a_stale_ask_is_not_the_cause()
    {
        var old = Host("old", "0.1.1");
        old.Mark(SwitchRecord.Pipe);
        old.Mark(SwitchRecord.Stores, 1);
        old.Asked("stop", "app");   // refused busy, say: the host went on
        old.Held();
        After(16 * 60);
        old.Exited();
        await old.Flushed;
        logged.Clear();
        After(4);
        var back = Host("new");
        back.Mark(SwitchRecord.Pipe);
        back.Mark(SwitchRecord.Stores, 1);
        back.Keeper(Guid.NewGuid());
        await back.Flushed;
        Assert.DoesNotContain(logged, l => l.StartsWith("switch: host away", StringComparison.Ordinal));

        window.SetResult();   // the minute ends; where the await continues is the scheduler's choice, so it is waited for
        using var patience = new CancellationTokenSource(Prompt);
        while (!back.Done) { await Task.Delay(5, patience.Token); }
        await back.Flushed;

        Assert.Contains($"switch: host away 4.0 s (ask->stop ?; stop->exit 0.0, exit->start 4.0, start->pipe 0.0, pipe->stores 0.0; relay ?; keepers 1/? by +0.0; sessions 1/?) 0.1.1 -> 0.1.2 cause=unknown by=? layout=slot arch={Arch}", logged);
    }

    [Fact]
    public async Task A_clock_set_back_between_the_two_processes_is_unknown_for_that_phase_never_a_negative_time()
    {
        await LeftAsync();
        var earlier = new FakeTimeProvider(T0.AddSeconds(10));   // before the old host stopped
        var back = Host("new", time: earlier);
        earlier.Advance(TimeSpan.FromSeconds(2));
        back.Mark(SwitchRecord.Pipe);
        earlier.Advance(TimeSpan.FromSeconds(1));
        back.Mark(SwitchRecord.Stores, 5);

        var summary = SwitchRecord.Summarize(back.Last!);
        Assert.Null(summary.Away);
        Assert.Null(SwitchRecord.Between(back.Last!, SwitchRecord.Exited, SwitchRecord.Started));
        Assert.Contains("host away ? s (ask->stop 0.2; stop->exit 0.8, exit->start ?, start->pipe 2.0, pipe->stores 1.0;", summary.Line);
        Assert.DoesNotContain("-", summary.Line.Replace("->", "").Replace("in-place", ""));
        // Within one process the wall clock is not used at all: set forward 100 s here, the phase is still its 2 s.
        var stepped = new SwitchEntry().With(SwitchRecord.Pipe, new(T0, "new", 1000)).With(SwitchRecord.Stores, new(T0.AddSeconds(100), "new", 3000));
        Assert.Equal(TimeSpan.FromSeconds(2), SwitchRecord.Between(stepped, SwitchRecord.Pipe, SwitchRecord.Stores));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"v\":0,\"kind\":\"host\",\"cause\":\"update\",\"marks\":{\"closed\":{\"at\":\"2026-12-18T09:00:00Z\"}}}")]
    [InlineData("{\"v\":1,\"kind\":\"host\",\"cause\":\"update\",\"marks\":null}")]
    [InlineData("{\"v\":1,\"kind\":\"host\",\"cause\":\"update\",\"marks\":{\"closed\":null}}")]
    [InlineData("{\"v\":1,\"kind\":\"host\",\"cause\":\"update\",\"marks\":{\"closed\":{\"run\":\"x\"}}}")]
    [InlineData("{\"v\":1,\"kind\":\"host\",\"cause\":\"update\",\"marks\":{\"closed\":{\"at\":12}}}")]
    [InlineData("big")]
    public async Task A_missing_older_damaged_or_oversized_record_is_no_measurement_and_the_start_is_still_measured(string? text)
    {
        Directory.CreateDirectory(folder);
        if (text is not null) { File.WriteAllText(File_, text == "big" ? "{\"v\":1,\"pad\":\"" + new string('x', SwitchRecord.MaxBytes) + "\"}" : text); }
        File.WriteAllText(SwitchRecord.HistoryFile(File_), text ?? "{");
        Assert.Null(SwitchRecord.Read(File_));
        Assert.Empty(SwitchRecord.History(File_));

        var back = Host("new");
        After(2);
        back.Mark(SwitchRecord.Pipe);
        back.Mark(SwitchRecord.Stores, 0);
        back.Closed();
        await back.Flushed;

        Assert.DoesNotContain(logged, l => l.Contains("not measured", StringComparison.Ordinal));
        Assert.Contains(logged, l => l.StartsWith("switch: host away ? s (ask->stop ?; stop->exit ?, exit->start ?, start->pipe 2.0, pipe->stores 0.0;", StringComparison.Ordinal) && l.Contains("cause=unknown"));
        Assert.Single(SwitchRecord.History(File_));
    }

    [Fact]
    public async Task A_record_that_cannot_be_written_is_said_once_and_stops_nothing()
    {
        Directory.CreateDirectory(folder);
        var blocked = Path.Combine(folder, "a-file");
        File.WriteAllText(blocked, "");
        var host = Host("new", at: Path.Combine(blocked, "profile"));
        host.Mark(SwitchRecord.Pipe);
        host.Mark(SwitchRecord.Stores, 3);
        host.Asked("restart", "app");
        host.Exited();
        await host.Flushed;

        Assert.Single(logged, l => l.StartsWith("switch: not measured: ", StringComparison.Ordinal));
        Assert.NotNull(host.Last);
        SwitchRecord.HostExited(Path.Combine(blocked, "profile"), -1, crash: true, clock);
    }

    [Fact]
    public void The_history_keeps_the_last_fifty_switches()
    {
        for (var i = 0; i < SwitchRecord.HistoryMax + 5; i++) { SwitchRecord.Append(File_, new SwitchEntry { Cause = $"n{i}" }); }

        var kept = SwitchRecord.History(File_);
        Assert.Equal((SwitchRecord.HistoryMax, "n5", $"n{SwitchRecord.HistoryMax + 4}"), (kept.Count, kept[0].Cause, kept[^1].Cause));
        Assert.Equal(["switch-host-history.json"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_host_that_never_served_leaves_the_departure_it_found_and_the_next_one_measures_from_the_first_stop()
    {
        await LeftAsync("restart");
        After(2);
        var never = Host("stopped-while-starting");
        never.Mark(SwitchRecord.Pipe);
        After(1);
        never.Exited();
        await never.Flushed;
        // And one the launcher saw crash before it served: the same departure, with the crash beside who asked.
        After(1);
        var crashed = Host("crashed");
        crashed.Mark(SwitchRecord.Pipe);
        await crashed.Flushed;
        SwitchRecord.HostExited(folder, unchecked((int)0xE0434352), crash: true, clock);
        SwitchRecord.HostExited(folder, unchecked((int)0xE0434352), crash: true, clock);
        After(3);
        var back = Host("new");
        back.Mark(SwitchRecord.Pipe);
        back.Mark(SwitchRecord.Stores, 5);

        await back.Flushed;
        Assert.Equal(TimeSpan.FromSeconds(7.8), SwitchRecord.Summarize(back.Last!).Away);
        Assert.DoesNotContain(logged, l => l.Contains("not measured", StringComparison.Ordinal));
        Assert.Equal(("restart", "app", "0xE0434352", "0.1.1"), (back.Last!.Cause, back.Last.By, back.Last.Crash, back.Last.From));
        Assert.EndsWith($"cause=restart by=app layout=slot arch={Arch} crash=0xE0434352", back.View!.Summary.Line);
    }

    [Fact]
    public async Task The_launcher_times_a_crash_as_a_departure_of_its_own_and_leaves_any_other_exit_alone()
    {
        await LeftAsync();
        var planned = File.ReadAllText(File_);
        SwitchRecord.HostExited(folder, 0, crash: false, clock);
        Assert.Equal(planned, File.ReadAllText(File_));   // the host had already marked its own exit

        var served = Host("new");
        served.Mark(SwitchRecord.Pipe);
        served.Mark(SwitchRecord.Stores, 5);
        await served.Flushed;
        var running = File.ReadAllText(File_);
        SwitchRecord.HostExited(folder, 3, crash: false, clock);   // a second host that found the profile taken, say
        Assert.Equal(running, File.ReadAllText(File_));

        After(60);
        SwitchRecord.HostExited(folder, unchecked((int)0xE0434352), crash: true, clock);
        After(3);
        var again = Host("after-crash", "0.1.2");
        After(1);
        again.Mark(SwitchRecord.Pipe);
        again.Mark(SwitchRecord.Stores, 5);
        Assert.Equal(TimeSpan.FromSeconds(4), SwitchRecord.Summarize(again.Last!).Away);
        Assert.Equal(("crash", null, "0xE0434352"), (again.Last!.Cause, again.Last.By, again.Last.Crash));
    }

    // A store whose read answers only when let: the departure it finds is joined after this host is already back.
    sealed class LateRead(SwitchEntry? found) : ISwitchStore
    {
        public readonly ManualResetEventSlim Let = new();
        public SwitchEntry? Read() { Let.Wait(); return found; }
        public void Write(SwitchEntry entry) { }
        public void Append(SwitchEntry entry) { }
    }

    [Fact]
    public async Task A_departure_read_after_the_host_is_back_is_told_to_whoever_shows_the_status()
    {
        await LeftAsync();
        var store = new LateRead(SwitchRecord.Read(File_));
        var told = new List<string?>();
        var back = Host("new", store: store, log: _ => { });
        back.Changed = () => { lock (told) { told.Add(back.View?.Entry.Cause); } };
        back.Mark(SwitchRecord.Pipe);
        back.Mark(SwitchRecord.Stores, 5);
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        // Told it is back, before the read answers: nothing of the departure yet.
        while (true) { lock (told) { if (told.Count > 0) { break; } } await Task.Delay(5, patience.Token); }
        lock (told) { Assert.Equal(["unknown"], told); }
        store.Let.Set();
        while (true) { lock (told) { if (told.Contains("update")) { break; } } await Task.Delay(5, patience.Token); }
        Assert.Equal("update", back.View!.Entry.Cause);
    }

    // A store that never answers: every read, write and append waits for ever, on the pool.
    sealed class Stuck : ISwitchStore, IDisposable
    {
        readonly ManualResetEventSlim release = new();
        public int Waiting;
        T Wait<T>(T value) { Interlocked.Increment(ref Waiting); release.Wait(); return value; }
        public SwitchEntry? Read() => Wait<SwitchEntry?>(null);
        public void Write(SwitchEntry entry) => Wait(0);
        public void Append(SwitchEntry entry) => Wait(0);
        public void Dispose() => release.Set();
    }

    static readonly TimeSpan Prompt = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task A_store_that_never_answers_delays_no_start_no_stop_and_no_log_line_only_the_last_quarter_second()
    {
        using var stuck = new Stuck();
        var said = new System.Collections.Concurrent.ConcurrentQueue<string>();
        HostSwitch? host = null;
        // Start to serving, then asked, the fence and the commit: each returns with the store still not answering.
        await Task.Run(() =>
        {
            host = Host("new", store: stuck, log: said.Enqueue);
            host.Mark(SwitchRecord.Pipe);
            host.Mark(SwitchRecord.Stores, 2);
            host.Mark(SwitchRecord.Relay);
            host.Asked("update", "app");
            host.Held();
            host.Closed();
        }).WaitAsync(Prompt);

        Assert.True(host!.View is { Done: true, Entry.Sessions: 2 });
        // The log does not wait for the record either; and the record's queue is one call deep, still at the read.
        using var patience = new CancellationTokenSource(Prompt);
        while (!said.Any(l => l.StartsWith("switch: phase closed", StringComparison.Ordinal)) || Volatile.Read(ref stuck.Waiting) == 0) { await Task.Delay(5, patience.Token); }
        Assert.Equal(1, Volatile.Read(ref stuck.Waiting));
        Assert.Contains(said, l => l.StartsWith("switch: host away ? s (ask->stop ?; stop->exit ?, exit->start ?, start->pipe 0.0, pipe->stores 0.0; relay +0.0;", StringComparison.Ordinal));
        var leaving = System.Diagnostics.Stopwatch.StartNew();
        await Task.Run(host.Exited).WaitAsync(Prompt);
        Assert.InRange(leaving.Elapsed, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(10));
        Assert.False(host.Flushed.IsCompleted);
        // Exited, the profile is the next host's: the writes still queued behind the stuck read are not made over its record.
        stuck.Dispose();
        await host.Flushed.WaitAsync(Prompt);
        Assert.Equal(1, Volatile.Read(ref stuck.Waiting));
    }

    [Fact]
    public async Task An_ask_while_a_stop_holds_its_fence_is_not_its_cause_and_a_fence_given_back_takes_its_ask_with_it()
    {
        var old = Host("old", "0.1.1");
        old.Mark(SwitchRecord.Pipe);
        old.Mark(SwitchRecord.Stores, 1);
        // An update's stop given back (the keepers were in a turn): neither it nor its ask is the leaving that follows.
        old.Asked("update", "home-assistant");
        old.Held();
        old.Released();
        After(1);
        old.Closed();
        await old.Flushed;
        Assert.Equal(("unknown", null), (SwitchRecord.Read(File_)!.Cause, SwitchRecord.Read(File_)!.By));

        var held = Host("held", "0.1.2");
        held.Mark(SwitchRecord.Pipe);
        held.Mark(SwitchRecord.Stores, 1);
        held.Asked("update", "app");
        held.Held();
        After(1);
        held.Asked("update", "app-unasked");   // the updater's restart, waiting behind the fence
        After(1);
        held.Closed();
        await held.Flushed;
        var left = SwitchRecord.Read(File_)!;
        Assert.Equal(("update", "app"), (left.Cause, left.By));
        Assert.Equal(TimeSpan.Zero, SwitchRecord.Between(left, SwitchRecord.Asked, SwitchRecord.Closed));
    }

    [Fact]
    public async Task A_log_that_never_returns_and_a_count_that_never_comes_hold_up_no_mark_and_no_read_of_the_view()
    {
        using var never = new ManualResetEventSlim();
        HostSwitch host = null!;
        await Task.Run(() =>
        {
            host = Host("new", log: _ => never.Wait());
            host.Mark(SwitchRecord.Pipe);
            host.Mark(SwitchRecord.Stores, 2);
            host.Keeper(Guid.NewGuid());
        }).WaitAsync(Prompt);
        Assert.Equal(1, host.View!.Entry.Keepers);

        // The stop path reading its counts holds this object's lock: whoever shows the view still reads it at once.
        var counting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Counts = () => { counting.SetResult(); never.Wait(); return (1, 2); };
        var held = Task.Run(host.Held);
        await counting.Task.WaitAsync(Prompt);
        var read = await Task.Run(() => (host.View, host.Last, host.Done)).WaitAsync(Prompt);
        Assert.Equal((true, false), (ReferenceEquals(read.View!.Entry, read.Last), read.Done));
        Assert.False(held.IsCompleted);
        never.Set();
        await held.WaitAsync(Prompt);
    }

    [Fact]
    public async Task The_launcher_never_replaces_a_record_that_a_running_host_is_completing()
    {
        await LeftAsync();
        var serving = Host("serving");
        await serving.Flushed;
        var starting = File.ReadAllText(File_);
        Assert.Equal(Environment.ProcessId, SwitchRecord.Read(File_)!.Pid);
        (int Pid, DateTimeOffset At)? asked = null;
        // Another host has the profile, still starting; the launcher's own could not take it and crashed, or left.
        SwitchRecord.HostExited(folder, unchecked((int)0xE0434352), crash: true, clock, (pid, at) => { asked = (pid, at); return true; });
        SwitchRecord.HostExited(folder, 3, crash: false, clock, (_, _) => true);
        Assert.Equal(starting, File.ReadAllText(File_));
        Assert.Equal((Environment.ProcessId, clock.GetUtcNow()), asked);

        serving.Mark(SwitchRecord.Pipe);
        serving.Mark(SwitchRecord.Stores, 5);
        await serving.Flushed;
        var served = File.ReadAllText(File_);
        SwitchRecord.HostExited(folder, unchecked((int)0xE0434352), crash: true, clock, (_, _) => true);
        Assert.Equal(served, File.ReadAllText(File_));
        // Its own host, gone: the crash is a departure, and the record's pid (this test process, started at another time) is not it.
        SwitchRecord.HostExited(folder, unchecked((int)0xE0434352), crash: true, clock);
        Assert.Equal(("crash", "0xE0434352", null), (SwitchRecord.Read(File_)!.Cause, SwitchRecord.Read(File_)!.Crash, SwitchRecord.Read(File_)!.Pid));
    }

    [Fact]
    public void The_window_has_its_own_number_from_the_old_one_closed_to_the_new_one_usable()
    {
        var entry = new SwitchEntry { Kind = SwitchRecord.Window, Cause = "update", From = "0.1.1", To = "0.1.2", Layout = "in-place", Arch = "x64" }
            .With(SwitchRecord.Closed, new(T0, "old", 0)).With(SwitchRecord.Started, new(T0.AddSeconds(1.1), "new")).With(SwitchRecord.Shown, new(T0.AddSeconds(3.2), "new", 9000));

        var summary = SwitchRecord.Summarize(entry);
        Assert.Null(summary.Away);
        Assert.Equal(TimeSpan.FromSeconds(3.2), summary.Gone);
        Assert.Equal("switch: window gone 3.2 s (close->start 1.1, start->shown 2.1) 0.1.1 -> 0.1.2 cause=update by=? layout=in-place arch=x64", summary.Line);
    }

    // #8540 review: stores open but the pipe never listened, then the start crashed. The first departure still runs.
    [Fact]
    public void A_host_with_stores_open_but_no_pipe_is_not_back_and_a_crash_keeps_the_first_departure()
    {
        var closed = new SwitchMark(T0, "old", 0);
        SwitchRecord.Write(File_, new SwitchEntry { Cause = "update" }.With(SwitchRecord.Closed, closed).With(SwitchRecord.Stores, new(T0.AddSeconds(2), "new")));

        SwitchRecord.HostExited(folder, -1, crash: true, new FakeTimeProvider(T0.AddSeconds(3)), (_, _) => false);

        var entry = SwitchRecord.Read(File_)!;
        Assert.Equal(("update", closed), (entry.Cause, entry.Marks[SwitchRecord.Closed]));
    }

    // #8540 review: two writes that overlap never share a staging file, so each publishes whole JSON.
    [Fact]
    public void Overlapping_writes_each_publish_a_whole_record()
    {
        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            try { SwitchRecord.Write(File_, new SwitchEntry { Cause = $"n{i}" }); }
            catch (UnauthorizedAccessException) { } // Windows: a rename over a file another rename holds open; the record stays whole.
        });

        Assert.NotNull(SwitchRecord.Read(File_));
        Assert.Equal([SwitchRecord.HostFile], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    // #8540 review: a damaged record's monotonic marks that overflow are no measurement, never a throw.
    [Fact]
    public void Monotonic_marks_that_overflow_are_unknown()
    {
        var entry = new SwitchEntry().With(SwitchRecord.Closed, new(T0, "r", long.MinValue)).With(SwitchRecord.Pipe, new(T0, "r", long.MaxValue))
            .With(SwitchRecord.Stores, new(T0, "r", long.MaxValue));

        Assert.Null(SwitchRecord.Between(entry, SwitchRecord.Closed, SwitchRecord.Pipe));
        Assert.Null(SwitchRecord.Summarize(entry).Away);
    }

    // #8540 review: the exit time is the one the launcher saw, not when the pool got round to the file.
    [Fact]
    public void The_exit_mark_is_the_one_taken_when_the_host_ended()
    {
        var time = new FakeTimeProvider(T0);
        var ended = SwitchRecord.Now(time);
        time.Advance(TimeSpan.FromSeconds(2));

        SwitchRecord.HostExited(folder, -1, crash: true, time, (_, _) => false, ended);

        Assert.Equal(ended, SwitchRecord.Read(File_)!.Marks[SwitchRecord.Exited]);
    }
}
