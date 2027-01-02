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
// send that was cut, and that host can say so: "a typed message to <session> may not have arrived". It may also have arrived
// (the worker is its own process and can outlive the host), which is why the words are "may not".
//
// Bounded and self-clearing: one small file of the sends in flight now (seldom more than one: there is one typing slot),
// removed when there are none. It never refuses a send, and holds one for WriteWithin at most: a failure is said and typed
// over. It survives the process being ended, which is the case it is for; it is not flushed to the disk, so not a power cut.
// Dark: nothing is written unless the installation is the supervisor's, because only a hand-over ends a host mid-send.
internal sealed class TypedSendMarks(string folder, Func<bool> supervisorOwns, Func<int, IEnumerable<string>> sessionsOf, TimeProvider time, Action<string> log)
{
    public const string FileName = "typed-sends-in-flight.json";
    public const int Most = 16;
    const int MostSessions = 4;
    public static readonly TimeSpan WriteWithin = TimeSpan.FromMilliseconds(250);
    // The switch file is looked at this often at most, not before every send.
    static readonly TimeSpan AskAgain = TimeSpan.FromSeconds(15);

    readonly string path = Path.Combine(folder, FileName);
    readonly Lock sync = new();
    readonly Dictionary<long, CutSend> inFlight = [];
    Task writes = Task.CompletedTask;
    CutSend[]? pending;
    TaskCompletionSource? pendingDone;
    long last, askedAt;
    bool owns, asked, writing;
    int said;

    // Tests: runs as a write begins, so one can be held; and the last write queued so far has run.
    internal Action? Writing { get; init; }
    internal Task Written { get { lock (sync) { return writes; } } }

    sealed record Marks(IReadOnlyList<CutSend?>? Sends);

    public IConsoleInjector Over(IConsoleInjector inner) => new Marked(inner, this);

    // Before the worker starts, for WriteWithin at most. A mark may land after the send has begun; End takes it out
    // whenever it lands (0, nothing was marked: not the supervisor's, or the bound is reached). Copilot on #8508: the
    // mark End waits for is its registration, not its write, so a finished send leaves the bound while a write is stalled.
    async ValueTask<Task<long>> BeginAsync(int processId)
    {
        var timeout = Task.Delay(WriteWithin, time);
        var registering = Task.Run(() => Register(processId));
        var marked = registering.ContinueWith(r => r.IsCompletedSuccessfully ? r.Result.Id : 0L, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var written = registering.ContinueWith(r => r.Result.Written, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
        try
        {
            if (await Task.WhenAny(written, timeout).ConfigureAwait(false) != written) { throw new TimeoutException(); }
            await written.ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { SayOnce($"a typed send was not marked before it began ({e.GetType().Name}); it is typed all the same"); }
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
            if (inFlight.Count >= Most) { return (0, Task.CompletedTask); }
            long id;
            inFlight[id = ++last] = new(processId, sessions, time.GetUtcNow());
            return (id, Flush());
        }
    }

    // Copilot on #8508: once the worker is known to have gone. A worker whose end is unknown keeps its mark, so a host
    // ended later still says the send may not have arrived.
    void End(Task<long> marking, Task? gone = null)
    {
        if (gone is { IsCompletedSuccessfully: false }) { _ = gone.ContinueWith(g => { if (g.IsCompletedSuccessfully) { End(marking); } }, TaskScheduler.Default); return; }
        if (!marking.IsCompleted) { _ = marking.ContinueWith(_ => End(marking), TaskScheduler.Default); return; }
        if (!marking.IsCompletedSuccessfully || marking.Result == 0) { return; }
        lock (sync) { if (inFlight.Remove(marking.Result)) { Flush(); } }
    }

    // Under sync, where it only queues. Copilot on #8508: coalesced, so a write that hangs holds back one snapshot, the
    // latest, and never a growing chain of them.
    Task Flush()
    {
        pending = [.. inFlight.Values];
        pendingDone ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!writing)
        {
            writing = true;
            _ = Task.Run(WriteAll);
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
            catch (Exception e) when (e is not OutOfMemoryException) { SayOnce($"typed sends are not being marked ({e.GetType().Name}); they are typed all the same"); }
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
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { SayOnce($"typed sends are not being marked ({e.GetType().Name}); they are typed all the same"); }
    }

    void Remove()
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    bool Owns()
    {
        lock (sync) { if (asked && time.GetElapsedTime(askedAt) < AskAgain) { return owns; } }
        bool now;
        try { now = supervisorOwns(); }
        catch (Exception e) when (e is not OutOfMemoryException) { now = false; }
        lock (sync) { (owns, asked, askedAt) = (now, true, time.GetTimestamp()); }
        return now;
    }

    void SayOnce(string message) { if (Interlocked.Exchange(ref said, 1) == 0) { Say(message); } }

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
