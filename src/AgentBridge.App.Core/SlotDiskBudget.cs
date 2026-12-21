using System.IO.Compression;

namespace AgentBridge.App.Core;

// U9 of #6842: a slot is staged only when the install root's volume has room for it and a reserve, so staging never fills
// the disk. Nothing is reclaimed to make room: free space as read already counts every existing slot, leased or not, as
// used. A free-space read that fails defers too, never stages blind.
public static class SlotDiskBudget
{
    public const string LowDisk = "low-disk";
    const long Floor = 256L << 20;

    // The free bytes on root's volume; a test replaces it for its own flow only.
    static readonly AsyncLocal<Func<string, long>?> probe = new();
    internal static Func<string, long>? Probe { get => probe.Value; set => probe.Value = value; }
    static long Free(string root) => Probe is { } test ? test(root) : new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace;

    // The bytes needed plus a reserve of a tenth of them, at least 256 MiB.
    public static long Required(long bytes) => bytes + Math.Max(bytes / 10, Floor);

    // Without the reserve (a launch repair putting back a slot that was there), only the bytes themselves.
    public static void Check(string root, long bytes, bool reserve = true)
    {
        long free;
        try { free = Free(root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
            or System.Security.SecurityException)
        { throw new LowDiskException($"The free disk space for the update couldn't be read ({e.GetType().Name}), so it wasn't installed."); }
        var required = reserve ? Required(bytes) : bytes;
        if (free < required) { throw new LowDiskException($"Not enough disk space to install the update (needs {Size(required)}, has {Size(free)})."); }
    }

    // The expanded size of every entry in the package; the archive was bounded first (SlotPreparation.BoundArchive).
    internal static long Expanded(Stream package)
    {
        SlotPreparation.BoundArchive(package);
        package.Position = 0;
        using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        return zip.Entries.Sum(entry => entry.Length);
    }

    static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{Math.Max(0, bytes) >> 20} MB";
}

// Staging was refused before anything was written: too little free space, or it couldn't be read. Code is low-disk.
public sealed class LowDiskException(string message) : IOException(message)
{
    public string Code => SlotDiskBudget.LowDisk;
}
