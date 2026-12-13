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

    public static Launch Resolve(string root, string entry) => Resolve(root, entry, null);

    // Launch pinning (no-restart-update-architecture.md section 5 step 2): while a transaction record exists, in any
    // phase, the app starts from its recorded last-healthy target (its previous slot, or legacy current), never the
    // pointer. Readers take no lock, so the choice is one generation-validated read: the record, then the pointer's
    // generation, lease the chosen files, then both again; if either changed, the lease is dropped and it retries.
    // Host entries follow the pointer: the switch itself starts the new slot's pair.
    internal static Launch Resolve(string root, string entry, Action? leased)
    {
        if (entry is not ("AgentBridge.exe" or "agent-bridge-host.exe" or "agent-bridge-hostw.exe"))
        { throw new InvalidDataException("Unknown stable entry point."); }
        root = Path.GetFullPath(root);
        var pointer = new SlotPointer(root);
        if (entry != "AgentBridge.exe") { return Current(root, pointer, entry); }
        var transactions = new UpdateTransaction(root);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var record = transactions.Read();
            var generation = pointer.Generation();
            var launch = record is null ? Current(root, pointer, entry)
                : record.Previous is { } previous ? Pinned(pointer.Pin(previous), entry) : Legacy(root, entry);
            try
            {
                leased?.Invoke();
                if (transactions.Read() == record && pointer.Generation() == generation) { return launch; }
            }
            catch { launch.Dispose(); throw; }
            launch.Dispose();
        }
        throw new IOException("The app's slot kept changing while it was chosen.");
    }

    static Launch Current(string root, SlotPointer pointer, string entry) =>
        pointer.Read() is { } snapshot ? Pinned(snapshot, entry) : Legacy(root, entry);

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
