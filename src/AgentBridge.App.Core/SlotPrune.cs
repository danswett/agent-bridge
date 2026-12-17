using System.Text.RegularExpressions;

namespace AgentBridge.App.Core;

// Pruning (update-coordinator.md): slots no pointer, rollback, fallback or bootstrap can name again are deleted. Kept are
// the active slot, the pointer's Previous (what recovery rolls back to and the stable entry falls back to, #7822) and
// the bootstrap ledger's slot (SlotMigration.Prepare pins it on every update). Best effort: it never throws, and a
// slot is retired only under the install and migration locks, with no update recorded and every image in it proven
// unused, by a rename inside slots; retired folders are deleted after the locks are let go.
public static class SlotPrune
{
    static readonly Regex SlotName = new(@"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9a-z.-]+)?-[0-9a-f]{64}\z",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    const string Retired = ".retired-";

    public static void Run(string root, Action<string> log)
    {
        try
        {
            root = Path.GetFullPath(root);
            var slots = Path.Combine(root, "slots");
            if (!SlotActivation.IsOn(root) || !Directory.Exists(slots)) { return; }
            SlotPreparation.NoLinks(slots);
            Retire(root, slots, log);
            foreach (var folder in Directory.EnumerateDirectories(slots, Retired + "*"))
            {
                try { if (!Link(folder)) { Directory.Delete(folder, recursive: true); } }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { log($"slot prune: {Path.GetFileName(folder)} is left for the next start ({e.Message})"); }
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        { log($"slot prune skipped: {e.GetType().Name}: {e.Message}"); }
    }

    static void Retire(string root, string slots, Action<string> log)
    {
        using var install = Hold(Path.Combine(root, "packages", ".velopack_lock"));
        using var migration = install is null ? null : Hold(Path.Combine(root, ".migration.lock"));
        if (migration is null) { log("slot prune skipped: an install or migration holds the lock"); return; }
        // A record that cannot be read throws: an update in an unknown state, so nothing is pruned.
        if (new UpdateTransaction(root).Read() is not null) { log("slot prune skipped: an update is recorded"); return; }
        var keep = new SlotPointer(root).Kept();
        if (keep is null) { log("slot prune skipped: no slot pointer"); return; }
        var ledger = Path.Combine(root, "stable-entry.json");
        SlotPreparation.NoLinks(ledger);
        if (File.Exists(ledger)) { keep.Add(SlotPointer.Folder(SlotMigration.Ledger(ledger))); }
        foreach (var folder in Directory.EnumerateDirectories(slots))
        {
            var name = Path.GetFileName(folder);
            if (!SlotName.IsMatch(name) || keep.Contains(name) || Link(folder)) { continue; }
            try
            {
                Unused(folder);
                Directory.Move(folder, Path.Combine(slots, Retired + Guid.NewGuid().ToString("N")));
                log($"slot prune: retired {name}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { log($"slot prune: kept {name} ({e.Message})"); }
        }
    }

    static FileStream? Hold(string gate)
    {
        SlotPreparation.NoLinks(gate);
        try { return new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    static bool Link(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    // A loaded image refuses write access, even to a handle that shares delete (SessionConsoleImage.Prune).
    static void Unused(string folder)
    {
        if (!OperatingSystem.IsWindows()) { throw new IOException("a slot is proven unused only on Windows"); }
        var pending = new Stack<string>([folder]);
        while (pending.TryPop(out var current))
        {
            foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) { throw new IOException($"it holds a link: {entry.Name}"); }
                if (entry is DirectoryInfo) { pending.Push(entry.FullName); }
                else if (entry.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    using var image = new FileStream(entry.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
                }
            }
        }
    }
}
