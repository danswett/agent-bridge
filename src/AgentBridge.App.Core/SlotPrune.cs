using System.Text.RegularExpressions;

namespace AgentBridge.App.Core;

// Pruning (update-coordinator.md): slots no pointer, rollback, fallback or bootstrap can name again are deleted. Kept are
// the active slot, the pointer's Previous (what recovery rolls back to and the stable entry falls back to, #7822) and
// the bootstrap ledger's slot (SlotMigration.Prepare pins it on every update). Best effort: it never throws, and a
// slot is retired only under the install and migration locks, with no update recorded and every image in it proven
// unused, by a rename inside slots; retired folders are deleted after the locks are let go. Also kept: every slot an
// agent's MCP registration still runs (SlotPins): Claude's and Codex's are written only at setup, so they can name a slot
// long gone from the pointer. Nothing is pruned until a host has pinned once.
public static class SlotPrune
{
    static readonly Regex SlotName = new(@"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9a-z.-]+)?-[0-9a-f]{64}\z",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    const string Retired = ".retired-";
    const string Pruning = ".pruning-";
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
        if (!File.Exists(ledger)) { log("slot prune skipped: no bootstrap ledger"); return; }
        keep.Add(SlotPointer.Folder(SlotMigration.Ledger(ledger)));
        if (AgentBridge.Host.Core.Updates.SlotPins.Pinned(slots) is not { } pinned) { log("slot prune skipped: no host has pinned its MCP slots yet"); return; }
        keep.UnionWith(pinned);
        foreach (var folder in Directory.EnumerateDirectories(slots))
        {
            var name = Path.GetFileName(folder);
            if (!SlotName.IsMatch(name) || keep.Contains(name) || Link(folder)) { continue; }
            // Moved aside first, so nothing can start from the slot between the check and the retire.
            var aside = Path.Combine(slots, Pruning + Guid.NewGuid().ToString("N"));
            try { Directory.Move(folder, aside); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { log($"slot prune: kept {name} ({e.Message})"); continue; }
            try
            {
                Unused(aside);
                Directory.Move(aside, Path.Combine(slots, Retired + Guid.NewGuid().ToString("N")));
                log($"slot prune: retired {name}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log($"slot prune: kept {name} ({e.Message})");
                try { Directory.Move(aside, folder); }
                catch (Exception back) when (back is IOException or UnauthorizedAccessException)
                { log($"slot prune: {name} left at {Path.GetFileName(aside)} ({back.Message})"); }
            }
        }
        Reclaim(root, slots, log);
    }

    // #8570: a cached slot package (SlotMigration.Kept, which Velopack's sweep leaves alone) goes once no slot needs it.
    // Its name carries its SHA-256, as a slot's folder does, so one is kept while any slot folder (a pinned or running
    // one too), the pointer or the ledger names it. Only SlotMigration.Prepare writes one, under the locks held here.
    static readonly Regex CachedPackage = new(@"\Aslot-SHA256-([0-9a-f]{64})\.slotpkg\z",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    static void Reclaim(string root, string slots, Action<string> log)
    {
        var packages = Path.Combine(root, "packages");
        if (!Directory.Exists(packages)) { return; }
        var ledger = Path.Combine(root, "stable-entry.json");
        var targets = new SlotPointer(root).Targets().Concat(File.Exists(ledger) ? [SlotMigration.Ledger(ledger)] : []).ToArray();
        var named = targets.Select(target => Path.GetFileName(target.Package)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // #8768: a move stopped after its copy leaves them naming *.nupkg; the copy is what the next move names. #8858:
        // such a copy is named only by derivation, so it is kept only while its bytes are that slot's.
        var derived = targets.Where(target => target.Package.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
            .ToLookup(target => Path.ChangeExtension(Path.GetFileName(target.Package), SlotMigration.Kept), target => target.Slot.Digest, StringComparer.OrdinalIgnoreCase);
        var used = Directory.EnumerateDirectories(slots).Select(Path.GetFileName)
            .Where(name => SlotName.IsMatch(name!)).Select(name => name![^64..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deleted = 0;
        foreach (var package in Directory.EnumerateFiles(packages, "*" + SlotMigration.Kept).ToArray())
        {
            var name = Path.GetFileName(package);
            if (CachedPackage.Match(name) is not { Success: true } match || named.Contains(name) || used.Contains(match.Groups[1].Value)) { continue; }
            try
            {
                SlotPreparation.NoLinks(package);
                var digests = derived[name].ToArray();
                var foreign = digests.Length > 0;
                if (foreign)
                {
                    using var bytes = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (digests.Any(digest => digest.Matches(bytes))) { continue; }
                }
                File.Delete(package);
                deleted++;
                // Said only once it is gone: a reader sharing read access passes the check but blocks the delete.
                if (foreign) { log($"slot prune: {name} is not its slot's bytes, so it was deleted"); }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            { log($"slot prune: {name} is left for the next start ({e.Message})"); }
        }
        if (deleted > 0) { log($"slot prune: deleted {deleted} cached package(s) no slot needs"); }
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
                else if (entry.Extension.ToLowerInvariant() is ".exe" or ".dll")
                {
                    using var probe = new FileStream(entry.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
                }
            }
        }
    }
}
