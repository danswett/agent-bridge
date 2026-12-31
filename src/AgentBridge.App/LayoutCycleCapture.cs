using AgentBridge.App.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace AgentBridge.App;

// DIAGNOSTIC (#7529): HOME's layout cycles on window move or resize name no element. After the first cycle in a run this
// turns on WinUI's layout cycle tracing and reads it back in process, so each later cycle in the next ArmedFor writes the
// elements that kept changing to app.log. Armed only after a cycle: a reader slows every process's debug output in the
// session, and it is the one reader there can be, so it never starts while DebugView or a debugger's reader runs.
static class LayoutCycleCapture
{
    static readonly TimeSpan ArmedFor = TimeSpan.FromMinutes(15);
    static LayoutCycleCaptureSession? session;
    static bool armed;
    // Bumped at each arm: a reset queued by an older capture must not turn off a newer capture's level (CCR on #8530).
    static int generation;

    // For the self-test: whether a capture runs, why one did not start, and what the last flush wrote.
    internal static bool Armed => session is { Stopped.IsCompleted: false };
    internal static string? NotArmed { get; private set; }
    internal static IReadOnlyList<string> LastSummary => session?.LastSummary ?? [];

    // For the self-test: completes when the capture's queued flushes are written.
    internal static Task WhenIdle() => session?.WhenIdle() ?? Task.CompletedTask;

    // The self-test's cleanup: stops the capture, lets a later cycle arm it again, and completes once it is disarmed:
    // true only if the tracing level reset was confirmed (CCR on #8530).
    internal static Task<bool> Disarm()
    {
        var stopping = session;
        stopping?.Stop();
        armed = false;
        return stopping?.Stopped ?? Task.FromResult(true);
    }

    // On the UI thread, after a layout cycle was caught. Returns at once; the flush runs on the thread pool.
    internal static void Cycled()
    {
        try
        {
            if (session is not null && !armed) { session = null; }
            if (session is not null) { session.Cycled(); return; }
            if (armed) { return; }
            armed = true;
            var pid = Environment.ProcessId;
            var trace = new LayoutCycleTrace(pid);
            var reader = DebugOutputReader.TryStart(pid, line => trace.Add(pid, line), out var why);
            if (reader is null)
            {
                NotArmed = why;
                AppLog.Write($"layout cycle trace: not armed; {why} (#7529)");
                return;
            }
            var ui = DispatcherQueue.GetForCurrentThread();
            var gen = ++generation;
            try
            {
                Application.Current.DebugSettings.LayoutCycleTracingLevel = LayoutCycleTracingLevel.High;
                session = new LayoutCycleCaptureSession(trace, reader, AppLog.WriteLines, () => ResetLevel(ui, gen), TimeProvider.System, ArmedFor);
            }
            catch (Exception)
            {
                // Nothing owns the reader or the level yet, so this undoes both (CCR on #8530).
                reader.Dispose();
                _ = ResetLevel(ui, gen);
                throw;
            }
            NotArmed = null;
            AppLog.Write($"layout cycle trace: armed for {ArmedFor.TotalMinutes:0} minutes; a later cycle in this run names its elements (#7529)");
        }
        catch (Exception error)
        {
            AppLog.Write($"layout cycle trace failed: {error.GetType().Name} 0x{error.HResult:X8}");
            session?.Stop();
        }
    }

    // The capture may stop on the thread pool (its timer); the level belongs to the UI thread.
    // The task completes once the level is reset and faults if it cannot be, so the capture reports "disarmed" only
    // after a reset it can confirm.
    static Task ResetLevel(DispatcherQueue ui, int gen)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Reset()
        {
            try
            {
                if (gen == generation) { Application.Current.DebugSettings.LayoutCycleTracingLevel = LayoutCycleTracingLevel.None; }
                done.TrySetResult();
            }
            catch (Exception error)
            {
                AppLog.Write($"layout cycle trace level not reset: {error.GetType().Name} 0x{error.HResult:X8}");
                done.TrySetException(error);
            }
        }
        if (ui.HasThreadAccess) { Reset(); }
        else if (!ui.TryEnqueueGuarded(Reset))
        {
            AppLog.Write("layout cycle trace level not reset: the UI thread has shut down");
            done.TrySetException(new InvalidOperationException("the UI thread has shut down"));
        }
        return done.Task;
    }
}