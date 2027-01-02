using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Local.Updates;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #8403 (epic #8397, decision D3): what a host ended in the middle of a typed send leaves for the next one.
//
// The supervisor ends the old host 3 s after asking it to hand over (HostSwitcher.HandOver), even while it types. A host
// ended like that writes nothing on its way out, and nothing on main records a typed send before it starts: the stop
// fence, its two latches and an update's 90 s wait exist because nothing does, and each of them is a way a stop is
// refused. So the mark is kept continuously instead. Every typed send is written to the profile BEFORE its worker is
// started and taken out when the worker ends, whatever it answered. A mark still there when the next host starts is a
// send that was cut, and that host says so: "a typed message to <session> may not have arrived". It may also have arrived
// (the worker is its own process and can outlive the host), which is why the words are "may not".
//
// Bounded and self-clearing: one small file of the sends in flight now (seldom more than one: there is one typing slot),
// removed when there are none, and read once and removed by the next host. It never refuses a send, and holds one for
// WriteWithin at most: each kind of failure is said once and typed over, and a read or a log that hangs holds nothing. It survives
// the process being ended, which is the case it is for; it is not flushed to the disk, so not a power cut.
// Dark: nothing is written unless the installation is the supervisor's, because only a hand-over ends a host mid-send.
internal sealed class TypedSendMarks(string folder, Func<bool> supervisorOwns, Func<int, IEnumerable<string>> sessionsOf, TimeProvider time, Action<string> log)
{
    public const string FileName = "typed-sends-in-flight.json";
    public const int Most = 16;
    const int MostSessions = 4;
    const int Limit = 16 * 1024;
    public static readonly TimeSpan WriteWithin = TimeSpan.FromMilliseconds(250);
    // The switch file is looked at this often at most, not before every send.
    static readonly TimeSpan AskAgain = TimeSpan.FromSeconds(15);

    readonly string path = Path.Combine(folder, FileName);
    readonly Lock sync = new();
    readonly Dictionary<long, CutSend> inFlight = [];
    Task<IReadOnlyList<CutSend>>? previous;
    Task writes = Task.CompletedTask;
    // Copilot on #8508: each task still running, taken out as it ends, so a log that hangs holds one entry, not a chain.
    readonly HashSet<Task> tracked = [];
    CutSend[]? pending;
    TaskCompletionSource? pendingDone;
    long last, askedAt;
    bool owns, asked, writing, refreshing;
    int probing;
    // Q43: each reason is said once in a host's life, so one said does not silence a different one later.
    readonly HashSet<string> said = [];

    // Tests: runs as a write begins, so one can be held; and every write queued so far, late marks' removals too, has run.
    internal Action? Writing { get; init; }
    internal Task Written => Quiet();
    internal int Outstanding { get { lock (sync) { return tracked.Count(t => !t.IsCompleted); } } }
    async Task Quiet()
    {
        for (Task all; ; await all.ConfigureAwait(false))
        {
            lock (sync) { if (writes.IsCompleted && tracked.All(t => t.IsCompleted)) { return; } all = Task.WhenAll([writes, .. tracked]); }
        }
    }

    sealed record Marks(IReadOnlyList<CutSend?>? Sends);

    public IConsoleInjector Over(IConsoleInjector inner) => new Marked(inner, this);

    // What the host before this one left marked. Read once, off the caller's thread, and always before this host's first
    // write, which would replace it; then the file is removed, so nothing holds a mark after the host that reported it.
    public Task<IReadOnlyList<CutSend>> Previous()
    {
        lock (sync) { return PreviousLocked(); }
    }

    Task<IReadOnlyList<CutSend>> PreviousLocked()
    {
        if (previous is null) { writes = previous = Task.Run(ReadPrevious); }
        return previous;
    }

