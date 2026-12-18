using System.Globalization;
using AgentBridge.Host.Core.Switches;
using AgentBridge.Local;

namespace AgentBridge.App.Core;

// The app window's side of a measured switch (#8398): the app that closes its open window says when, and the next one
// says when its own was on screen and usable, so "the window is never gone for more than 5 s" has a number on every
// switch. Like the host's (HostSwitch) it only notes times: a record it cannot read or write is no measurement, said
// once in the app's log, and nothing waits for it or decides by it.
public sealed class WindowSwitch
{
    readonly string path, version, run;
    readonly Action<string> log;
    readonly TimeProvider time;
    readonly DateTimeOffset started;
    SwitchEntry arrival = new() { Kind = SwitchRecord.Window };
    bool closing, shown, said;

    public WindowSwitch(string folder, string version, Action<string> log, string? layout = null, DateTimeOffset? processStarted = null, TimeProvider? time = null, string? run = null)
    {
        (path, this.version, this.log, this.time, this.run) = (Path.Combine(folder, SwitchRecord.WindowFile), version, log, time ?? TimeProvider.System, run ?? SwitchRecord.ThisRun);
        started = processStarted ?? System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();
        Guarded(() =>
        {
            if (SwitchRecord.Read(path)?.Unfinished() is { Kind: SwitchRecord.Window } pending) { arrival = pending; }
            arrival = (arrival with { To = version, Layout = layout ?? HostSwitch.LayoutOf(AppContext.BaseDirectory), Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant() })
                .With(SwitchRecord.Started, new SwitchMark(started, this.run));
        });
    }

    // The record and the history are written behind Shown; this is when they have been.
    public Task Flushed { get; private set; } = Task.CompletedTask;
    public SwitchEntry? Last => shown ? arrival : null;

    // This app's window is going, for an update or because the person quit: the first call counts, and only an open
    // window does (an app in the tray has none to miss). Written at once: the process is about to end.
    public void Closing(string cause, bool open) => Guarded(() =>
    {
        if (closing) { return; }
        closing = true;
        if (open) { SwitchRecord.Write(path, new SwitchEntry { Kind = SwitchRecord.Window, Cause = cause, From = version }.With(SwitchRecord.Closed, SwitchRecord.Now(time, run))); }
    });

    // The window is on screen and its thread has run what showing it queued: usable. Once, at this start only.
    public void Shown() => Guarded(() =>
    {
        if (shown || closing) { return; }
        shown = true;
        var done = arrival = arrival.With(SwitchRecord.Shown, SwitchRecord.Now(time, run));
        log(SwitchRecord.Summarize(done).Line);
        Flushed = Task.Run(() => Guarded(() => { SwitchRecord.Write(path, done); SwitchRecord.Append(path, done); }));
    });

    // After "Updated to version X.": what this update cost, as far as it was measured. The host's number only when its
    // switch ended after this app's window closed (or this app started): a host the update did not restart has none.
    public string? Said(SwitchStatus? host)
    {
        var since = arrival.Marks.TryGetValue(SwitchRecord.Closed, out var closed) ? closed.At : started;
        var away = host is { At: { } at, AwayMs: { } ms } && at >= since ? $"the host was away {Seconds(ms / 1000.0)} s" : null;
        var gone = Last is { } last && SwitchRecord.Summarize(last).Gone is { } g ? $"the window was gone {Seconds(g.TotalSeconds)} s" : null;
        var both = away is null ? gone : gone is null ? away : $"{away} and {gone}";
        return both is null ? null : $"{char.ToUpperInvariant(both[0])}{both[1..]}.";
    }

    static string Seconds(double s) => s.ToString("0.0", CultureInfo.InvariantCulture);

    void Guarded(Action act)
    {
        try { act(); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            if (!Interlocked.Exchange(ref said, true)) { log($"switch: not measured: {e.GetType().Name}: {e.Message}"); }
        }
    }
}
