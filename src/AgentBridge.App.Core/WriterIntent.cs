using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentBridge.App.Core;

// U2 of #6636 (no-restart-update-architecture.md §5 step 1, "Serialize before admission", and step 7's hung-owner
// takeover): the package-writer mutex, the durable writer intent registered before the sole helper is admitted, its
// no-handoff clearing and recovery's taking of an abandoned lock. No caller yet. Clearing after a transaction takeover
// or an acknowledged abort comes with those records.
public sealed class WriterIntent(string root, TimeProvider? time = null)
{
    public static readonly TimeSpan UpdateBudget = TimeSpan.FromSeconds(60), WriterBudget = TimeSpan.FromSeconds(5);

    public sealed record Record(int Pid, long Started, string Transaction, long Generation,
        DateTimeOffset StartedAt, DateTimeOffset UpdateDeadline, DateTimeOffset WriterDeadline);

    readonly string root = Path.GetFullPath(root);
    readonly TimeProvider time = time ?? TimeProvider.System;
    string IntentFile => Path.Combine(root, "writer-intent.json");
    string TransactionFile => Path.Combine(root, "update-txn.json");
    string BaselineFile => Path.Combine(root, "baseline-handoff.json");
    static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false };

    public sealed class PackageLock : IDisposable
    {
        readonly Mutex mutex;
        internal readonly string Root;
        internal Thread? Owner;
        internal PackageLock(Mutex mutex, string root) { this.mutex = mutex; Root = root; Owner = Thread.CurrentThread; }
        public void Dispose()
        {
            if (Owner is null) { return; }
            if (Owner != Thread.CurrentThread) { throw new InvalidOperationException("package-lock-not-held"); }
            Owner = null;
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    static readonly ConcurrentDictionary<string, Mutex> Abandoned = new();

    // Null when another writer holds it past the wait. An abandoned mutex is never used by an ordinary writer: it
    // stays held (quarantined for this process, abandoned again for the next waiter when this thread ends), so only
    // recovery, after proving its owner exited, may take it.
    public PackageLock? Lock(TimeSpan wait)
    {
        var name = MutexName(root);
        if (Abandoned.ContainsKey(name)) { throw new InvalidOperationException("package-lock-abandoned"); }
        var mutex = new Mutex(false, name);
        try
        {
            if (!mutex.WaitOne(wait)) { mutex.Dispose(); return null; }
        }
        catch (AbandonedMutexException)
        {
            Abandoned[name] = mutex;
            throw new InvalidOperationException("package-lock-abandoned");
        }
        catch { mutex.Dispose(); throw; }
        return new(mutex, root);
    }

    internal static string MutexName(string root) => @"Local\AgentBridgePackageWriter-"
        + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root).TrimEnd('\\', '/').ToUpperInvariant())))[..16];

    // Whether a process with this id and start time (UTC ticks) may still be running: false only when that is
    // proven (no such process, or the id now belongs to a later one); unreadable reads as running.
    public static bool Alive(int pid, long started)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? false : process.StartTime.ToUniversalTime().Ticks <= started;
        }
        catch (ArgumentException) { return false; }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException) { return true; }
    }

    // Recovery's lock (§5 step 7): as Lock, but an abandoned mutex is taken when the registered helper, the only
    // writer an intent admits, has provably exited. Anything less (no readable intent, a helper that may still run)
    // leaves it quarantined as Lock does.
    public PackageLock? Recover(TimeSpan wait, Func<int, long, bool>? alive = null)
    {
        alive ??= Alive;
        var name = MutexName(root);
        if (Abandoned.ContainsKey(name)) { throw new InvalidOperationException("package-lock-abandoned"); }
        var mutex = new Mutex(false, name);
        try
        {
            if (!mutex.WaitOne(wait)) { mutex.Dispose(); return null; }
        }
        catch (AbandonedMutexException)
        {
            bool gone;
            try { gone = Read() is { } record && !alive(record.Pid, record.Started); }
            catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) { gone = false; }
            if (!gone)
            {
                Abandoned[name] = mutex;
                throw new InvalidOperationException("package-lock-abandoned");
            }
        }
        catch { mutex.Dispose(); throw; }
        return new(mutex, root);
    }

    // Under the package lock, no-handoff reconciliation: the intent goes only when it is still the one expected (a
    // newer one is never cleared), its helper has provably exited, and no handoff began (neither a transaction record
    // nor a baseline handoff exists). Otherwise why not, and nothing changes.
    public string? Clear(PackageLock held, Record expected, Func<int, long, bool>? alive = null)
    {
        Held(held);
        alive ??= Alive;
        Record? record;
        try { record = Read(); }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        { return "writer-intent-unreadable"; }
        if (record is null) { return "no-writer-intent"; }
        if (record != expected) { return "writer-intent-changed"; }
        if (alive(record.Pid, record.Started)) { return "helper-still-running"; }
        SlotPointer.NoLinks(TransactionFile);
        SlotPointer.NoLinks(BaselineFile);
        if (Exists(TransactionFile) || Exists(BaselineFile)) { return "custody-pending"; }
        File.Delete(IntentFile);
        return null;
    }

    // Under the package lock: refuse invalid gates, an existing intent (deadlines are never renewed) or a pending
    // transaction, then publish the intent durably. The caller unlocks and only then admits the helper.
    public Record Register(PackageLock held, int pid, long started, string transaction, long generation, Func<string?> gates)
    {
        Held(held);
        Record At(DateTimeOffset now) => new(pid, started, transaction, generation, now, now + UpdateBudget, now + WriterBudget);
        Check(At(time.GetUtcNow()));
        SlotPointer.NoLinks(IntentFile);
        SlotPointer.NoLinks(TransactionFile);
        if (Exists(IntentFile)) { throw new InvalidOperationException("writer-intent-exists"); }
        if (Exists(TransactionFile)) { throw new InvalidOperationException("transaction-pending"); }
        // No ready watchdog, no helper admission (section 5 step 1).
        if (new UpdateObserver(root).Refusal() is { } notReady) { throw new InvalidOperationException(notReady); }
        if (gates() is { } refusal) { throw new InvalidOperationException(refusal); }
        // The deadlines start once every check has passed, so the checks never spend the helper's budget.
        var record = At(time.GetUtcNow());
        Check(record);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        var staging = Path.Combine(root, ".writer-intent-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(flushToDisk: true); }
            File.Move(staging, IntentFile, overwrite: false);
        }
        finally { File.Delete(staging); }
        return record;
    }

    public Record? Read()
    {
        SlotPointer.NoLinks(IntentFile);
        byte[] bytes;
        try
        {
            using var file = new FileStream(IntentFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > 4096) { throw new InvalidDataException("Invalid writer intent size."); }
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        var record = JsonSerializer.Deserialize<Record>(bytes, Json) ?? throw new InvalidDataException("Empty writer intent.");
        Check(record);
        return record;
    }

    // Null admits the helper's lock request; anything else is why it is refused. A request is admitted only
    // against a durable intent naming that helper, transaction and generation, before the writer deadline, and only
    // while a watchdog is ready.
    public string? AdmitLock(int pid, long started, string transaction, long generation)
    {
        if (new UpdateObserver(root).Refusal() is { } notReady) { return notReady; }
        Record? record;
        try { record = Read(); }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        { return "writer-intent-unreadable"; }
        if (record is null) { return "no-writer-intent"; }
        if (record.Pid != pid || record.Started != started || record.Transaction != transaction || record.Generation != generation)
        { return "writer-intent-mismatch"; }
        return time.GetUtcNow() < record.WriterDeadline ? null : "writer-deadline-passed";
    }

    // Stagers recheck under the lock before extraction and yield while an intent (readable or not) or a pending
    // transaction exists, including after the observer died.
    public bool StagerMustYield(PackageLock held)
    {
        Held(held);
        SlotPointer.NoLinks(IntentFile);
        SlotPointer.NoLinks(TransactionFile);
        return Exists(IntentFile) || Exists(TransactionFile);
    }

    void Held(PackageLock held)
    {
        if (held.Owner != Thread.CurrentThread || !string.Equals(held.Root, root, StringComparison.OrdinalIgnoreCase))
        { throw new InvalidOperationException("package-lock-not-held"); }
    }

    static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    static void Check(Record record)
    {
        if (record.StartedAt > DateTimeOffset.MaxValue - UpdateBudget || record.Pid <= 0 || record.Started <= 0 || record.Generation <= 0
            || record.Transaction is null || !Regex.IsMatch(record.Transaction, @"\A[0-9a-f]{32}\z")
            || record.StartedAt.Offset != TimeSpan.Zero
            || record.UpdateDeadline != record.StartedAt + UpdateBudget || record.WriterDeadline != record.StartedAt + WriterBudget)
        { throw new InvalidDataException("Invalid writer intent."); }
    }
}
