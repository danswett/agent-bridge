using System.Globalization;
using static AgentBridge.Host.Core.Switches.SwitchRecord;

namespace AgentBridge.Host.Core.Switches;

// The switch this host's start completed, as far as it has got: one immutable value, replaced whole when a mark changes,
// so whoever shows it (host.status) reads it with no lock and nothing to compute.
public sealed record SwitchView(SwitchEntry Entry, SwitchSummary Summary, bool Done);

// The host's two ends of a measured switch (#8398): as it starts it completes the departure the last host recorded (or
// begins an unmeasured one), and as it leaves it records its own. The measurement never gets in the way: a call notes
// the time in memory and returns. The record is read and written, and every line logged, on the pool behind the caller,
// never under this object's lock; the one wait is the last write before the process ends (250 ms at most). A store that
// blocks or fails costs the measurement (said once in the log, the next start reads "?"), nothing else.
public sealed class HostSwitch
{
    // How long the keepers that were connected before have to register again before the count is taken as it stands.
    public static readonly TimeSpan KeeperWindow = TimeSpan.FromSeconds(60);
    // A stop asked for this long ago and never carried out (refused busy, say) is not why the host leaves now.
    static readonly TimeSpan AskedFor = TimeSpan.FromMinutes(15);

    readonly Lock gate = new(), chains = new();
    readonly ISwitchStore store;
    readonly string version, run;
    readonly Action<string> log;
    readonly TimeProvider time;
    readonly Func<TimeSpan, CancellationToken, Task> window;
    readonly HashSet<Guid> keepers = [];
    // Said under the gate, logged behind it; and whether whoever shows the view is to be told.
    readonly List<string> lines = [];
    bool tell;
    SwitchEntry arrival;
    SwitchEntry? departure;
    (string Cause, string By, SwitchMark At)? asked;
    (SwitchMark At, (int Keepers, int Sessions)? Had)? held;
    bool complete, left, ended;
    int said;
    SwitchView? view;
    // Two queues, each one thing at a time in the order asked: the record's file, and the log with the notices. A store
    // that never answers holds up only the first.
    Task files = Task.CompletedTask, notices = Task.CompletedTask;

    public HostSwitch(string folder, string version, Action<string> log, string? layout = null, DateTimeOffset? processStarted = null,
        TimeProvider? time = null, Func<TimeSpan, CancellationToken, Task>? window = null, string? run = null, ISwitchStore? store = null)
    {
        (this.version, this.log, this.time, this.run) = (version, log, time ?? TimeProvider.System, run ?? ThisRun);
        this.store = store ?? new SwitchFile(Path.Combine(folder, HostFile));
        this.window = window ?? ((d, ct) => Task.Delay(d, this.time, ct));
        // The process's own start is wall clock only: it is compared with the old host's marks, which are another process's.
        var started = processStarted ?? System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();
        arrival = new SwitchEntry
        {
            To = version, Layout = layout ?? LayoutOf(AppContext.BaseDirectory), Pid = Environment.ProcessId,
            Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
        }.With(Started, new SwitchMark(started, this.run));
        Safe(() =>
        {
            Say(Started, arrival.Marks[Started]);
            // Behind the caller: the departure the last host left is read, then this start is written over it.
            Queue(ref files, Load);
            Save();
        });
    }

