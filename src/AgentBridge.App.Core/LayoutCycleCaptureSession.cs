namespace AgentBridge.App.Core;

// DIAGNOSTIC (#7529): one armed layout cycle capture. Each caught cycle asks for a flush; the flushes run one at a time
// off the caller's (UI) thread, a storm of cycles while one runs coalesces into the next, and each writes its summary to
// app.log in one batch. After flushBudget flushes, or when armedFor runs out on a timer, the capture stops: the reader
// is told to end and the tracing level reset, and nothing waits for either. The final flush waits (briefly, on the
// worker) for the reader to go quiet, so it drains everything the reader handed on. Cycles flush at most once per
// flushEvery (Q17 on #8466); the rest stay in the trace for the next flush.
public sealed class LayoutCycleCaptureSession
{
    public interface IReader
    {
        void Stop();
        Task Stopped { get; }
    }

    static readonly TimeSpan ReaderStopWait = TimeSpan.FromSeconds(1);
    const string Disarmed = "layout cycle trace: disarmed (#7529)";

    readonly LayoutCycleTrace trace;
    readonly IReader reader;
    readonly Action<IReadOnlyList<string>> write;
    readonly Action resetLevel;
    readonly TimeProvider time;
    readonly Action<Action> post;
    readonly int flushBudget;
    readonly LayoutCycleTrace.Pace pace;
    readonly ITimer expiry;
    readonly object gate = new();
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource idle = Completed();
    bool running, flushWanted, finalWanted, stopping;
    int flushes;
    volatile IReadOnlyList<string> lastSummary = [];

    public LayoutCycleCaptureSession(LayoutCycleTrace trace, IReader reader, Action<IReadOnlyList<string>> write, Action resetLevel,
        TimeProvider time, TimeSpan armedFor, Action<Action>? post = null, int flushBudget = 8, TimeSpan? flushEvery = null)
    {
        this.trace = trace;
        this.reader = reader;
        this.write = write;
        this.resetLevel = resetLevel;
        this.time = time;
        this.post = post ?? (work => ThreadPool.QueueUserWorkItem(_ => work()));
        this.flushBudget = flushBudget;
        pace = new(flushEvery ?? TimeSpan.FromMinutes(1), time);
        expiry = time.CreateTimer(_ => Stop(), null, armedFor, Timeout.InfiniteTimeSpan);
    }

    // What the last flush wrote (for the self-test).
    public IReadOnlyList<string> LastSummary => lastSummary;

    // Completes once the final flush and "disarmed" are written.
    public Task Stopped => stopped.Task;

    // Completes when no flush is queued or running.
    public Task WhenIdle()
    {
        lock (gate) { return idle.Task; }
    }

    // A layout cycle was caught; returns at once.
    public void Cycled()
    {
        lock (gate)
        {
            // Nothing traced yet (the same cycle reported twice): keep the minute's flush for lines that come (#8466 review).
            if (stopping || trace.Count == 0 || !pace.Due()) { return; }
            flushWanted = true;
            Kick();
        }
    }

    // Idempotent and never blocks: the reader and the tracing level are told to stop, and the final flush is queued.
    public void Stop()
    {
        lock (gate)
        {
            if (stopping) { return; }
            stopping = true;
        }
        try
        {
            expiry.Dispose();
            reader.Stop();
        }
        catch (Exception error) { Log($"layout cycle trace reader not stopped: {error.GetType().Name} 0x{error.HResult:X8}"); }
        finally
        {
            try { resetLevel(); }
            catch (Exception error) { Log($"layout cycle trace level not reset: {error.GetType().Name} 0x{error.HResult:X8}"); }
            lock (gate)
            {
                finalWanted = true;
                Kick();
            }
        }
    }

    // Under gate.
    void Kick()
    {
        if (running) { return; }
        running = true;
        if (idle.Task.IsCompleted) { idle = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        post(() => _ = Work());
    }

    async Task Work()
    {
        while (true)
        {
            bool flush, final;
            lock (gate)
            {
                flush = flushWanted && !finalWanted;
                final = finalWanted;
                flushWanted = finalWanted = false;
                if (!flush && !final)
                {
                    running = false;
                    idle.TrySetResult();
                    return;
                }
            }
            try
            {
                if (final) { await Final().ConfigureAwait(false); }
                else { Flush(); }
            }
            catch (Exception error) { Log($"layout cycle trace flush failed: {error.GetType().Name} 0x{error.HResult:X8}"); }
            if (final) { stopped.TrySetResult(); }
        }
    }

    void Flush()
    {
        var summary = trace.Drain();
        if (summary.Count == 0) { summary = ["layout cycle trace: nothing traced at this cycle (#7529)"]; }
        lastSummary = summary;
        if (++flushes < flushBudget)
        {
            write(summary);
            return;
        }
        write([.. summary, $"layout cycle trace: flush budget spent ({flushBudget} flushes); stopping (#7529)"]);
        Stop();
    }

    async Task Final()
    {
        try { await reader.Stopped.WaitAsync(ReaderStopWait, time).ConfigureAwait(false); }
        catch (TimeoutException) { }
        var summary = trace.Drain();
        if (summary.Count > 0) { lastSummary = summary; }
        write([.. summary, Disarmed]);
    }

    void Log(string line)
    {
        try { write([line]); }
        catch (Exception) { }
    }

    static TaskCompletionSource Completed()
    {
        var done = new TaskCompletionSource();
        done.TrySetResult();
        return done;
    }
}
