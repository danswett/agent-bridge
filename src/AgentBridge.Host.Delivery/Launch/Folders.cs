namespace AgentBridge.Host.Delivery.Launch;

// Folders: which are approved for a launch, as agent-ha-bridge decides it
// (hooks/session-launch.ps1, Test-BridgeWorkspacePathApproved and Test-BridgeSystemDirectory).
// Paths are compared physically, every link resolved, so a junction inside an approved folder
// cannot carry a launch somewhere that is not.
public static class Folders
{
    static readonly StringComparison Case = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // An absolute path with a leading ~ expanded and . and .. resolved, or null for a path that
    // is not absolute: a relative one would mean wherever the host happened to start.
    public static string? Expand(string path)
    {
        path = path.Trim();
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Length > 2 ? path[2..] : "");
        }
        try
        {
            if (!Path.IsPathFullyQualified(path)) { return null; }
            return Trim(Path.GetFullPath(path));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    public static string DefaultLabel(string full)
    {
        var leaf = Path.GetFileName(Trim(full));
        return string.IsNullOrEmpty(leaf) ? full : leaf;
    }

    // A folder no session should be launched in. A console opened from the Start menu starts in
    // System32, so that is a routine working directory for a session nobody meant to point
    // anywhere in particular; Windows, Program Files, ProgramData, temp and bare drive roots
    // are excluded for the same reason.
    public static bool IsSystemDirectory(string path)
    {
        string full;
        try { full = Trim(Path.GetFullPath(path)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return true; }
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrWhiteSpace(full) || string.Equals(full, Trim(root ?? ""), Case)) { return true; }
        var excluded = new List<string?>
        {
            Environment.GetEnvironmentVariable("WINDIR"),
            Environment.GetEnvironmentVariable("ProgramFiles"),
            Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
            Environment.GetEnvironmentVariable("ProgramData"),
            Environment.GetEnvironmentVariable("TEMP"),
        };
        if (!OperatingSystem.IsWindows()) { excluded.AddRange(["/System", "/Library", "/usr", "/bin", "/sbin", "/private", "/Applications", "/opt", "/var", "/etc"]); }
        foreach (var candidate in excluded)
        {
            if (string.IsNullOrWhiteSpace(candidate)) { continue; }
            string prefix;
            try { prefix = Trim(Path.GetFullPath(candidate)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (IsAtOrUnder(full, prefix)) { return true; }
        }
        return false;
    }

    // An ungranted launch's workspace given as a folder, not a label (#9067, owner u74 C1): a full path to a folder that exists.
    public static bool IsExistingPath(string? workspace) => workspace is not null && Path.IsPathFullyQualified(workspace) && Physical(workspace) is not null;

    // The folder as it really is on disk, every component's link (junction, symlink) resolved,
    // or null when it does not exist or cannot be read.
    public static string? Physical(string path) => Physical(path, 0);

    static string? Physical(string path, int depth)
    {
        // Bounded, so a link cycle cannot hold a launch for ever.
        if (depth > 32) { return null; }
        try
        {
            var full = Path.GetFullPath(path);
            if (!Directory.Exists(full)) { return null; }
            var root = Path.GetPathRoot(full)!;
            var current = root;
            foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                var next = Path.Combine(current, part);
                if (new DirectoryInfo(next).LinkTarget is { } target)
                {
                    // The target may run through links of its own.
                    var resolved = Physical(Path.IsPathRooted(target) ? target : Path.Combine(current, target), depth + 1);
                    if (resolved is null) { return null; }
                    next = resolved;
                }
                current = next;
            }
            return Directory.Exists(current) ? Trim(current) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public static bool IsAtOrUnder(string path, string root)
    {
        path = Trim(path);
        root = Trim(root);
        if (string.Equals(path, root, Case)) { return true; }
        var sep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(sep, Case);
    }

    public static bool Same(string a, string b) => string.Equals(Trim(a), Trim(b), Case);

    // The approved workspace holding this folder, physically; null when none does. The first
    // configured one wins, so a folder in two keeps the label a person listed first.
    public static WorkspaceConfig? Containing(IReadOnlyList<WorkspaceConfig> workspaces, string folder)
    {
        var physical = Physical(folder);
        if (physical is null) { return null; }
        foreach (var w in workspaces)
        {
            if (Physical(w.Path) is { } root && IsAtOrUnder(physical, root)) { return w; }
        }
        return null;
    }

    // Every approved workspace holding this folder, physically: a nested one too, wherever it is listed.
    public static IEnumerable<WorkspaceConfig> AllContaining(IReadOnlyList<WorkspaceConfig> workspaces, string folder) =>
        Physical(folder) is not { } physical ? [] : workspaces.Where(w => Physical(w.Path) is { } root && IsAtOrUnder(physical, root));

    // The approved workspace that is this folder, physically; null when none is.
    public static WorkspaceConfig? Exactly(IReadOnlyList<WorkspaceConfig> workspaces, string folder)
    {
        var physical = Physical(folder);
        if (physical is null) { return null; }
        return workspaces.FirstOrDefault(w => Physical(w.Path) is { } root && Same(physical, root));
    }

    // A Copilot session started in a folder of repositories (~/repos) lists every AGENTS.md and
    // CLAUDE.md below it in its instructions; with about 2,200 of them on a fleet VM every turn
    // failed for want of context (2026-12-10). Such a launch starts in this empty folder inside
    // the workspace instead: Copilot trusts it as it trusts the workspace, so no trust question.
    public const string StartFolder = ".agent-bridge-workspace";

    // A folder that is not itself a git checkout but holds one directly below it. Unreadable is no.
    public static bool HoldsRepositories(string folder)
    {
        try
        {
            if (Path.Exists(Path.Combine(folder, ".git"))) { return false; }
            return Directory.EnumerateDirectories(folder).Any(d => Path.Exists(Path.Combine(d, ".git")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    // The workspace's start folder, made if missing; null unless it really is that folder, no
    // link, so a launch cannot be carried anywhere a resume or a fleet stop would not follow.
    public static string? StartIn(string workspace)
    {
        try
        {
            if (Physical(workspace) is not { } root) { return null; }
            var start = Path.Combine(root, StartFolder);
            Directory.CreateDirectory(start);
            return Physical(start) is { } physical && Same(physical, start) ? physical : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    // The approved workspace a session's folder is, itself or as that workspace's start folder.
    public static WorkspaceConfig? Launched(IReadOnlyList<WorkspaceConfig> workspaces, string folder)
    {
        if (Exactly(workspaces, folder) is { } exact) { return exact; }
        if (Physical(folder) is not { } physical || !string.Equals(Path.GetFileName(physical), StartFolder, Case)) { return null; }
        return Path.GetDirectoryName(physical) is { } parent ? Exactly(workspaces, parent) : null;
    }

    static string Trim(string path)
    {
        var root = Path.GetPathRoot(path) ?? "";
        return path.Length > root.Length ? path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : path;
    }
}
