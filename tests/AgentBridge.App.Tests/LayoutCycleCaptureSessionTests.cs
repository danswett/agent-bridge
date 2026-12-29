using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.App.Tests;

// #8466's P2s: the capture writes app.log off the UI thread in one batch a flush, coalesces a storm of cycles, spends a
// bounded number of flushes, expires on a timer rather than the UI's dispatcher, and never waits for the reader to stop.
public sealed class LayoutCycleCaptureSessionTests
{
    const int Pid = 4242;
    static readonly TimeSpan ArmedFor = TimeSpan.FromMinutes(15);

    sealed class Reader(bool stops = true) : LayoutCycleCaptureSession.IReader
    {
        readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Stops { get; private set; }
        public Task Stopped => stopped.Task;

        public void Stop()
        {
            Stops++;
            if (stops) { stopped.TrySetResult(); }
        }
    }

    sealed class Rig
    {
        public readonly LayoutCycleTrace Trace;
        public readonly Queue<Action> Posted = new();
        public readonly List<IReadOnlyList<string>> Writes = [];
        public readonly FakeTimeProvider Time = new();
        public int Resets;
        public readonly TaskCompletionSource ResetDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Reader Reader;
        public readonly LayoutCycleCaptureSession Session;

        public Rig(bool readerStops = true, int flushBudget = 8, int capacity = 4000, bool resetDone = true, bool firstWriteThrows = false)
        {
            Trace = new(Pid, capacity);
            if (resetDone) { ResetDone.TrySetResult(); }
            Reader = new Reader(readerStops);
            var throws = firstWriteThrows;
            Session = new LayoutCycleCaptureSession(Trace, Reader, lines =>
                {
                    if (throws) { throws = false; throw new IOException("disk full"); }
                    lock (Writes) { Writes.Add(lines); }
                },
                () => { Resets++; return ResetDone.Task; }, Time, ArmedFor, Posted.Enqueue, flushBudget);
        }

        public void Traced(int lines = 3)
        {
            for (var i = 0; i < lines; i++)
            {
                Trace.Add(Pid, $"[LayoutCycleTracing] \"SetValue(Width={10 + i % 2})\",\"LayoutCycleCountdown: {i}\",\"ClassName: Border\",\"Name: Probe\",\"Instance: 0x1\",\"TypeIndex: 7\"");
            }
        }

        public void Later(int lines)
        {
            for (var i = 0; i < lines; i++) { Trace.Add(Pid, "[LayoutCycleTracing] \"ClassName: Grid\",\"Name: Later\",\"Instance: 0x2\""); }
        }

        public void RunPosted()
        {
            while (Posted.TryDequeue(out var work)) { work(); }
        }
    }

    [Fact]
    public void A_cycle_flushes_in_one_batched_write_on_the_worker_not_the_caller()
    {
        var rig = new Rig();
        rig.Traced(5);
        rig.Session.Cycled();
        Assert.Empty(rig.Writes);

        rig.RunPosted();
        var write = Assert.Single(rig.Writes);
        Assert.StartsWith("layout cycle trace: 5 lines", write[0], StringComparison.Ordinal);
        Assert.Contains(write, l => l.Contains("element Border 'Probe' 0x1", StringComparison.Ordinal));
        Assert.Equal(write, rig.Session.LastSummary);
        Assert.Equal(0, rig.Trace.Count);
    }

    [Fact]
    public void A_storm_of_cycles_coalesces_into_one_flush()
    {
        var rig = new Rig();
        rig.Traced();
        for (var i = 0; i < 50; i++) { rig.Session.Cycled(); }
        Assert.Single(rig.Posted);

        rig.RunPosted();
        Assert.Single(rig.Writes);
    }

    [Fact]
    public void Cycles_flush_at_most_once_a_minute()
    {
        var rig = new Rig();
        rig.Traced();
        rig.Session.Cycled();
        rig.RunPosted();
        rig.Traced();
        rig.Time.Advance(TimeSpan.FromSeconds(59));
        rig.Session.Cycled();
        rig.RunPosted();
        Assert.Single(rig.Writes);
        Assert.Equal(3, rig.Trace.Count);

        rig.Time.Advance(TimeSpan.FromSeconds(1));
        rig.Session.Cycled();
        rig.RunPosted();
        Assert.Equal(2, rig.Writes.Count);
    }

