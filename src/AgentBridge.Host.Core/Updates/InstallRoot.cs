namespace AgentBridge.Host.Core.Updates;

// The installation root a host's payload runs under (root\current or root\slots\<name>), as the app's
// SlotEntry.RootForPayload finds it; Velopack's apply ends every process under that root, not only the
// payload's own folder (#10505, as #10398 for the app).
public static class InstallRoot
{
    // Null when the payload is not laid out as an installation's (a dev build, a copy elsewhere). A payload that is
    // laid out as one but whose root can't be confirmed (no Update.exe, a link, a root that can't be read) throws
    // IOException: the update check then blocks, since not knowing is not permission. SlotEntry answers null there.
    public static string? For(string payload)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload));
        var parent = Path.GetDirectoryName(folder);
        var root = string.Equals(Path.GetFileName(folder), "current", StringComparison.OrdinalIgnoreCase) ? parent
            : parent is not null && string.Equals(Path.GetFileName(parent), "slots", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(parent) : null;
        if (root is null) { return null; }
        if (!Directory.Exists(root) || !File.Exists(Path.Combine(root, "Update.exe")))
        {
            throw new IOException($"the installation folder over {folder} cannot be confirmed");
        }
        // Any link on the way down, as SlotPointer.NoLinks refuses it: a process's image read through the other form of
        // the path would not be seen under the root.
        for (var at = root; at is not null; at = Path.GetDirectoryName(at))
        {
            if (File.GetAttributes(at).HasFlag(FileAttributes.ReparsePoint)) { throw new IOException($"the installation folder runs through a link at {at}"); }
        }
        return root;
    }
}
