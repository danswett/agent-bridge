using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Local.Updates;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #8403 (epic #8397, decision D3): what a host ended in the middle of a typed send leaves for the next one.
//
// The supervisor ends the old host 3 s after asking, even while it types. A host ended like that writes nothing on its way
// out, and nothing on main records a typed send before it starts: the stop fence, its two latches and an update's 90 s wait
// exist because nothing does, and each of them is a way a stop is refused. So the mark is kept continuously instead. Every
// typed send is written to the profile BEFORE its worker is started and taken out when the worker ends, whatever it
// answered. A mark still there when the next host starts is a send that was cut, and that host says so: "a typed message to
// <session> may not have arrived". It may also have arrived (the worker is its own process and can outlive the host),
// which is why the words are "may not".
//
// Bounded and self-clearing: one small file of the sends in flight now (seldom more than one: there is one typing slot),
// removed when there are none, and read once and removed by the next host. It never blocks or refuses a send: a write is
// waited on for WriteWithin at most, and a failure is said once and typed over. It survives the process being ended, which
// is the case it is for; it is not flushed to the disk, so not a power cut.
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
    Task writes = Task.CompletedTask, saying = Task.CompletedTask;
    CutSend[]? pending;
    TaskCompletionSource? pendingDone;
    long last, askedAt;
    bool owns, asked, writing;
    int said;

    // Tests: runs as a write begins, so one can be held; and every write queued so far, late marks' removals too, has run.
    internal Action? Writing { get; init; }
    internal Task Written => Quiet();
    async Task Quiet() { for (Task all; ; await all.ConfigureAwait(false)) { lock (sync) { if (writes.IsCompleted && saying.IsCompleted) { return; } all = Task.WhenAll(writes, saying); } } }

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
        try
        {
            byte[] bytes;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                bytes = new byte[file.Length is > 0 and <= Limit ? file.Length : throw new InvalidDataException("its size")];
                file.ReadExactly(bytes);
            }
            var cut = (JsonSerializer.Deserialize<Marks>(bytes, ProtocolJson.Options)?.Sends ?? []).OfType<CutSend>().Take(Most)
                .Select(s => s with { Sessions = [.. (s.Sessions ?? []).OfType<string>().Take(MostSessions)] }).ToArray();
            foreach (var send in cut)
            {
                var who = send.Sessions.Count > 0 ? $"session {string.Join(", ", send.Sessions.Select(s => s[..Math.Min(8, s.Length)]))}" : $"the console of pid {send.Pid}";
                Say($"a typed message to {who} may not have arrived: the host before this one ended while typing it (begun {send.At.UtcDateTime:HH:mm:ss}Z)");
            }
            return cut;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return []; }
        // Copilot on #8508: a time that is not one (FormatException from UtcTimeConverter) is an unreadable mark too.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException or FormatException)
        {
            Say($"the last host's typed-send marks could not be read ({e.GetType().Name}); whether it was ended while typing is not known");
            return [];
        }
        finally { Remove(); }
    }

    // Before the worker starts, for WriteWithin at most. Copilot on #8508: the switch file's and the sessions' reads too. A mark may land after the
    // send has begun; End takes it out whenever it lands (0, nothing was marked: not the supervisor's, or the bound is reached).
    async ValueTask<Task<long>> BeginAsync(int processId)
    {
        var timeout = Task.Delay(WriteWithin, time);
        var marking = Task.Run(() => MarkAsync(processId));
        try
        {
            if (await Task.WhenAny(marking, timeout).ConfigureAwait(false) != marking) { throw new TimeoutException(); }
            await marking.ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Copilot on #8508: said off this thread, so a log that blocks cannot hold the send either.
            Track(Task.Run(() => SayOnce($"a typed send was not marked before it began ({e.GetType().Name}); it is typed all the same")));
        }
        return marking;
    }

    async Task<long> MarkAsync(int processId)
    {
        if (!Owns()) { return 0; }
        string[] sessions;
        try { sessions = [.. sessionsOf(processId).Take(MostSessions)]; }
        catch (Exception e) when (e is not OutOfMemoryException) { sessions = []; }
        long id;
        Task written;
        lock (sync)
        {
            if (inFlight.Count >= Most) { return 0; }
            inFlight[id = ++last] = new(processId, sessions, time.GetUtcNow());
            written = Flush();
        }
        await written.ConfigureAwait(false);
        return id;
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

    // Only what is still running is kept, so the chain never grows.
    void Track(Task work) { lock (sync) { saying = saying.IsCompleted ? work : Task.WhenAll(saying, work); } }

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
