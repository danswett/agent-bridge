using System.Globalization;
using static AgentBridge.Host.Core.Switches.SwitchRecord;

namespace AgentBridge.Host.Core.Switches;

// The host's two ends of a measured switch (#8398): as it starts it completes the departure the last host recorded (or
// begins an unmeasured one), and as it leaves it records its own. Every call only notes the time and returns: the file
// is written behind it, nothing waits for it but the last write before the process ends (250 ms at most), and a fault
// is said once in the log and otherwise swallowed. No caller reads anything back but the status line.
public sealed class HostSwitch
{
    // How long the keepers that were connected before have to register again before the count is taken as it stands.
    public static readonly TimeSpan KeeperWindow = TimeSpan.FromSeconds(60);
    // A stop asked for this long ago and never carried out (refused busy, say) is not why the host leaves now.
    static readonly TimeSpan AskedFor = TimeSpan.FromMinutes(15);

    readonly Lock gate = new();
    readonly string path, version, run;
    readonly Action<string> log;
    readonly TimeProvider time;
    readonly HashSet<Guid> keepers = [];
    SwitchEntry arrival;
    SwitchEntry? departure;
    (string Cause, string By, SwitchMark At)? asked;
    (SwitchMark At, (int Keepers, int Sessions)? Had)? held;
    bool complete, left, said;
    Task tail = Task.CompletedTask;

    public HostSwitch(string folder, string version, Action<string> log, string? layout = null, DateTimeOffset? processStarted = null,
        TimeProvider? time = null, Func<TimeSpan, CancellationToken, Task>? window = null, string? run = null)
    {
        (path, this.version, this.log, this.time, this.run) = (Path.Combine(folder, HostFile), version, log, time ?? TimeProvider.System, run ?? ThisRun);
        arrival = new SwitchEntry();
        Safe(() =>
        {
            if (Read(path)?.Unfinished() is { } pending) { arrival = pending; }
            // The process's own start is wall clock only: it is compared with the old host's marks, which are another process's.
            var started = processStarted ?? System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();
            arrival = (arrival with { To = version, Layout = layout ?? LayoutOf(AppContext.BaseDirectory), Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant() })
                .With(Started, new SwitchMark(started, this.run));
            Say(Started, arrival.Marks[Started]);
            Save(arrival);
        });
        this.window = window ?? ((d, ct) => Task.Delay(d, this.time, ct));
    }

    readonly Func<TimeSpan, CancellationToken, Task> window;

