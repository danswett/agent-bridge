using System.IO.MemoryMappedFiles;
using System.Text;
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
    static DebugOutputReader? reader;
    static LayoutCycleTrace? trace;
    static DispatcherQueueTimer? timer;
    static bool armed;

    // For the self-test: whether a reader runs, why one did not start, and what the last flush wrote.
    internal static bool Armed => trace is not null;
    internal static string? NotArmed { get; private set; }
    internal static IReadOnlyList<string> LastSummary { get; private set; } = [];

    // The self-test's cleanup: stops the capture and lets a later cycle arm it again.
    internal static void Disarm()
    {
        Stop();
        armed = false;
    }

    // On the UI thread, after a layout cycle was caught.
    internal static void Cycled()
    {
        try
        {
            if (trace is not null) { Flush("at this cycle"); return; }
            if (armed) { return; }
            armed = true;
            var pid = Environment.ProcessId;
            var kept = new LayoutCycleTrace(pid);
            reader = DebugOutputReader.TryStart(pid, line => kept.Add(pid, line), out var why);
            if (reader is null)
            {
                NotArmed = why;
                AppLog.Write($"layout cycle trace: not armed; {why} (#7529)");
                return;
            }
            trace = kept;
            Application.Current.DebugSettings.LayoutCycleTracingLevel = LayoutCycleTracingLevel.High;
            timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            timer.Interval = ArmedFor;
            timer.IsRepeating = false;
            timer.Tick += UiCallbacks.Ticks((_, _) => Stop());
            timer.Start();
            AppLog.Write($"layout cycle trace: armed for {ArmedFor.TotalMinutes:0} minutes; a later cycle in this run names its elements (#7529)");
        }
        catch (Exception error)
        {
            AppLog.Write($"layout cycle trace failed: {error.GetType().Name} 0x{error.HResult:X8}");
            Stop();
        }
    }

    static void Flush(string when)
    {
        var summary = LastSummary = trace?.Drain() ?? [];
        if (summary.Count == 0) { AppLog.Write($"layout cycle trace: nothing traced {when} (#7529)"); return; }
        // One write a line: AppLog keeps only the last 40 lines of a single entry.
        foreach (var line in summary) { AppLog.Write(line); }
    }

    static void Stop()
    {
        try
        {
            timer?.Stop();
            timer = null;
            if (trace is null) { reader?.Dispose(); reader = null; return; }
            Application.Current.DebugSettings.LayoutCycleTracingLevel = LayoutCycleTracingLevel.None;
            if (trace.Count > 0) { Flush("when the capture ended"); }
            trace = null;
            reader?.Dispose();
            reader = null;
            AppLog.Write("layout cycle trace: disarmed (#7529)");
        }
        catch (Exception error) { AppLog.Write($"layout cycle trace not disarmed: {error.GetType().Name} 0x{error.HResult:X8}"); }
    }
}

// Reads OutputDebugString output the way DebugView does: a writer waits (up to 10 s) for BUFFER_READY, writes its process
// id and text to the shared buffer, and sets DATA_READY. The reader must answer promptly, so it only copies the text out.
sealed class DebugOutputReader : IDisposable
{
    const int BufferSize = 4096;
    readonly EventWaitHandle bufferReady;
    readonly EventWaitHandle dataReady;
    readonly MemoryMappedFile buffer;
    readonly MemoryMappedViewAccessor view;
    readonly ManualResetEvent stop = new(false);
    readonly Thread thread;
    readonly int processId;
    readonly Action<string> received;

    DebugOutputReader(EventWaitHandle bufferReady, EventWaitHandle dataReady, MemoryMappedFile buffer, int processId, Action<string> received)
    {
        this.bufferReady = bufferReady;
        this.dataReady = dataReady;
        this.buffer = buffer;
        this.processId = processId;
        this.received = received;
        view = buffer.CreateViewAccessor(0, BufferSize, MemoryMappedFileAccess.Read);
        thread = new Thread(Run) { IsBackground = true, Name = "layout cycle trace reader" };
        thread.Start();
    }

    // Null, with why, when another reader already owns the session's debug output.
    internal static DebugOutputReader? TryStart(int processId, Action<string> received, out string? why)
    {
        EventWaitHandle? ready = null, data = null;
        MemoryMappedFile? shared = null;
        try
        {
            ready = new EventWaitHandle(false, EventResetMode.AutoReset, "DBWIN_BUFFER_READY", out var newReady);
            data = new EventWaitHandle(false, EventResetMode.AutoReset, "DBWIN_DATA_READY", out var newData);
            if (!newReady || !newData) { throw new IOException("another debug output reader is running"); }
            shared = MemoryMappedFile.CreateNew("DBWIN_BUFFER", BufferSize);
            why = null;
            return new DebugOutputReader(ready, data, shared, processId, received);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            ready?.Dispose();
            data?.Dispose();
            shared?.Dispose();
            why = error.Message;
            return null;
        }
    }

    void Run()
    {
        var text = new byte[BufferSize - sizeof(int)];
        WaitHandle[] waits = [dataReady, stop];
        try
        {
            bufferReady.Set();
            while (WaitHandle.WaitAny(waits) == 0)
            {
                if (view.ReadInt32(0) == processId)
                {
                    view.ReadArray(sizeof(int), text, 0, text.Length);
                    var length = Array.IndexOf(text, (byte)0);
                    try { received(Encoding.Latin1.GetString(text, 0, length < 0 ? text.Length : length)); }
                    catch (Exception) { }
                }
                bufferReady.Set();
            }
        }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        stop.Set();
        thread.Join(TimeSpan.FromSeconds(1));
        // A writer that opened the events before they close may be waiting: let it go now rather than in 10 s.
        try { bufferReady.Set(); } catch (ObjectDisposedException) { }
        view.Dispose();
        buffer.Dispose();
        dataReady.Dispose();
        bufferReady.Dispose();
        stop.Dispose();
    }
}