    IReadOnlyList<CutSend> ReadPrevious()
    {
        List<string> lines = [];
        CutSend[] cut = [];
        try
        {
            byte[] bytes;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                bytes = new byte[file.Length is > 0 and <= Limit ? file.Length : throw new InvalidDataException("its size")];
                file.ReadExactly(bytes);
            }
            cut = (JsonSerializer.Deserialize<Marks>(bytes, ProtocolJson.Options)?.Sends ?? []).OfType<CutSend>().Take(Most)
                .Select(s => s with { Sessions = [.. (s.Sessions ?? []).OfType<string>().Take(MostSessions)] }).ToArray();
            foreach (var send in cut)
            {
                var who = send.Sessions.Count > 0 ? $"session {string.Join(", ", send.Sessions.Select(s => s[..Math.Min(8, s.Length)]))}" : $"the console of pid {send.Pid}";
                var begun = send.At is { } at ? $"{at.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z" : "at a time not known";
                lines.Add($"a typed message to {who} may not have arrived: the host before this one ended while typing it (begun {begun})");
            }
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        // Copilot on #8508: a time that is not one (FormatException from UtcTimeConverter) is an unreadable mark too.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException or FormatException
            or ArgumentException or InvalidOperationException)
        {
            lines.Add($"the last host's typed-send marks could not be read ({e.GetType().Name}); whether it was ended while typing is not known");
        }
        finally { Remove(); }
        // Copilot on #10798: said off the read, so a log that hangs keeps neither the file nor this host's first write waiting.
        if (lines.Count > 0) { Track(Task.Run(() => lines.ForEach(Say))); }
        return cut;
    }

    // Before the worker starts, for WriteWithin at most, the switch file's and the sessions' reads included (Copilot on #8508).
    // A mark may land after the send has begun; End takes it out whenever it lands (0, nothing was marked: not the
    // supervisor's, or the bound is reached).
    // Copilot on #8508: the mark that End waits for is its registration, not its write, so a finished send leaves the bound
    // while a write is stalled; and at most Most reads are outstanding, so a read that hangs costs a bounded number of
    // threads, and a send past them is typed unmarked at once.
    async ValueTask<Task<long>> BeginAsync(int processId)
    {
        if (Interlocked.Increment(ref probing) > Most)
        {
            Interlocked.Decrement(ref probing);
            SayLater("held", "a typed send was not marked before it began (its reads are held); it is typed all the same");
            return Task.FromResult(0L);
        }
        var timeout = Task.Delay(WriteWithin, time);
        var registering = Task.Run(() => { try { return Register(processId); } finally { Interlocked.Decrement(ref probing); } });
        var marked = registering.ContinueWith(r => r.IsCompletedSuccessfully ? r.Result.Id : 0L, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var written = registering.ContinueWith(r => r.Result.Written, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
        try
        {
            if (await Task.WhenAny(written, timeout).ConfigureAwait(false) != written) { throw new TimeoutException(); }
            await written.ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Copilot on #8508: said off this thread, so a log that blocks cannot hold the send either.
            SayLater("late " + e.GetType().Name, $"a typed send was not marked before it began ({e.GetType().Name}); it is typed all the same");
        }
        return marked;
    }

    (long Id, Task Written) Register(int processId)
    {
        if (!Owns()) { return (0, Task.CompletedTask); }
        string[] sessions;
        try { sessions = [.. sessionsOf(processId).Take(MostSessions)]; }
        catch (Exception e) when (e is not OutOfMemoryException) { sessions = []; }
        lock (sync)
        {
            if (inFlight.Count < Most)
            {
                long id;
                inFlight[id = ++last] = new(processId, sessions, time.GetUtcNow());
                return (id, Flush());
            }
        }
        // Q43: the bound reached is said, off this read's thread.
        SayLater("full", $"{Most} typed sends are already marked; this one is typed unmarked");
        return (0, Task.CompletedTask);
    }

    // Copilot on #8508: once the worker is known to have gone. A worker whose end is unknown keeps its mark, so a host
    // ended later still says the send may not have arrived.
    void End(Task<long> marking, Task? gone = null)
    {
        if (gone is { IsCompletedSuccessfully: false }) { _ = gone.ContinueWith(g => { if (g.IsCompletedSuccessfully) { End(marking); } }, TaskScheduler.Default); return; }
        if (!marking.IsCompleted) { Track(marking.ContinueWith(_ => End(marking), TaskScheduler.Default)); return; }
        if (!marking.IsCompletedSuccessfully || marking.Result == 0) { return; }
        lock (sync) { if (inFlight.Remove(marking.Result)) { Flush(); } }
    }

    // Under sync, where it only queues. Copilot on #8508: coalesced, so a write that hangs holds back one snapshot, the
    // latest, and never a growing chain of them; a write starts only after the last host's marks are read.
    Task Flush()
    {
        _ = PreviousLocked();
        pending = [.. inFlight.Values];
        pendingDone ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!writing)
        {
            writing = true;
            _ = previous!.ContinueWith(_ => WriteAll(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
        return writes = pendingDone.Task;
    }

    void WriteAll()
    {
        while (true)
        {
            CutSend[] now;
            TaskCompletionSource done;
            lock (sync)
            {
                if (pending is null) { writing = false; return; }
                (now, done, pending, pendingDone) = (pending, pendingDone!, null, null);
            }
            try { Write(now); }
            catch (Exception e) when (e is not OutOfMemoryException) { SayLater("write " + e.GetType().Name, $"typed sends are not being marked ({e.GetType().Name}); they are typed all the same"); }
            finally { done.TrySetResult(); }
        }
    }

    void Write(CutSend[] now)
    {
        try
        {
            Writing?.Invoke();
            if (now.Length == 0) { Remove(); return; }
            // Whole or not at all: a host ended between these two lines leaves the file as it was.
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(new Marks(now), ProtocolJson.Options));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { SayLater("write " + e.GetType().Name, $"typed sends are not being marked ({e.GetType().Name}); they are typed all the same"); }
    }

    void Remove()
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    // Copilot on #8508: one read of the switch file at a time; while it runs, sends go by the last answer (unmarked if
    // there is none yet), so a read that hangs is one blocked thread, not one per send.
    bool Owns()
    {
        lock (sync)
        {
            if (refreshing || (asked && time.GetElapsedTime(askedAt) < AskAgain)) { return owns; }
            refreshing = true;
        }
        bool now;
        try { now = supervisorOwns(); }
        catch (Exception e) when (e is not OutOfMemoryException) { now = false; }
        lock (sync) { (owns, asked, askedAt, refreshing) = (now, true, time.GetTimestamp(), false); }
        return now;
    }

    void Track(Task work)
    {
        lock (sync) { if (work.IsCompleted) { return; } tracked.Add(work); }
        _ = work.ContinueWith(w => { lock (sync) { tracked.Remove(w); } }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // Nothing is started for a reason already said.
    // Copilot on #10798: every reason, a failed write's included, is said off the caller, so a log that hangs holds nothing.
    void SayLater(string reason, string message)
    {
        // Reserved before the task is queued (Copilot on #10798), so a burst queues one task per reason, not one per call.
        lock (sync) { if (!said.Add(reason)) { return; } }
        Track(Task.Run(() => Say(message)));
    }

    void Say(string message)
    {
        try { log(message); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    // Only a send is marked: a screen read or a resize types nothing, so ending the host in one loses nothing.
    sealed class Marked(IConsoleInjector inner, TypedSendMarks marks) : IConsoleInjector
    {
        public async Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            var mark = await marks.BeginAsync(processId).ConfigureAwait(false);
            // Q43: cancelled while marking, no worker starts and the mark goes; failed as WorkerInjector fails a pre-start cancel.
            if (cancellationToken.IsCancellationRequested) { marks.End(mark); throw new InjectorWorkerException(new OperationCanceledException(cancellationToken), Task.CompletedTask); }
            InjectionResult result;
            try { result = await inner.InjectAsync(processId, plan, cancellationToken).ConfigureAwait(false); }
            catch (InjectorWorkerException e) { marks.End(mark, e.Exited); throw; } // any other: whether a worker types on is not known
            marks.End(mark);
            return result;
        }

        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) => inner.ReadScreenAsync(processId, cancellationToken);

        public Task<ConsoleWidth> WidenAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default) =>
            inner.WidenAsync(processId, createdAt, columns, cancellationToken);

        public Task<ConsoleWidth> SizeForLaunchAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default) =>
            inner.SizeForLaunchAsync(processId, createdAt, columns, cancellationToken);
    }
}
