using System.Globalization;
using static AgentBridge.Local.Updates.SwitchRecord;

namespace AgentBridge.Local.Updates;

// The switch this host's start completed, so far: one immutable value, replaced whole, read with no lock.
public sealed record SwitchView(SwitchEntry Entry, SwitchSummary Summary, bool Done);

// Where the host keeps its own record. Every call may block: HostSwitch only ever calls it behind its callers.
public interface ISwitchStore
{
    SwitchEntry? Read();
    bool Write(SwitchEntry entry);
    bool Append(SwitchEntry entry);
    LauncherExit? ReadExit() => null;
}

public sealed class SwitchFile(string path) : ISwitchStore
{
    public SwitchEntry? Read() => SwitchRecord.Read(path);
    public bool Write(SwitchEntry entry) => SwitchRecord.Write(path, entry);
    public bool Append(SwitchEntry entry) => SwitchRecord.Append(path, entry);
    public LauncherExit? ReadExit() => SwitchRecord.ReadExit(path);
}

// #8398: the host's own record of every stop and start, beside the supervisor's of the switches it makes (a restart
// from Settings, a stop, a crash are the host's alone). As it starts it completes the departure the last host left, or
// begins an unmeasured one; as it leaves it records its own. A call notes the time and returns: the record is read and
// written, and every line logged, on the pool behind the caller, never under this object's lock. Two exceptions, both
// bounded by the host: Counts (its own in-memory counts) is read under the lock as a stop is held, and Exited waits up
// to 250 ms for the last write. A store that blocks or fails costs the measurement only.
public sealed class HostSwitch
{
    // How long the keepers connected before have to register again before the count is taken as it stands.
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
    readonly List<string> lines = [];   // said under the gate, logged behind it
    bool tell, complete, left;
    int said, ended;
    SwitchEntry arrival;
    SwitchEntry? departure;
    (string Cause, string By, SwitchMark At)? asked;
    (SwitchMark At, (int Keepers, int Sessions)? Had)? held;
    SwitchView? view;
    // Two queues, one thing at a time in order: the record, and the log with the notices. A stuck store holds up the first.
    Task files = Task.CompletedTask, notices = Task.CompletedTask;

    public HostSwitch(ISwitchStore store, string version, Action<string> log, string? layout = null, DateTimeOffset? processStarted = null,
        TimeProvider? time = null, Func<TimeSpan, CancellationToken, Task>? window = null, string? run = null)
    {
        (this.store, this.version, this.log, this.time, this.run) = (store, version, log, time ?? TimeProvider.System, run ?? ThisRun);
        this.window = window ?? ((d, ct) => Task.Delay(d, this.time, ct));
        // The process's start is wall clock only (#9293 item 6): it is compared with the old host's marks, another process's.
        var started = processStarted ?? System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();
        arrival = new SwitchEntry { To = version, Layout = layout, Arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant() }
            .With(Started, new SwitchMark(started, this.run));
        Safe(() =>
        {
            Say(Started, arrival.Marks[Started]);
            // Behind the caller: the departure the last host left is read, then this start is written over it.
            Queue(ref files, Load);
            Save();
        });
    }

    // The last switch as far as it has got, once this host can receive again; null before, and for a host that never did.
    public SwitchView? View => Volatile.Read(ref view);
    // The line is written: nothing more is added to the switch.
    public bool Done => View?.Done == true;
    // Told, on the pool, when View reads differently for whoever shows it: back, the relay connected, done.
    public Action? Changed { get; set; }
    // The keepers connected and the live sessions now: what there is to come back, read as this host stops accepting work.
    public Func<(int Keepers, int Sessions)>? Counts { get; set; }
    // How long Exited waits for the last write before the process ends; a write later than this is dropped.
    public TimeSpan ExitWait { get; init; } = TimeSpan.FromMilliseconds(250);
    // Everything asked for so far has been tried. Taken under the gate as well, so a completion that published Done has
    // queued its write and its line before this is read (#9222 item 1).
    public Task Flushed { get { lock (gate) { lock (chains) { return Task.WhenAll(files, notices); } } } }

    // The departure the last host left, read behind the caller and joined to this start; too late once the line is written.
    void Load()
    {
        var found = Unfinished(WithExit(store.Read(), store.ReadExit()));
        if (found is null) { return; }
        lock (gate)
        {
            if (Back(arrival) is not null && (complete || left)) { return; }
            arrival = arrival with
            {
                Cause = found.Cause, By = found.By, From = found.From, Crash = found.Crash, KeepersBefore = found.KeepersBefore, SessionsBefore = found.SessionsBefore,
                Marks = found.Marks.Concat(arrival.Marks).ToDictionary(m => m.Key, m => m.Value),
            };
            // A host that left before it served, and before this was read: the departure it found is what it leaves.
            if (left) { departure = Unfinished(arrival); }
            // Read after this host was back, it changes what whoever shows the view reads, so they are told (#9222 item 2).
            tell |= Back(arrival) is not null && !left;
            Publish();
            CompleteIfBack();
            Flush();
        }
    }

