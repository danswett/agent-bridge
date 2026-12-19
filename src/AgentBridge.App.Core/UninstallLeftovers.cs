using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.App.Core;

// #8716: uninstall removes the copies an install staged in a profile, leaving the person's data.
// The MCP shim folder goes only when its host.json points into this install root: a second
// copy (a dev build, another root) may still serve it. Linked folders are never followed.
public static class UninstallLeftovers
{
    public static void Remove(string profileFolder, string installRoot, Action<string> log) => Remove(profileFolder, installRoot, log, null);

    // afterCheck runs once a folder's path is checked, before it is read or deleted (a test seam for a swap there).
    internal static void Remove(string profileFolder, string installRoot, Action<string> log, Action<string>? afterCheck)
    {
        var mcp = Path.Combine(profileFolder, "runtime", "mcp");
        if (Directory.Exists(mcp))
        {
            using var chain = Pin(profileFolder, mcp, "MCP shim", log);
            if (chain is not null)
            {
                afterCheck?.Invoke(mcp);
                if (ServesInstall(mcp, installRoot)) { Delete(chain, mcp, "MCP shim", log); }
                else { log($"Uninstall kept the MCP shim at {mcp}: it does not serve this install."); }
            }
        }
        foreach (var (name, what) in new[] { ("app-update-coordinator", "update coordinator"), ("app-update-helper", "update helper") })
        {
            var folder = Path.Combine(profileFolder, name);
            if (!Directory.Exists(folder)) { continue; }
            using var chain = Pin(profileFolder, folder, what, log);
            if (chain is null) { continue; }
            afterCheck?.Invoke(folder);
            Delete(chain, folder, what, log);
        }
    }

    // Every folder from the volume root down to the target (the profile's ancestors too, #8741) is opened as
    // itself (never through a link) and held without delete sharing, so none can be renamed or swapped for a
    // link until the delete is done.
    // A link on that chain, a folder outside the profile, or a chain that cannot be opened keeps the target.
    static Chain? Pin(string profileFolder, string folder, string what, Action<string> log)
    {
        var chain = new Chain();
        try
        {
            var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileFolder));
            var steps = new List<string>();
            var inside = false;
            for (var at = new DirectoryInfo(Path.GetFullPath(folder)); at is not null; at = at.Parent)
            {
                steps.Insert(0, at.FullName);
                inside |= string.Equals(Path.TrimEndingDirectorySeparator(at.FullName), top, StringComparison.OrdinalIgnoreCase);
            }
            if (!inside)
            {
                log($"Uninstall kept the {what} at {folder}: it is not inside the profile.");
                chain.Dispose();
                return null;
            }
            foreach (var step in steps)
            {
                var (handle, linked) = Open(step);
                chain.Add(handle);
                if (linked)
                {
                    log($"Uninstall kept the {what} at {folder}: {step} is a link.");
                    chain.Dispose();
                    return null;
                }
            }
            return chain;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            log($"Uninstall kept the {what} at {folder}: its path could not be checked: {e.Message}");
            chain.Dispose();
            return null;
        }
    }

    static bool ServesInstall(string mcp, string installRoot)
    {
        try
        {
            using var pointer = JsonDocument.Parse(File.ReadAllText(Path.Combine(mcp, "host.json")));
            if (pointer.RootElement.ValueKind != JsonValueKind.Object
                || !pointer.RootElement.TryGetProperty("host", out var host)
                || host.ValueKind != JsonValueKind.String
                || host.GetString() is not { Length: > 0 } path) { return false; }
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot)) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    static void Delete(Chain chain, string folder, string what, Action<string> log)
    {
        try
        {
            DeleteContents(folder);
            // The target's own hold goes so it can be removed; a link put there now is removed, not entered.
            chain.ReleaseLast();
            Directory.Delete(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"Uninstall could not remove all of the {what} at {folder}: {e.Message}");
        }
    }

    // Each subfolder is held as itself before it is entered; a link is removed itself and never entered.
    static void DeleteContents(string folder)
    {
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo child)
            {
                var (handle, linked) = Open(child.FullName);
                using (handle)
                {
                    if (!linked) { DeleteContents(child.FullName); }
                }
            }
            entry.Delete();
        }
    }

    static (SafeFileHandle? Handle, bool Linked) Open(string folder)
    {
        if (!OperatingSystem.IsWindows())
        {
            return (null, new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint));
        }
        // FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES, sharing read and write but not delete, OPEN_EXISTING,
        // FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT: the folder itself, never a link's target.
        var handle = CreateFileW(folder, 0x0081, 0x3, 0, 3, 0x02000000 | 0x00200000, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException($"{folder} could not be opened (error {error}).");
        }
        if (!GetFileInformationByHandle(handle, out var info))
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException($"{folder} could not be read (error {error}).");
        }
        return (handle, (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0);
    }

    sealed class Chain : IDisposable
    {
        readonly List<SafeFileHandle?> held = [];
        public void Add(SafeFileHandle? handle) => held.Add(handle);
        public void ReleaseLast()
        {
            if (held.Count == 0) { return; }
            held[^1]?.Dispose();
            held.RemoveAt(held.Count - 1);
        }
        public void Dispose()
        {
            foreach (var handle in held) { handle?.Dispose(); }
            held.Clear();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileInformation
    {
        public uint Attributes;
        public uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
}