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
}

public sealed class SwitchFile(string path) : ISwitchStore
{
    public SwitchEntry? Read() => SwitchRecord.Read(path);
    public bool Write(SwitchEntry entry) => SwitchRecord.Write(path, entry);
    public bool Append(SwitchEntry entry) => SwitchRecord.Append(path, entry);
}

// #8398: the host's own record of every stop and start, beside the supervisor's of the switches it makes (a restart
// from Settings, a stop, a crash are the host's alone). As it starts it completes the departure the last host left, or
// begins an unmeasured one. A call notes the time and returns: the record is read and written, and every line logged, on
// the pool behind the caller, never under this object's lock. A store that blocks or fails costs the measurement only.
public sealed class HostSwitch
{
    // How long the keepers connected before have to register again before the count is taken as it stands.
    public static readonly TimeSpan KeeperWindow = TimeSpan.FromSeconds(60);

    readonly Lock gate = new(), chains = new();
    readonly ISwitchStore store;
    readonly string version, run;
    readonly Action<string> log;
    readonly TimeProvider time;
    readonly Func<TimeSpan, CancellationToken, Task> window;
    readonly HashSet<Guid> keepers = [];
    readonly List<string> lines = [];   // said under the gate, logged behind it
    bool tell, complete;
    int said;
    SwitchEntry arrival;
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
    // Everything asked for so far has been tried. Taken under the gate as well, so a completion that published Done has
    // queued its write and its line before this is read (#9222 item 1).
    public Task Flushed { get { lock (gate) { lock (chains) { return Task.WhenAll(files, notices); } } } }

    // The departure the last host left, read behind the caller and joined to this start; too late once the line is written.
    void Load()
    {
        var found = Unfinished(store.Read());
        if (found is null) { return; }
        lock (gate)
        {
            if (Back(arrival) is not null && complete) { return; }
            arrival = arrival with
            {
                Cause = found.Cause, By = found.By, From = found.From, KeepersBefore = found.KeepersBefore, SessionsBefore = found.SessionsBefore,
                Marks = found.Marks.Concat(arrival.Marks).ToDictionary(m => m.Key, m => m.Value),
            };
            // Read after this host was back, it changes what whoever shows the view reads, so they are told (#9222 item 2).
            tell |= Back(arrival) is not null;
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
        tell = true;
        Queue(ref files, () => { if (!store.Write(done) || !store.Append(done)) { Lost("the record could not be written"); } });
    }

    void Say(string phase, SwitchMark mark) => lines.Add($"switch: phase {phase} at {Stamp(mark)}");
    static string Stamp(SwitchMark mark) => mark.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    // The record as it stands when its turn comes: what this host's start has come to.
    void Save() => Queue(ref files, () =>
    {
        SwitchEntry now;
        lock (gate) { now = arrival; }
        if (!store.Write(now)) { Lost("the record could not be written"); }
    });

    void Queue(ref Task chain, Action work)
    {
        lock (chains) { chain = chain.ContinueWith(_ => Guarded(work), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default); }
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