    [Fact]
    public async Task Flushes_stop_at_the_budget_and_the_capture_disarms()
    {
        var rig = new Rig(flushBudget: 2);
        rig.Traced();
        rig.Session.Cycled();
        rig.RunPosted();
        rig.Traced();
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        rig.Session.Cycled();
        rig.RunPosted();
        await rig.Session.Stopped.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(rig.Writes.SelectMany(w => w), l => l.Contains("flush budget spent", StringComparison.Ordinal));
        Assert.Equal("layout cycle trace: disarmed (#7529)", rig.Writes[^1][^1]);
        Assert.Equal(1, rig.Reader.Stops);
        Assert.Equal(1, rig.Resets);

        var writes = rig.Writes.Count;
        rig.Traced();
        rig.Session.Cycled();
        rig.RunPosted();
        Assert.Equal(writes, rig.Writes.Count);
    }

    [Fact]
    public async Task The_capture_expires_on_its_timer_without_the_ui_dispatcher()
    {
        var rig = new Rig();
        rig.Traced(4);
        rig.Time.Advance(ArmedFor - TimeSpan.FromSeconds(1));
        Assert.Equal(0, rig.Reader.Stops);

        rig.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, rig.Reader.Stops);
        Assert.Equal(1, rig.Resets);

        rig.RunPosted();
        await rig.Session.Stopped.WaitAsync(TimeSpan.FromSeconds(5));
        var write = Assert.Single(rig.Writes);
        Assert.StartsWith("layout cycle trace: 4 lines", write[0], StringComparison.Ordinal);
        Assert.Equal("layout cycle trace: disarmed (#7529)", write[^1]);
    }

    [Fact]
    public async Task Stopping_never_waits_for_a_reader_that_does_not_stop()
    {
        var rig = new Rig(readerStops: false);
        rig.Traced();
        rig.Session.Stop();
        rig.Session.Stop();
        Assert.Equal(1, rig.Reader.Stops);
        Assert.Equal(1, rig.Resets);

        rig.RunPosted();
        Assert.False(rig.Session.Stopped.IsCompleted);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Session.Stopped.WaitAsync(TimeSpan.FromSeconds(5));
        var write = Assert.Single(rig.Writes);
        Assert.Equal("layout cycle trace: reader stop not confirmed; this drain may be incomplete (#7529)", write[^2]);
        Assert.Equal("layout cycle trace: disarmed (#7529)", write[^1]);
    }

    [Fact]
    public async Task A_cycle_with_nothing_traced_says_so_and_idles()
    {
        var rig = new Rig();
        rig.Session.Cycled();
        var idle = rig.Session.WhenIdle();
        Assert.False(idle.IsCompleted);
        rig.RunPosted();
        await idle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["layout cycle trace: nothing traced at this cycle (#7529)"], Assert.Single(rig.Writes));
        Assert.True(rig.Session.WhenIdle().IsCompleted);
    }

    // CCR on #8530 (L75): "disarmed" means the tracing level is off, not only that its reset was queued.
    [Fact]
    public async Task Disarmed_waits_for_the_level_reset_to_finish()
    {
        var rig = new Rig(resetDone: false);
        rig.Traced();
        rig.Session.Stop();
        rig.RunPosted();
        await Task.Delay(50);
        Assert.False(rig.Session.Stopped.IsCompleted);
        Assert.Empty(rig.Writes);

        rig.ResetDone.TrySetResult();
        Assert.True(await rig.Session.Stopped.WaitAsync(TimeSpan.FromSeconds(5)));
        var write = Assert.Single(rig.Writes);
        Assert.DoesNotContain(write, l => l.Contains("reader stop not confirmed", StringComparison.Ordinal));
        Assert.Equal("layout cycle trace: disarmed (#7529)", write[^1]);
    }

    // CCR on #8530 (L137): a late worker writes the lines of the cycle that asked, not what newer lines left of them.
    [Fact]
    public void A_late_flush_writes_the_requesting_cycles_lines()
    {
        var rig = new Rig(capacity: 5);
        rig.Traced(3);
        rig.Session.Cycled();
        rig.Later(5);

        rig.RunPosted();
        var write = Assert.Single(rig.Writes);
        Assert.StartsWith("layout cycle trace: 3 lines", write[0], StringComparison.Ordinal);
        Assert.Contains(write, l => l.Contains("'Probe'", StringComparison.Ordinal));
        Assert.Equal(5, rig.Trace.Count);
    }

    [Fact]
    public async Task A_requested_flush_is_written_even_when_the_capture_stops_first()
    {
        var rig = new Rig(capacity: 5);
        rig.Traced(3);
        rig.Session.Cycled();
        rig.Session.Stop();
        rig.Later(5);

        rig.RunPosted();
        await rig.Session.Stopped.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(rig.Writes.SelectMany(w => w), l => l.StartsWith("layout cycle trace: 3 lines", StringComparison.Ordinal));
        Assert.Equal("layout cycle trace: disarmed (#7529)", rig.Writes[^1][^1]);
    }

    // CCR on #8530 (L170): a writer that throws on the requested flush still waits for the reader and the reset and
    // still writes the final drain and "disarmed".
    [Fact]
    public async Task A_throwing_requested_flush_still_drains_and_disarms()
    {
        var rig = new Rig(resetDone: false, firstWriteThrows: true);
        rig.Traced(3);
        rig.Session.Cycled();
        rig.Session.Stop();
        rig.Later(2);

        rig.RunPosted();
        await Task.Delay(50);
        Assert.False(rig.Session.Stopped.IsCompleted);

        rig.ResetDone.TrySetResult();
        await rig.Session.Stopped.WaitAsync(TimeSpan.FromSeconds(5));
        var lines = rig.Writes.SelectMany(w => w).ToList();
        Assert.Contains(lines, l => l.StartsWith("layout cycle trace: 2 lines", StringComparison.Ordinal));
        Assert.Equal("layout cycle trace: disarmed (#7529)", lines[^1]);
    }

    // CCR on #8530 (L172): the reader's one-second cap does not cap the wait for the level reset.
    [Fact]
    public async Task The_reader_timeout_does_not_cut_short_the_reset_wait()
    {
        var rig = new Rig(readerStops: false, resetDone: false);
        rig.Traced();
        rig.Session.Stop();
        rig.RunPosted();
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        Assert.False(rig.Session.Stopped.IsCompleted);

        rig.ResetDone.TrySetResult();
        await rig.Session.Stopped.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("layout cycle trace: disarmed (#7529)", rig.Writes[^1][^1]);
    }

    // CCR on #8530 (L186): a reset that never finishes is not reported as "disarmed".
    [Fact]
    public async Task A_reset_that_times_out_says_tracing_may_still_be_on()
    {
        var rig = new Rig(resetDone: false);
        rig.Traced();
        rig.Session.Stop();
        rig.RunPosted();
        await Task.Delay(50);
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        Assert.False(await rig.Session.Stopped.WaitAsync(TimeSpan.FromSeconds(5)));
        var lines = rig.Writes.SelectMany(w => w).ToList();
        Assert.DoesNotContain("layout cycle trace: disarmed (#7529)", lines);
        Assert.Equal("layout cycle trace: level reset not confirmed; tracing may still be on (#7529)", lines[^1]);
    }

    [Fact]
    public async Task A_reset_that_fails_says_tracing_may_still_be_on()
    {
        var rig = new Rig(resetDone: false);
        rig.Traced();
        rig.Session.Stop();
        rig.ResetDone.TrySetException(new InvalidOperationException("queue shut down"));
        rig.RunPosted();
        Assert.False(await rig.Session.Stopped.WaitAsync(TimeSpan.FromSeconds(5)));
        var lines = rig.Writes.SelectMany(w => w).ToList();
        Assert.DoesNotContain("layout cycle trace: disarmed (#7529)", lines);
        Assert.Equal("layout cycle trace: level reset not confirmed; tracing may still be on (#7529)", lines[^1]);
    }
}
