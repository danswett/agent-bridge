namespace AgentBridge.Host.Delivery.Staging;

internal static class TransactionScratch
{
    static readonly Lock Gate = new();
    const string Suffix = ".stage.tmp";

    internal static long Debt(string folder, string? target = null)
    {
        lock (Gate)
        {
            long total = 0;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.tmp"))
            {
                if (target is not null && Target(file.Name) != target) { continue; }
                // Enumeration caches the length; a concurrent completed rename is not cleanup debt.
                try { total = checked(total + file.Length + 4096); }
                catch (FileNotFoundException) { }
            }
            return total;
        }
    }

    internal static void Write(string path, byte[] bytes, int budget, bool overwrite = true, bool sharedFolder = false)
    {
        lock (Gate)
        {
            var folder = PrivateFolder.Ensure(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using var ownership = Own(folder);
            if (bytes.LongLength + 4096 > budget - Debt(folder, sharedFolder ? Path.GetFileName(path) : null))
            { throw new IOException("Transaction scratch budget is full; cleanup debt is retained."); }
            var temp = path + Suffix;
            var created = false;
            try
            {
                using (var stream = PrivateFolder.CreateNew(temp))
                {
                    created = true;
                    stream.Write(bytes);
                    stream.Flush(true);
                }
                File.Move(temp, path, overwrite);
            }
            finally { if (created) { File.Delete(temp); } }
        }
    }

    // The caller supplies authority for the destination, never merely a missing file or a glob.
    internal static void Collect(string folder, Func<string, bool> unreferenced, Action<string> log,
        Func<string, string, bool>? heldCopy = null)
    {
        lock (Gate)
        {
            try
            {
                if (new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint) || !PrivateFolder.IsPrivate(folder))
                { throw new IOException("Scratch folder is not owned."); }
                using var ownership = Own(folder);
                foreach (var file in Directory.EnumerateFiles(folder, "*.tmp"))
                {
                    try
                    {
                        if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) { continue; }
                        var name = Path.GetFileName(file);
                        var target = Target(name);
                        if (target is not null ? !unreferenced(target) :
                            HeldTarget(name) is not { } held || heldCopy?.Invoke(file, held) != true) { continue; }
                        // An open transaction cannot be collected, even by another store instance.
                        using var owned = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.DeleteOnClose);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    { log("transaction scratch cleanup deferred; debt stays charged"); }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { log("transaction scratch collection unavailable; debt stays charged"); }
        }
    }

    // Scratch seen without history stays a possible body: a later unrelated append recreates the journal, which then
    // cannot account for it (#6461 review). A held slot needs a verified durable duplicate before collection;
    // a mark written first keeps collection off until every rename has landed. True: ordinary collection is safe.
    internal static bool Quarantine(string folder, Func<string, bool> owns, Action<string> log, bool historyMissing)
    {
        lock (Gate)
        {
            var mark = Path.Combine(folder, ".transactions", "quarantine");
            if (!historyMissing && !File.Exists(mark)) { return true; }
            using var ownership = Own(folder);
            using (var marker = new FileStream(mark, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None)) { marker.Flush(true); }
            var held = true;
            foreach (var file in Directory.EnumerateFiles(folder, "*.tmp").Where(f => Target(Path.GetFileName(f)) is { } target && owns(target)).ToArray())
            {
                try { File.Move(file, file[..^4] + $".{Guid.NewGuid():N}.held.tmp"); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { held = false; log("transaction scratch quarantine deferred; debt stays charged"); }
            }
            if (held) { File.Delete(mark); }
            return held && !historyMissing;
        }
    }

    static FileStream Own(string folder)
    {
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
        return new FileStream(Path.Combine(PrivateFolder.Ensure(Path.Combine(folder, ".transactions")), "lock"), options);
    }

    static string? HeldTarget(string name)
    {
        if (!name.EndsWith(".held.tmp", StringComparison.Ordinal)) { return null; }
        // Unwrap the quarantine UUID, then the original stage or legacy suffix.
        var original = Target(name[..^9] + ".tmp");
        return original is null ? null : Target(original + ".tmp");
    }

    static string? Target(string name)
    {
        if (name.EndsWith(Suffix, StringComparison.Ordinal)) { return name[..^Suffix.Length]; }
        // Legacy writers used exactly <destination>.<lowercase UUID N>.tmp.
        if (name.Length < 38 || !name.EndsWith(".tmp", StringComparison.Ordinal) || name[^37] != '.') { return null; }
        var id = name[^36..^4];
        return id.All(char.IsAsciiHexDigitLower) && Guid.TryParseExact(id, "N", out _) ? name[..^37] : null;
    }
}