    // A slot (root\slots\<name>) or the in-place folder (root\current, or a working copy's build output).
    public static string LayoutOf(string baseDirectory) =>
        string.Equals(Path.GetFileName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(baseDirectory))), "slots", StringComparison.OrdinalIgnoreCase) ? "slot" : "in-place";

    // The last switch as far as it has got, once this host can receive again; null before, and for a host that never did.
    public SwitchView? View => Volatile.Read(ref view);
    public SwitchEntry? Last => View?.Entry;
    // The line is written: nothing more is added to the switch.
    public bool Done => View?.Done == true;
    // Told, on the pool, when View reads differently for whoever shows it: back, the relay connected, done.
    public Action? Changed { get; set; }
    // The keepers connected and the live sessions now: what there is to come back, read as this host stops accepting work.
    public Func<(int Keepers, int Sessions)>? Counts { get; set; }
    // Everything asked for so far has been tried: the record's reads and writes, the log lines and the notices.
    public Task Flushed { get { lock (chains) { return Task.WhenAll(files, notices); } } }

    // The departure the last host left, read behind the caller and joined to this start; too late once the line is written.
    void Load()
    {
        var found = store.Read()?.Unfinished();
        if (found is null) { return; }
        lock (gate)
        {
            if (arrival.Has(SwitchRecord.Closed) || (arrival.Has(Stores) && (complete || left))) { return; }
            arrival = arrival with
            {
                Cause = found.Cause, By = found.By, From = found.From, Crash = found.Crash, KeepersBefore = found.KeepersBefore, SessionsBefore = found.SessionsBefore,
                Marks = found.Marks.Concat(arrival.Marks).ToDictionary(m => m.Key, m => m.Value),
            };
            // A host that left before it served, and before this was read: the departure it found is what it leaves.
            if (left) { departure = arrival.Unfinished(); }
            // Read after this host was back, the view now says more: whoever shows it is told, as for a mark.
            tell |= arrival.Has(Stores);
            Publish();
            CompleteIfBack();
            Flush();
        }
    }

    // A phase of this host's start: pipe, stores (with the live sessions listed then) or relay. The first time counts.
    public void Mark(string phase, int? sessions = null) => Safe(() =>
    {
        if (complete || arrival.Has(phase)) { return; }
        arrival = (sessions is null ? arrival : arrival with { Sessions = sessions }).With(phase, Now(time, run));
        Say(phase, arrival.Marks[phase]);
        if (phase == Stores) { _ = CloseWindowAsync(); }
        Save();
        tell |= arrival.Has(Stores);
        Publish();
        CompleteIfBack();
    });

    // A keeper registered with this host: the first, and each one after, by its launch (a reconnect counts once).
    public void Keeper(Guid request) => Safe(() =>
    {
        if (complete || !keepers.Add(request)) { return; }
        var now = Now(time, run);
        if (!arrival.Has(FirstKeeper)) { arrival = arrival.With(FirstKeeper, now); Say(FirstKeeper, now); }
        arrival = (arrival with { Keepers = keepers.Count }).With(KeepersBack, now);
        Save();
        Publish();
        CompleteIfBack();
    });

    void Publish() => Volatile.Write(ref view, arrival.Has(Stores) ? new SwitchView(arrival, Summarize(arrival), complete) : null);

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
        Publish();
        lines.Add(Volatile.Read(ref view)!.Summary.Line);
        tell = !left;   // leaving: nobody is told of what this start came to any more
        Queue(ref files, () => { store.Write(done); store.Append(done); });
    }

    // Someone asked this host to leave: an update, a restart, a heal, a stop. Asked again, the last one counts, and a
    // stale fence held for the ask before is forgotten; while a stop holds a fresh one nothing else can leave, so an ask
    // then (a restart that waits for the fence, say) does not take that stop's cause.
    public void Asked(string cause, string by) => Safe(() =>
    {
        if (held is { } h && Now(time, run).At - h.At.At <= AskedFor) { return; }
        held = null;
        asked = (cause, by, Now(time, run));
        lines.Add($"switch: phase {SwitchRecord.Asked} at {Stamp(asked.Value.At)} cause={cause} by={by}");
    });

    // The stop fence is held (no new delivery starts) with the commit still to come: an update's stop suspends the
    // keepers in between, so both the time and the counts are taken here. Other stops commit at once (Closed). Released:
    // the fence was given back, the stop not carried out after all, so neither it nor its ask is this host's leaving.
    public void Held() => Safe(() => held ??= (Now(time, run), Had()));
    public void Released() => Safe(() => { held = null; asked = null; });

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
        if (departure is not null) { Save(); }
    });

    // The last thing this host does, every disposal done: after it only the process ending is left. The one wait.
    public void Exited()
    {
        Closed();
        Safe(() =>
        {
            if (departure is null || departure.Has(SwitchRecord.Exited)) { return; }
            departure = departure.With(SwitchRecord.Exited, Now(time, run));
            Say(SwitchRecord.Exited, departure.Marks[SwitchRecord.Exited]);
            Save();
        });
        try { Flushed.Wait(TimeSpan.FromMilliseconds(250)); }
        catch (AggregateException) { }
        // The profile is the next host's once this one lets it go: a write still queued is not made behind it.
        Volatile.Write(ref ended, true);
    }

    void Say(string phase, SwitchMark mark) => lines.Add($"switch: phase {phase} at {Stamp(mark)}");
    static string Stamp(SwitchMark mark) => mark.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    // The record as it stands when its turn comes: what this host leaves, or else what its start has come to.
    void Save() => Queue(ref files, () =>
    {
        SwitchEntry now;
        lock (gate) { now = departure ?? arrival; }
        store.Write(now);
    });

    void Queue(ref Task chain, Action work)
    {
        lock (chains) { chain = chain.ContinueWith(_ => { if (!Volatile.Read(ref ended)) { Guarded(work); } }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default); }
    }

    // The state changes under the gate; what it said is logged, and whoever shows it told, behind the caller.
    void Safe(Action act)
    {
        lock (gate)
        {
            Guarded(act);
            Flush();
        }
    }

    void Flush()
    {
        if (lines.Count == 0 && !tell) { return; }
        var (say, told) = (lines.ToArray(), tell);
        lines.Clear();
        tell = false;
        Queue(ref notices, () =>
        {
            foreach (var line in say) { log(line); }
            if (told) { Changed?.Invoke(); }
        });
    }

    void Guarded(Action act)
    {
        try { act(); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            if (Interlocked.Exchange(ref said, 1) != 0) { return; }
            var why = $"switch: not measured: {e.GetType().Name}: {e.Message}";
            Queue(ref notices, () => log(why));
        }
    }
}
