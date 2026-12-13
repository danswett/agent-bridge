using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.App.Core;

// U2 of #6636 (no-restart-update-architecture.md section 5 step 1, "Gates"): the per-user root observer singleton and
// the readiness of its native watchdog. Before any committer-helper admission or helper lock request, a watchdog must
// be ready: it holds the observer's handle and relaunches it within 2 s of its death. A replacement observer takes the
// singleton its predecessor abandoned and reconciles with the original deadlines. Observer abort and recovery never
// wait on readiness. No caller yet.
public sealed class UpdateObserver(string root)
{
    public sealed record Identity(int Pid, long Started);
    public sealed record Readiness(Identity Watchdog, Identity Observer);

    readonly string root = Path.GetFullPath(root);
    string ReadyFile => Path.Combine(root, "watchdog-ready.json");
    static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
    };

    public sealed class Singleton : IDisposable
    {
        readonly Mutex mutex;
        Thread? owner = Thread.CurrentThread;
        // Whether the previous observer died holding it: this one reconciles what it left.
        public bool TookOver { get; }
        internal Singleton(Mutex mutex, bool tookOver) { this.mutex = mutex; TookOver = tookOver; }
        public void Dispose()
        {
            if (owner is null) { return; }
            if (owner != Thread.CurrentThread) { throw new InvalidOperationException("observer-singleton-not-held"); }
            owner = null;
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    // Null while another observer holds it past the wait. The OS abandons the singleton only when its holder's thread
    // or process has ended, so the replacement takes it.
    public Singleton? Take(TimeSpan wait)
    {
        var mutex = new Mutex(false, MutexName(root));
        try { return mutex.WaitOne(wait) ? new(mutex, false) : Dispose(mutex); }
        catch (AbandonedMutexException) { return new(mutex, true); }
        catch { mutex.Dispose(); throw; }
        static Singleton? Dispose(Mutex mutex) { mutex.Dispose(); return null; }
    }

    internal static string MutexName(string root) => @"Local\AgentBridgeUpdateObserver-"
        + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root).TrimEnd('\\', '/').ToUpperInvariant())))[..16];

    // The watchdog, holding the observer's handle, says so (again for each observer it relaunches).
    public void Ready(Identity watchdog, Identity observer)
    {
        var readiness = new Readiness(watchdog, observer);
        Check(readiness);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(readiness, Json);
        var staging = Path.Combine(root, ".watchdog-ready-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(flushToDisk: true); }
            SlotPointer.NoLinks(ReadyFile);
            File.Move(staging, ReadyFile, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    // A watchdog that stops watching withdraws only its own readiness.
    public void Withdraw(Identity watchdog)
    {
        try { if (Read()?.Watchdog != watchdog) { return; } }
        catch (Exception e) when (e is InvalidDataException or JsonException) { return; }
        File.Delete(ReadyFile);
    }

    // Null admits a helper; anything else is why not: readiness must be readable and name a watchdog and an observer
    // both still running (proven by pid and start time).
    public string? Refusal(Func<int, long, bool>? alive = null)
    {
        alive ??= WriterIntent.Alive;
        Readiness? readiness;
        try { readiness = Read(); }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        { return "watchdog-readiness-unreadable"; }
        if (readiness is null) { return "watchdog-not-ready"; }
        if (!alive(readiness.Watchdog.Pid, readiness.Watchdog.Started)) { return "watchdog-gone"; }
        return alive(readiness.Observer.Pid, readiness.Observer.Started) ? null : "observer-gone";
    }

    public Readiness? Read()
    {
        SlotPointer.NoLinks(ReadyFile);
        byte[] bytes;
        try
        {
            using var file = new FileStream(ReadyFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > 1024) { throw new InvalidDataException("Invalid watchdog readiness size."); }
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        var readiness = JsonSerializer.Deserialize<Readiness>(bytes, Json) ?? throw new InvalidDataException("Empty watchdog readiness.");
        Check(readiness);
        return readiness;
    }

    static void Check(Readiness readiness)
    {
        if (readiness.Watchdog is not { Pid: > 0, Started: > 0 } || readiness.Observer is not { Pid: > 0, Started: > 0 })
        { throw new InvalidDataException("Invalid watchdog readiness."); }
    }
}

public interface IObservedProcess : IDisposable
{
    UpdateObserver.Identity Identity { get; }
    Task WaitForExitAsync(CancellationToken cancel);
}

// The native watchdog's loop: start the observer, say it is ready while holding its handle, and on its exit start
// the next one at once (well inside the 2 s budget). It starts no host. Stopping withdraws its readiness.
public static class UpdateWatchdog
{
    public static async Task WatchAsync(UpdateObserver observer, UpdateObserver.Identity self,
        Func<IObservedProcess> start, CancellationToken cancel)
    {
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                using var process = start();
                observer.Ready(self, process.Identity);
                try { await process.WaitForExitAsync(cancel).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
            }
        }
        finally { observer.Withdraw(self); }
    }
}
