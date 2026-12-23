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
    bool logged;

    // False, without running it, once the host is stopping.
    public bool Run(string name, Action step) => Make(name, () => { step(); return true; });

    // Null, without making it, once the host is stopping. A step that throws logs the line itself,
    // as the failure is just what it is there to time.
    public T? Make<T>(string name, Func<T> make)
    {
        if (stopping.IsCancellationRequested) { skipped.Add(name); return default; }
        var at = clock.GetTimestamp();
        try { return make(); }
        catch { timed.Add($"{name} {Seconds(at)} s"); Log($"; {name} threw"); throw; }
        finally { if (!logged) { timed.Add($"{name} {Seconds(at)} s"); } }
    }

    public void Done() => Log(skipped.Count == 0 ? "" : $"; stopping, so {And(skipped)} did not start");

    void Log(string end)
    {
        if (logged) { return; }
        logged = true;
        log($"startup tail: {Seconds(started)} s ({string.Join(", ", timed)}){end}");
    }

    static string And(List<string> names) => names.Count == 1 ? names[0] : $"{string.Join(", ", names[..^1])} and {names[^1]}";

    string Seconds(long since) => clock.GetElapsedTime(since).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
}