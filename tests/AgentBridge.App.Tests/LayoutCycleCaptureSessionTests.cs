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

    // The wall clock can step (NTP, a manual change) while the monotonic timestamp keeps counting.
    sealed class SteppingClock : FakeTimeProvider
    {
        public TimeSpan WallStep;
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + WallStep;
        public override long GetTimestamp() => base.GetUtcNow().UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    sealed class Rig
    {
        public readonly LayoutCycleTrace Trace = new(Pid);
        public readonly Queue<Action> Posted = new();
        public readonly List<IReadOnlyList<string>> Writes = [];
        public readonly SteppingClock Time = new();
        public int Resets;
        public readonly Reader Reader;
        public readonly LayoutCycleCaptureSession Session;

        public Rig(bool readerStops = true, int flushBudget = 8)
        {
            Reader = new Reader(readerStops);
            Session = new LayoutCycleCaptureSession(Trace, Reader, lines => { lock (Writes) { Writes.Add(lines); } },
                () => Resets++, Time, ArmedFor, Posted.Enqueue, flushBudget);
        }

        public void Traced(int lines = 3)
        {
            for (var i = 0; i < lines; i++)
            {
                Trace.Add(Pid, $"[LayoutCycleTracing] \"SetValue(Width={10 + i % 2})\",\"LayoutCycleCountdown: {i}\",\"ClassName: Border\",\"Name: Probe\",\"Instance: 0x1\",\"TypeIndex: 7\"");
            }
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

    // #8466 Q17 P2: pacing is monotonic, so a wall clock stepped back an hour neither silences the next flush nor
    // lets one stepped forward flush early.
    [Fact]
    public void Pacing_follows_elapsed_time_not_the_wall_clock()
    {
        var rig = new Rig();
        rig.Traced();
        rig.Session.Cycled();
        rig.RunPosted();

        rig.Time.WallStep = TimeSpan.FromHours(1);
        rig.Traced();
        rig.Session.Cycled();
        rig.RunPosted();
        Assert.Single(rig.Writes);

        rig.Time.WallStep = -TimeSpan.FromHours(1);
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        rig.Session.Cycled();
        rig.RunPosted();
        Assert.Equal(2, rig.Writes.Count);
    }

    // #8466 review: one cycle reaches both the unhandled-exception handler and the callback guard; the second report,
    // with nothing traced yet, must not use the minute's flush and hold back the burst that follows.
    [Fact]
    public void A_cycle_with_nothing_traced_leaves_the_flush_for_the_next()
    {
        var rig = new Rig();
        rig.Session.Cycled();
        rig.RunPosted();
        Assert.Empty(rig.Writes);
        Assert.True(rig.Session.WhenIdle().IsCompleted);

        rig.Traced();
        rig.Session.Cycled();
        rig.RunPosted();
        Assert.Single(rig.Writes);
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
        Assert.Equal("layout cycle trace: disarmed (#7529)", write[^1]);
    }
}
