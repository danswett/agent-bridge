using System.Globalization;

namespace AgentBridge.Host;

// One VM's 15813 install (#8602): a host the app stopped as it started took 71 s to exit, past the app's
// wait, and its log said nothing between the Stop and "watching". Each step of the start after the pipe
// opens is timed into one line, and none starts once the host is stopping: the host then goes straight
// to its loop, which ends at once, and stops as any host does.
internal sealed class HostStartupTail(CancellationToken stopping, Action<string> log, TimeProvider? time = null)
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly long started = (time ?? TimeProvider.System).GetTimestamp();
    readonly List<string> timed = [];
    readonly List<string> skipped = [];

    // False, without running it, once the host is stopping.
    public bool Run(string name, Action step)
    {
        if (stopping.IsCancellationRequested) { skipped.Add(name); return false; }
        Make(name, () => { step(); return true; });
        return true;
    }

    // Always made, as what it makes is disposed on the way out; only timed.
    public T Make<T>(string name, Func<T> make)
    {
        var at = clock.GetTimestamp();
        try { return make(); }
        finally { timed.Add($"{name} {Seconds(at)} s"); }
    }

    public void Done() => log($"startup tail: {Seconds(started)} s ({string.Join(", ", timed)})" +
        (skipped.Count == 0 ? "" : $"; stopping, so {string.Join(" and ", skipped)} did not start"));

    string Seconds(long since) => clock.GetElapsedTime(since).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
}