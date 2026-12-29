namespace AgentBridge.App.Core;

// DIAGNOSTIC (#7529): one armed layout cycle capture. Each caught cycle asks for a flush; the flushes run one at a time
// off the caller's (UI) thread, a storm of cycles while one runs coalesces into the next, and each writes its summary to
// app.log in one batch. After flushBudget flushes, or when armedFor runs out on a timer, the capture stops: the reader
// is told to end and the tracing level reset, and nothing waits for either. The final flush waits on the worker for the
// reader to go quiet (up to 1s) and then, separately, for the level to be reset (up to 10s), so it drains everything the
// reader handed on and "disarmed" means the level is off. A reset that throws, fails or times out ends in "not
// confirmed" instead (CCR on #8530); a reader that does not stop in time adds a note that the drain may be incomplete
// (CCR on #8530). A failed requested flush does not skip either wait (CCR on #8530). Stopped says whether the reset was
// confirmed, so the self-test can fail an unconfirmed one (CCR on #8530). A cycle's flush
// summarizes the lines held when it asked (CCR on #8530), so newer lines cannot evict them before the worker runs.
// Cycles flush at most once per flushEvery (Q17 on #8466); the rest stay in the trace for the next flush.
public sealed class LayoutCycleCaptureSession
{
    public interface IReader
    {
        void Stop();
        Task Stopped { get; }
    }

    static readonly TimeSpan ReaderStopWait = TimeSpan.FromSeconds(1);
    static readonly TimeSpan ResetWait = TimeSpan.FromSeconds(10);
    const string Disarmed = "layout cycle trace: disarmed (#7529)";
    const string ReaderNotConfirmed = "layout cycle trace: reader stop not confirmed; this drain may be incomplete (#7529)";
    const string NotConfirmed = "layout cycle trace: level reset not confirmed; tracing may still be on (#7529)";

    readonly LayoutCycleTrace trace;
    readonly IReader reader;
    readonly Action<IReadOnlyList<string>> write;
    readonly Func<Task> resetLevel;
    readonly TimeProvider time;
    readonly Action<Action> post;
    readonly int flushBudget;
    readonly LayoutCycleTrace.Pace pace;
    readonly ITimer expiry;
    readonly object gate = new();
    readonly TaskCompletionSource<bool> stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource idle = Completed();
    bool running, flushWanted, finalWanted, stopping;
    LayoutCycleTrace.Batch? pending;
    Task levelReset = Task.CompletedTask;
    int flushes;
    bool resetConfirmed;
    volatile IReadOnlyList<string> lastSummary = [];

    public LayoutCycleCaptureSession(LayoutCycleTrace trace, IReader reader, Action<IReadOnlyList<string>> write, Func<Task> resetLevel,
        TimeProvider time, TimeSpan armedFor, Action<Action>? post = null, int flushBudget = 8, TimeSpan? flushEvery = null)
    {
        this.trace = trace;
        this.reader = reader;
        this.write = write;
        this.resetLevel = resetLevel;
        this.time = time;
        this.post = post ?? (work => ThreadPool.QueueUserWorkItem(_ => work()));
        this.flushBudget = flushBudget;
        pace = new(flushEvery ?? TimeSpan.FromMinutes(1));
        expiry = time.CreateTimer(_ => Stop(), null, armedFor, Timeout.InfiniteTimeSpan);
    }

    // What the last flush wrote (for the self-test).
    public IReadOnlyList<string> LastSummary => lastSummary;

    // Completes once the final flush is written: true only if the level reset was confirmed ("disarmed").
    public Task<bool> Stopped => stopped.Task;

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
            if (stopping || !pace.Due(time.GetUtcNow())) { return; }
            if (!flushWanted) { pending = trace.Take(); }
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
            Task reset;
            try { reset = resetLevel(); }
            catch (Exception error)
            {
                Log($"layout cycle trace level not reset: {error.GetType().Name} 0x{error.HResult:X8}");
                reset = Task.FromException(error);
            }
            lock (gate)
            {
                levelReset = reset;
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
            LayoutCycleTrace.Batch? batch;
            Task reset;
            lock (gate)
            {
                flush = flushWanted && !finalWanted;
                final = finalWanted;
                batch = pending;
                pending = null;
                reset = levelReset;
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
                if (final) { await Final(batch, reset).ConfigureAwait(false); }
                else { Flush(batch); }
            }
            catch (Exception error) { Log($"layout cycle trace flush failed: {error.GetType().Name} 0x{error.HResult:X8}"); }
            if (final) { stopped.TrySetResult(resetConfirmed); }
        }
    }

    void Flush(LayoutCycleTrace.Batch? batch)
    {
        var summary = batch is { } asked ? LayoutCycleTrace.Summarize(asked) : trace.Drain();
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

    async Task Final(LayoutCycleTrace.Batch? batch, Task reset)
    {
        if (batch is { } asked && LayoutCycleTrace.Summarize(asked) is { Count: > 0 } requested)
        {
            lastSummary = requested;
            try { write(requested); }
            catch (Exception error) { Log($"layout cycle trace flush failed: {error.GetType().Name} 0x{error.HResult:X8}"); }
        }
        var drained = await Wait(reader.Stopped, ReaderStopWait, "reader stop").ConfigureAwait(false);
        var off = resetConfirmed = await Wait(reset, ResetWait, "level reset").ConfigureAwait(false);
        var summary = trace.Drain();
        if (summary.Count > 0) { lastSummary = summary; }
        write([.. summary, .. drained ? Array.Empty<string>() : [ReaderNotConfirmed], off ? Disarmed : NotConfirmed]);
    }

    // True only if the task finished successfully within the cap.
    async Task<bool> Wait(Task task, TimeSpan cap, string what)
    {
        try
        {
            await task.WaitAsync(cap, time).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { return false; }
        catch (Exception error)
        {
            Log($"layout cycle trace {what} wait failed: {error.GetType().Name} 0x{error.HResult:X8}");
            return false;
        }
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
