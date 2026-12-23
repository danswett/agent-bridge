using System.ComponentModel;
using System.Diagnostics;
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
    // Profile: the one the watchdog's observer serves (ObserverMode binds it); null from a watchdog that named none.
    public sealed record Readiness(Identity Watchdog, Identity Observer, string? Profile = null);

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
        // Whether the previous observer died holding it, as Windows reports (the root observer's platform; elsewhere a
        // thread's end may not be reported, so this can be false). A hint only: startup reconciliation runs regardless.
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

    // The per-user watchdog singleton, as the observer's: one watchdog keeps one observer; a second leaves at once.
    public Singleton? TakeWatchdog(TimeSpan wait)
    {
        var mutex = new Mutex(false, @"Local\AgentBridgeUpdateWatchdog-" + MutexName(root)[@"Local\AgentBridgeUpdateObserver-".Length..]);
        try { return mutex.WaitOne(wait) ? new(mutex, false) : Dispose(mutex); }
        catch (AbandonedMutexException) { return new(mutex, true); }
        catch { mutex.Dispose(); throw; }
        static Singleton? Dispose(Mutex mutex) { mutex.Dispose(); return null; }
    }

    internal static string MutexName(string root) => @"Local\AgentBridgeUpdateObserver-"
        + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root).TrimEnd('\\', '/').ToUpperInvariant())))[..16];

    // The watchdog, holding the observer's handle, says so (again for each observer it relaunches).
    public void Ready(Identity watchdog, Identity observer, string? profile = null)
    {
        var readiness = new Readiness(watchdog, observer, profile);
        Check(readiness);
        using var gate = Gate();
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
        using var gate = Gate();
        try { if (Read()?.Watchdog != watchdog) { return; } }
        catch (Exception e) when (e is InvalidDataException or JsonException) { return; }
        File.Delete(ReadyFile);
    }

    // Publication and withdrawal take turns, so a watchdog never withdraws a record another one just published.
    FileStream Gate()
    {
        var path = Path.Combine(root, ".watchdog-ready.lock");
        SlotPointer.NoLinks(path);
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 40) { Thread.Sleep(50); }
        }
    }

    // Positive proof that this very process runs: same pid and exact start time. Unreadable is not running.
    public static bool Running(int pid, long started)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == started;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException) { return false; }
    }

    // Null admits a helper; anything else is why not: readiness must be readable and name a watchdog and an observer
    // both proven running and, when a profile is asked for, serving that profile.
    public string? Refusal(Func<int, long, bool>? alive = null, string? profile = null)
    {
        alive ??= Running;
        Readiness? readiness;
        try { readiness = Read(); }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        { return "watchdog-readiness-unreadable"; }
        if (readiness is null) { return "watchdog-not-ready"; }
        if (!alive(readiness.Watchdog.Pid, readiness.Watchdog.Started)) { return "watchdog-gone"; }
        if (!alive(readiness.Observer.Pid, readiness.Observer.Started)) { return "observer-gone"; }
        return profile is not null && readiness.Profile != profile ? ProfileMismatch : null;
    }

    public const string ProfileMismatch = "observer-profile-mismatch";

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
