using System.Globalization;
using AgentBridge.Host.Core.Switches;
using AgentBridge.Local;

namespace AgentBridge.App.Core;

// The app window's side of a measured switch (#8398): the app that closes its open window says when, and the next one
// says when its own was on screen and usable, so "the window is never gone for more than 5 s" has a number on every
// switch. Every call is made on the UI thread, so none does any I/O: it notes the time in memory and returns, and the
// record is read, written and logged on the pool behind it, one thing at a time. Nothing waits for that, the quit
// included: a write the process ends before, or a store that never answers, is a measurement lost (the next start
// reads "?"), said once in the app's log where it can be, and nothing else.
public sealed class WindowSwitch
{
    readonly Lock gate = new();
    readonly ISwitchStore store;
    readonly string version, run;
    readonly Action<string> log;
    readonly TimeProvider time;
    readonly DateTimeOffset started;
    SwitchEntry arrival;
    SwitchEntry? last;
    bool closing, shown;
    (DateTimeOffset At, long AwayMs)? host;
    int said;
    Task tail = Task.CompletedTask;

    public WindowSwitch(string folder, string version, Action<string> log, string? layout = null, DateTimeOffset? processStarted = null, TimeProvider? time = null,
        string? run = null, ISwitchStore? store = null)
    {
        (this.version, this.log, this.time, this.run) = (version, log, time ?? TimeProvider.System, run ?? SwitchRecord.ThisRun);
        this.store = store ?? new SwitchFile(Path.Combine(folder, SwitchRecord.WindowFile));
        started = processStarted ?? System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();
        arrival = new SwitchEntry
        {
            Kind = SwitchRecord.Window, To = version, Layout = layout ?? HostSwitch.LayoutOf(AppContext.BaseDirectory),
            Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
        }.With(SwitchRecord.Started, new SwitchMark(started, this.run));
        // The closing the last app left, read behind the caller and joined to this start.
        Queue(() =>
        {
            if (this.store.Read()?.Unfinished() is not { Kind: SwitchRecord.Window } found) { return; }
            lock (gate) { arrival = arrival with { Cause = found.Cause, By = found.By, From = found.From, Marks = found.Marks.Concat(arrival.Marks).ToDictionary(m => m.Key, m => m.Value) }; }
        });
    }

    // Everything asked for so far has been tried.
    public Task Flushed { get { lock (gate) { return tail; } } }
    // The completed switch, once its line is written; told then, on the pool, for whoever says it.
    public SwitchEntry? Last => Volatile.Read(ref last);
    public Action? Changed { get; set; }

    // This app's window is going, for an update or because the person quit: the first call counts, and only an open
    // window does (an app in the tray has none to miss). The time is when the app began to go, its window still up.
    public void Closing(string cause, bool open)
    {
        lock (gate)
        {
            if (closing) { return; }
            closing = true;
        }
        if (!open) { return; }
        var leaving = new SwitchEntry { Kind = SwitchRecord.Window, Cause = cause, From = version }.With(SwitchRecord.Closed, SwitchRecord.Now(time, run));
        Queue(() => store.Write(leaving));
    }

    // The window is on screen and its thread has run what showing it queued: usable. Once, at this start only.
    public void Shown()
    {
        SwitchMark at;
        lock (gate)
        {
            if (shown || closing) { return; }
            shown = true;
            at = SwitchRecord.Now(time, run);
        }
        Queue(() =>
        {
            SwitchEntry done;
            lock (gate) { done = arrival = arrival.With(SwitchRecord.Shown, at); }
            Volatile.Write(ref last, done);
            log(SwitchRecord.Summarize(done).Line);
            Changed?.Invoke();
            store.Write(done);
            store.Append(done);
        });
    }

    // After "Updated to version X.": what this update cost, as far as it was measured. The host's number only when its
    // switch was for an update and ended after this app's window closed (or this app started): a host the update did not
    // restart has none. The first such switch is this update's: a later one (a restart from Settings, say) is not.
    public string? Said(SwitchStatus? status)
    {
        SwitchEntry now;
        (DateTimeOffset At, long AwayMs)? mine;
        lock (gate)
        {
            now = arrival;
            var since = now.Marks.TryGetValue(SwitchRecord.Closed, out var closed) ? closed.At : started;
            if (status is { Cause: "update", At: { } at, AwayMs: { } ms } && at >= since && (host is null || host.Value.At == at)) { host = (at, ms); }
            mine = host;
        }
        var away = mine is { } h ? $"the host was away {Seconds(h.AwayMs / 1000.0)} s" : null;
        var gone = Last is { } done && SwitchRecord.Summarize(done).Gone is { } g ? $"the window was gone {Seconds(g.TotalSeconds)} s" : null;
        var both = away is null ? gone : gone is null ? away : $"{away} and {gone}";
        return both is null ? null : $"{char.ToUpperInvariant(both[0])}{both[1..]}.";
    }

    static string Seconds(double s) => s.ToString("0.0", CultureInfo.InvariantCulture);

    // One thing at a time, in the order asked, on the pool: the caller has already returned.
    void Queue(Action work)
    {
        lock (gate) { tail = tail.ContinueWith(_ => Guarded(work), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default); }
    }

    void Guarded(Action act)
    {
        try { act(); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            if (Interlocked.Exchange(ref said, 1) != 0) { return; }
            try { log($"switch: not measured: {e.GetType().Name}: {e.Message}"); }
            catch (Exception inner) when (inner is not (OutOfMemoryException or StackOverflowException)) { }
        }
    }
}
