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
    HostSwitch Host(string run, string version = "0.1.2", ISwitchStore? store = null, Action<string>? log = null)
    {
        var host = new HostSwitch(store ?? new SwitchFile(Path_), version, log ?? logged.Add, "slot", clock.GetUtcNow(), clock, (_, _) => window.Task, run);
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
        var (seen, told, updated) = (new List<string>(), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        back.Changed = () => { var cause = back.View!.Entry.Cause; lock (seen) { seen.Add(cause); } told.TrySetResult(); if (cause == "update") { updated.TrySetResult(); } };
        back.Mark(SwitchRecord.Pipe);
        back.Mark(SwitchRecord.Stores, 5);
        await told.Task.WaitAsync(Prompt);   // the first notice; a missing one fails here, never hangs the run

        slow.Release.Set();
        await updated.Task.WaitAsync(Prompt);   // Flushed does not order it: the late read queues its notice after any snapshot
        await back.Flushed.WaitAsync(Prompt);   // taken now it covers the late read's saves, so none is writing as the root is deleted
        string[] copy; lock (seen) { copy = [.. seen]; }
        Assert.Equal(["unknown", "update"], copy);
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
        var relay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var stuck = new Stuck())
        {
            var host = await Task.Run(() =>
            {
                var h = Host("new", store: stuck, log: l => { said.Enqueue(l); if (l.StartsWith("switch: phase relay", StringComparison.Ordinal)) { relay.TrySetResult(); } });
                h.Mark(SwitchRecord.Pipe);
                h.Mark(SwitchRecord.Stores, 2);
                h.Mark(SwitchRecord.Relay);
                return h;
            }).WaitAsync(Prompt);
            Assert.True(host.View is { Entry.Sessions: 2 });
            await Task.WhenAll(relay.Task, stuck.Entered.Task).WaitAsync(Prompt);   // the relay's line logged, and the read under way
            Assert.Equal(1, Volatile.Read(ref stuck.Waiting));   // the record's queue is one call deep, still at the read
        }

        Directory.Delete(root);   // nowhere to write: the measurement is lost, said once, and nothing else changes
        var lostSaid = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lost = Host("lost", log: l => { lock (logged) { logged.Add(l); } if (l.StartsWith("switch: not measured:", StringComparison.Ordinal)) { lostSaid.TrySetResult(); } });
        lost.Mark(SwitchRecord.Pipe);
        lost.Mark(SwitchRecord.Stores, 3);
        await lostSaid.Task.WaitAsync(Prompt); await lost.Flushed.WaitAsync(Prompt);   // said from the record's queue, after a Flushed snapshot
        Directory.CreateDirectory(root);
        lock (logged) { Assert.Single(logged, l => l.StartsWith("switch: not measured: the record could not be written", StringComparison.Ordinal)); }
        Assert.NotNull(lost.View);
    }
}
