using AgentBridge.Host.Delivery.Staging;
using System.Security.Cryptography;

namespace AgentBridge.Host.Lite;

internal sealed class PriorityRun : IDisposable
{
    internal const long MaxBytes = 4L * 1024 * 1024;
    const int Headroom = 8192;
    static readonly HashSet<string> Names = new(StringComparer.Ordinal)
        { "delivery.key", "delivery.key.lock", "delivery.jsonl", "delivery.head", "delivery.head.tmp", "active.lock", "retiring" };
    readonly FileStream active;
    internal DeliveryJournal Journal { get; }
    static FileStream Lock(string root, Action<TimeSpan>? wait)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return new(Path.Combine(root, "runs.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33 && attempt < 1199)
            { (wait ?? Thread.Sleep)(TimeSpan.FromMilliseconds(25)); }
        }
    }
    static long Used(string root) => new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

    internal PriorityRun(string folder, DeliveryJournal delivery, Action<string> log, TimeProvider time, Action<TimeSpan>? waitForLock = null)
    {
        if (!OperatingSystem.IsWindows()) { throw new PlatformNotSupportedException("Priority run evidence requires DPAPI."); }
        var root = PrivateFolder.Ensure(Path.Combine(folder, "priority"), "the priority journal folder", "priority is refused");
        using var held = Lock(root, waitForLock);
        foreach (var run in Directory.GetDirectories(root))
        {
            try
            {
                if (!Guid.TryParseExact(Path.GetFileName(run), "N", out _) ||
                    (File.GetAttributes(run) & FileAttributes.ReparsePoint) != 0 ||
                    Directory.GetDirectories(run).Length != 0 ||
                    Directory.GetFiles(run).Any(f => !Names.Contains(Path.GetFileName(f)))) { continue; }
                using (var lease = new FileStream(Path.Combine(run, "active.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    var marker = Path.Combine(run, "retiring");
                    var binding = System.Text.Encoding.UTF8.GetBytes("agent-bridge retired priority v1:" + Path.GetFileName(run));
                    if (File.Exists(marker))
                    {
                        if (!CryptographicOperations.FixedTimeEquals(binding,
                            ProtectedData.Unprotect(File.ReadAllBytes(marker), null, DataProtectionScope.CurrentUser)))
                        { throw new InvalidDataException("Priority retirement marker does not match its run."); }
                    }
                    else
                    {
                        if (Directory.GetFiles(run).Any(f => Path.GetFileName(f) != "active.lock"))
                        {
                            if (!File.Exists(Path.Combine(run, "delivery.key"))) { continue; }
                            using var previous = new DeliveryJournal(Path.Combine(run, "diagnostics-journal.jsonl"), log, time, null, readOnly: true);
                            if (!previous.RetiredPrioritySettled(delivery)) { continue; }
                        }
                        using var commit = PrivateFolder.CreateNew(marker);
                        commit.Write(ProtectedData.Protect(binding, null, DataProtectionScope.CurrentUser)); commit.Flush(true);
                    }
                    foreach (var file in Directory.GetFiles(run).Where(f => Path.GetFileName(f) is not ("active.lock" or "retiring"))) { File.Delete(file); }
                    File.Delete(marker);
                }
                File.Delete(Path.Combine(run, "active.lock"));
                Directory.Delete(run);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or
                System.Text.Json.JsonException or FormatException or InvalidDataException or InvalidOperationException or ArgumentException or
                OverflowException or IndexOutOfRangeException or KeyNotFoundException or NullReferenceException)
            { log($"priority run retained: evidence is active, unreadable or unsettled ({e.GetType().Name})"); }
        }
        if (Directory.GetDirectories(root).Length >= 128 || Used(root) > MaxBytes - Headroom)
        {
            log("priority journal quota is full; lane delivery is refused without deleting protected evidence");
            throw new IOException("the aggregate priority journal quota is full");
        }
        var current = PrivateFolder.Ensure(Path.Combine(root, Guid.NewGuid().ToString("N")), "the priority run folder", "priority is refused");
        active = new(Path.Combine(current, "active.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Journal = new(Path.Combine(current, "diagnostics-journal.jsonl"), log, time, bytes =>
            {
                using var writing = Lock(root, waitForLock);
                if (Used(root) > MaxBytes - Headroom - bytes.Length - 1) { throw new IOException("the aggregate priority journal quota is full"); }
                DeliveryJournal.Append(Path.Combine(current, "delivery.jsonl"), bytes);
            }, readOnly: false);
        }
        catch { active.Dispose(); throw; }
    }

    public void Dispose() => active.Dispose();
}