    // A slot (root\slots\<name>) or the in-place folder (root\current, or a working copy's build output).
    public static string LayoutOf(string baseDirectory) =>
        string.Equals(Path.GetFileName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(baseDirectory))), "slots", StringComparison.OrdinalIgnoreCase) ? "slot" : "in-place";

    // The last switch as far as it has got, once this host can receive again; null before, and for a host that never did.
    public SwitchEntry? Last { get { lock (gate) { return arrival.Has(Stores) ? arrival : null; } } }
    // The line is written: nothing more is added to the switch.
    public bool Done { get { lock (gate) { return complete && arrival.Has(Stores); } } }
    // Told, behind the write, when Last reads differently for whoever shows it: back, the relay connected, done.
    public Action? Changed { get; set; }
    // Every write asked for so far has been tried.
    public Task Flushed { get { lock (gate) { return tail; } } }

    // A phase of this host's start: pipe, stores (with the live sessions listed then) or relay. The first time counts.
    public void Mark(string phase, int? sessions = null) => Safe(() =>
    {
        if (complete || arrival.Has(phase)) { return; }
        arrival = (sessions is null ? arrival : arrival with { Sessions = sessions }).With(phase, Now(time, run));
        Say(phase, arrival.Marks[phase]);
        if (phase == Stores) { _ = CloseWindowAsync(); }
        Save(arrival);
        if (arrival.Has(Stores)) { Queue(() => Changed?.Invoke()); }
        CompleteIfBack();
    });

    // A keeper registered with this host: the first, and each one after, by its launch (a reconnect counts once).
    public void Keeper(Guid request) => Safe(() =>
    {
        if (complete || !keepers.Add(request)) { return; }
        var now = Now(time, run);
        if (!arrival.Has(FirstKeeper)) { arrival = arrival.With(FirstKeeper, now); Say(FirstKeeper, now); }
        arrival = (arrival with { Keepers = keepers.Count }).With(KeepersBack, now);
        Save(arrival);
        CompleteIfBack();
    });

    void CompleteIfBack()
    {
        if (arrival.Has(Stores) && arrival.Has(Relay) && keepers.Count >= (arrival.KeepersBefore ?? int.MaxValue)) { Complete(); }
    }

    async Task CloseWindowAsync()
    {
        try { await window(KeeperWindow, CancellationToken.None).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        Safe(Complete);
    }

    // One line per completed switch, the record as it ended, and the machine's own history of the last fifty.
    void Complete()
    {
        if (complete) { return; }
        complete = true;
        var done = arrival = arrival with { Keepers = keepers.Count };
        log(Summarize(done).Line);
        Queue(() => { Write(path, done); Append(path, done); });
        Queue(() => Changed?.Invoke());
    }

    // Someone asked this host to leave: an update, a restart, a heal, a stop. Asked again, the last one counts, and a
    // fence held for the ask before (a stop that was not carried out after all) is forgotten.
    public void Asked(string cause, string by) => Safe(() =>
    {
        held = null;
        asked = (cause, by, Now(time, run));
        log($"switch: phase {SwitchRecord.Asked} at {Stamp(asked.Value.At)} cause={cause} by={by}");
    });

    // The keepers connected and the live sessions now: what there is to come back, read as this host stops accepting work.
    public Func<(int Keepers, int Sessions)>? Counts { get; set; }

    // The stop fence is held (no new delivery starts) with the commit still to come: an update's stop suspends the
    // keepers in between, so both the time and the counts are taken here. Other stops commit at once (Closed).
    public void Held() => Safe(() => held ??= (Now(time, run), Had()));

    (int Keepers, int Sessions)? Had()
    {
        try { return Counts?.Invoke(); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { return null; }
    }

    // The departure is committed: this host has stopped accepting work. A host that never served leaves the departure it
    // found as it was (the machine has been without a host since then), and none where there was none.
    public void Closed() => Safe(() =>
    {
        if (left) { return; }
        left = true;
        if (!arrival.Has(Stores)) { complete = true; departure = arrival.Unfinished(); }
        else
        {
            Changed = null;   // leaving: nobody is told of what this start came to any more
            Complete();
            var now = Now(time, run);
            var why = asked is { } a && now.At - a.At.At <= AskedFor ? a : ((string Cause, string By, SwitchMark At)?)null;
            // A fence as old as a stale ask was given back long ago: this leaving is not that stop.
            var fence = held is { } h && now.At - h.At.At <= AskedFor ? h : ((SwitchMark At, (int Keepers, int Sessions)? Had)?)null;
            var had = fence is { } taken ? taken.Had : Had();
            var leaving = new SwitchEntry { Cause = why?.Cause ?? "unknown", By = why?.By, From = version, KeepersBefore = had?.Keepers, SessionsBefore = had?.Sessions }
                .With(SwitchRecord.Closed, fence?.At ?? now);
            departure = why is { } known ? leaving.With(SwitchRecord.Asked, known.At) : leaving;
            Say(SwitchRecord.Closed, departure.Marks[SwitchRecord.Closed]);
        }
        if (departure is not null) { Save(departure); }
    });

    // The last thing this host does, every disposal done: after it only the process ending is left.
    public void Exited()
    {
        Closed();
        Safe(() =>
        {
            if (departure is null || departure.Has(SwitchRecord.Exited)) { return; }
            departure = departure.With(SwitchRecord.Exited, Now(time, run));
            Say(SwitchRecord.Exited, departure.Marks[SwitchRecord.Exited]);
            Save(departure);
        });
        try { Flushed.Wait(TimeSpan.FromMilliseconds(250)); }
        catch (AggregateException) { }
    }

    void Say(string phase, SwitchMark mark) => log($"switch: phase {phase} at {Stamp(mark)}");
    static string Stamp(SwitchMark mark) => mark.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    void Save(SwitchEntry entry) => Queue(() => Write(path, entry));

    // One write at a time, in the order asked, on the pool: the caller has already returned.
    void Queue(Action write) => tail = tail.ContinueWith(_ => Guarded(write), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    void Safe(Action act)
    {
        lock (gate) { Guarded(act); }
    }

    void Guarded(Action act)
    {
        try { act(); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            if (!Interlocked.Exchange(ref said, true)) { log($"switch: not measured: {e.GetType().Name}: {e.Message}"); }
        }
    }
}
