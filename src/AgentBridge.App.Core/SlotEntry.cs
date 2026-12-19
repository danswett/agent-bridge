using System.Runtime.ExceptionServices;

namespace AgentBridge.App.Core;

// D2 of #2869: resolves a stable entry point once, the app pinned to its last-healthy target during an update.
public static class SlotEntry
{
    public sealed class Launch : IDisposable
    {
        readonly IDisposable held;
        public string Executable { get; }
        public string Directory => Path.GetDirectoryName(Executable)!;
        public SlotPointer.Target? Target { get; }
        internal Launch(string executable, IDisposable held, SlotPointer.Target? target)
        { Executable = executable; this.held = held; Target = target; }
        public void Dispose() => held.Dispose();
    }

    // log hears each repair and fallback (#7822): a slot that fails validation is extracted again from its package, then
    // the previous slot, then legacy current, are tried; with none usable the first failure stands.
    public static Launch Resolve(string root, string entry, Action<string>? log = null) => Resolve(root, entry, null, log);

    // Launch pinning (no-restart-update-architecture.md section 5 step 2): while a transaction record exists, in any
    // phase, the app starts from its recorded last-healthy target (its previous slot, or legacy current), never the
    // pointer. Readers take no lock, so the choice is one generation-validated read: the record, then the pointer's
    // generation, lease the chosen files, then both again; if either changed, the lease is dropped and it retries.
    // Host entries follow the pointer: the switch itself starts the new slot's pair.
    internal static Launch Resolve(string root, string entry, Action? leased, Action<string>? log = null)
    {
        if (entry is not ("AgentBridge.exe" or "agent-bridge-host.exe" or "agent-bridge-hostw.exe"))
        { throw new InvalidDataException("Unknown stable entry point."); }
        root = Path.GetFullPath(root);
        var pointer = new SlotPointer(root);
        if (entry != "AgentBridge.exe") { return Current(root, pointer, entry, log); }
        var transactions = new UpdateTransaction(root);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var record = transactions.Read();
            var generation = Generation(pointer);
            var launch = record is null ? Current(root, pointer, entry, log)
                : record.Previous is { } previous ? LastHealthy(root, pointer, previous, entry, log) : Legacy(root, entry);
            try
            {
                leased?.Invoke();
                if (transactions.Read() == record && Generation(pointer) == generation) { return launch; }
            }
            catch { launch.Dispose(); throw; }
            launch.Dispose();
        }
        throw new IOException("The app's slot kept changing while it was chosen.");
    }

    // A damaged pointer reads as one stable sentinel, so its fallback (Current) is still generation-checked.
    static long? Generation(SlotPointer pointer)
    {
        try { return pointer.Generation(); }
        catch (Exception e) when (SlotPointer.Damaged(e) || e is System.Text.Json.JsonException) { return -1; }
    }

    static Launch Current(string root, SlotPointer pointer, string entry, Action<string>? log)
    {
        SlotPointer.Snapshot? snapshot;
        try { snapshot = pointer.Read(log); }
        catch (Exception e) when (SlotPointer.Damaged(e) || e is System.Text.Json.JsonException) { return LegacyFallback(root, entry, e, log); }
        return snapshot is null ? Legacy(root, entry) : Pinned(snapshot, entry);
    }

    static Launch LastHealthy(string root, SlotPointer pointer, SlotPointer.Target previous, string entry, Action<string>? log)
    {
        SlotPointer.Snapshot snapshot;
        try { snapshot = pointer.Restore(previous, log); }
        catch (Exception e) when (SlotPointer.Damaged(e)) { return LegacyFallback(root, entry, e, log); }
        return Pinned(snapshot, entry);
    }

    static Launch LegacyFallback(string root, string entry, Exception failure, Action<string>? log)
    {
        if (!File.Exists(Path.Combine(root, "current", entry))) { ExceptionDispatchInfo.Throw(failure); }
        log?.Invoke($"stable-entry fallback: no usable slot ({failure.GetType().Name}: {failure.Message}); starting legacy current\\{entry}");
        return Legacy(root, entry);
    }

    static Launch Pinned(SlotPointer.Snapshot snapshot, string entry)
    {
        try { return new(snapshot.EntryPoint(entry), snapshot, snapshot.Target); }
        catch { snapshot.Dispose(); throw; }
    }

    static Launch Legacy(string root, string entry)
    {
        var legacy = Path.Combine(root, "current", entry);
        SlotPointer.NoLinks(legacy);
        return new(legacy, new FileStream(legacy, FileMode.Open, FileAccess.Read, FileShare.Read), null);
    }

    public static string? RootForPayload(string directory)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var parent = Path.GetDirectoryName(directory);
        var root = string.Equals(Path.GetFileName(directory), "current", StringComparison.OrdinalIgnoreCase) ? parent
            : parent is not null && string.Equals(Path.GetFileName(parent), "slots", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(parent) : null;
        if (root is null) { return null; }
        SlotPointer.NoLinks(root);
        return File.Exists(Path.Combine(root, "Update.exe")) ? root : null;
    }

    // The legacy app an app running from a slot moves onto once slots are off (#8860): an older host in current\ admits only
    // current\AgentBridge.exe. Null for an app already in current\, one outside an installation, or no legacy app to run.
    public static string? LegacyAppFor(string appFolder)
    {
        if (RootForPayload(appFolder) is not { } root) { return null; }
        var current = Path.Combine(root, "current");
        if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(appFolder)), current, StringComparison.OrdinalIgnoreCase)) { return null; }
        var app = Path.Combine(current, "AgentBridge.exe");
        SlotPointer.NoLinks(app);
        return File.Exists(app) ? app : null;
    }

    public static string? StablePath(string payload, string entry)
    {
        if (entry is not ("AgentBridge.exe" or "agent-bridge-hostw.exe"))
        { throw new InvalidDataException("Unknown registered entry point."); }
        if (RootForPayload(payload) is not { } root) { return null; }
        var helper = Path.Combine(root, "agent-bridge-hostw.exe");
        SlotPointer.NoLinks(helper);
        if (!File.Exists(helper))
        {
            if (File.Exists(Path.Combine(root, "active-slot.json")))
                throw new FileNotFoundException("Stable launcher is missing after slot activation.", helper);
            return null;
        }
        var executable = Path.Combine(root, entry);
        SlotPointer.NoLinks(executable);
        return File.Exists(executable) ? executable : throw new FileNotFoundException("Stable entry is missing.", executable);
    }
}