    // A phase of this host's start: pipe, stores (with the live sessions listed then) or relay. The first time counts.
    public void Mark(string phase, int? sessions = null) => Safe(() =>
    {
        if (complete || arrival.Has(phase)) { return; }
        var wasBack = Back(arrival) is not null;
        arrival = (sessions is null ? arrival : arrival with { Sessions = sessions }).With(phase, Now(time, run));
        Say(phase, arrival.Marks[phase]);
        // Back needs the pipe AND the stores, whichever came first (#9222 item 5): the keepers' minute runs from then.
        var back = Back(arrival) is not null;
        if (back && !wasBack) { _ = CloseWindowAsync(); }
        Save();
        tell |= back;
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

    void Publish() => Volatile.Write(ref view, Back(arrival) is not null ? new SwitchView(arrival, Summarize(arrival), complete) : null);

    void CompleteIfBack()
    {
        if (Back(arrival) is not null && arrival.Has(Relay) && keepers.Count >= (arrival.KeepersBefore ?? int.MaxValue)) { Complete(); }
    }

    async Task CloseWindowAsync()
    {
        try { await window(KeeperWindow, CancellationToken.None).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        Safe(Complete);
    }

    // One line per completed switch, the record as it ended, and the history of the last fifty.
    void Complete()
    {
        if (complete) { return; }
        complete = true;
        var done = arrival = arrival with { Keepers = keepers.Count };
        Publish();
        lines.Add(Volatile.Read(ref view)!.Summary.Line);
        tell = !left;   // leaving: nobody is told of what this start came to any more
        Queue(ref files, () => { if (!store.Write(done) || !store.Append(done)) { Lost("the record could not be written"); } });
    }

    // Someone asked this host to leave: an update, a restart, a stop. Asked again, the last one counts; but while a stop
    // holds a fresh fence nothing else can leave, so an ask then (a restart waiting for that fence) is not its cause.
    public void Asked(string cause, string by) => Safe(() =>
    {
        if (held is { } h && Fresh(h.At)) { return; }
        held = null;
        asked = (cause, by, Now(time, run));
        lines.Add($"switch: phase {SwitchRecord.Asked} at {Stamp(asked.Value.At)} cause={cause} by={by}");
    });

    // The stop fence is held (no new delivery starts) with the commit still to come: an update's stop suspends the
    // keepers in between, so both the time and the counts are taken here. Released: the fence was given back, the stop
    // not carried out after all, so neither it nor its ask is this host's leaving.
    public void Held() => Safe(() => held ??= (Now(time, run), Had()));
    public void Released() => Safe(() => { held = null; asked = null; });

    (int Keepers, int Sessions)? Had()
    {
        try { return Counts?.Invoke(); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { return null; }
    }

    // On this process's monotonic clock, never the wall clock: a clock set back or forward moves neither age (#9293 item 1).
    bool Fresh(SwitchMark at) => Signed(at, Now(time, run)) is { } age && age <= AskedFor;

    // The departure is committed: this host has stopped accepting work. A host that never served leaves the departure it
    // found as it was (the machine has been without a host since then), and none where there was none.
    public void Closed() => Safe(() =>
    {
        if (left) { return; }
        left = true;
        if (Back(arrival) is null) { complete = true; departure = Unfinished(arrival); }
        else
        {
            Complete();
            var now = Now(time, run);
            var why = asked is { } a && Fresh(a.At) ? a : ((string Cause, string By, SwitchMark At)?)null;
            // A fence as old as a stale ask was given back long ago: this leaving is not that stop.
            var fence = held is { } h && Fresh(h.At) ? h : ((SwitchMark At, (int Keepers, int Sessions)? Had)?)null;
            var had = fence is { } taken ? taken.Had : Had();
            var leaving = new SwitchEntry { Cause = why?.Cause ?? "unknown", By = why?.By, From = version, KeepersBefore = had?.Keepers, SessionsBefore = had?.Sessions }
                .With(SwitchRecord.Closed, fence?.At ?? now);
            departure = why is { } known ? leaving.With(SwitchRecord.Asked, known.At) : leaving;
            Say(SwitchRecord.Closed, departure.Marks[SwitchRecord.Closed]);
        }
        if (departure is not null) { Save(); }
    });

    // The last thing this host does, every disposal done, while the profile is still its own: the one wait.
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
        try { Flushed.Wait(ExitWait); }
        catch (AggregateException) { }
        // The profile is the next host's once this one lets it go: a write still queued is not made over its record.
        Volatile.Write(ref ended, 1);
    }

    void Say(string phase, SwitchMark mark) => lines.Add($"switch: phase {phase} at {Stamp(mark)}");
    static string Stamp(SwitchMark mark) => mark.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    // The record as it stands when its turn comes: what this host leaves, or else what its start has come to.
    void Save() => Queue(ref files, () =>
    {
        SwitchEntry now;
        lock (gate) { now = departure ?? arrival; }
        if (!store.Write(now)) { Lost("the record could not be written"); }
    });

    void Queue(ref Task chain, Action work)
    {
        lock (chains) { chain = chain.ContinueWith(_ => { if (Volatile.Read(ref ended) == 0) { Guarded(work); } }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default); }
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
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { Lost($"{e.GetType().Name}: {e.Message}"); }
    }

    // Said once: the next start reads "?" for what was lost.
    void Lost(string why)
    {
        if (Interlocked.Exchange(ref said, 1) != 0) { return; }
        var line = $"switch: not measured: {why}";
        Queue(ref notices, () => { try { log(line); } catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { } });
    }
}
