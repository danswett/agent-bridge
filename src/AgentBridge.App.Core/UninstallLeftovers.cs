using System.Text.Json;

namespace AgentBridge.App.Core;

// #8716: uninstall removes the copies an install staged in a profile, leaving the person's data.
// The MCP shim folder goes only when its host.json points into this install root: a second
// copy (a dev build, another root) may still serve it. Linked folders are never followed.
public static class UninstallLeftovers
{
    public static void Remove(string profileFolder, string installRoot, Action<string> log)
    {
        var mcp = Path.Combine(profileFolder, "runtime", "mcp");
        if (Directory.Exists(mcp))
        {
            if (ServesInstall(mcp, installRoot)) { Delete(mcp, "MCP shim", log); }
            else { log($"Uninstall kept the MCP shim at {mcp}: it does not serve this install."); }
        }
        Delete(Path.Combine(profileFolder, "app-update-coordinator"), "update coordinator", log);
        Delete(Path.Combine(profileFolder, "app-update-helper"), "update helper", log);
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

    static void Delete(string folder, string what, Action<string> log)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            if (!info.Exists) { return; }
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                log($"Uninstall kept the {what} at {folder}: it is a link.");
                return;
            }
            DeleteTree(info);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"Uninstall could not remove all of the {what} at {folder}: {e.Message}");
        }
    }

    // Recursive delete that removes a nested link itself and never enters it.
    static void DeleteTree(DirectoryInfo folder)
    {
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo child && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) { DeleteTree(child); }
            else { entry.Delete(); }
        }
        folder.Delete();
    }
}
