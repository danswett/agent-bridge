using AgentBridge.Host.Delivery.Launch;

namespace AgentBridge.Host;

// launch.workspaces as config.json says now, for the launcher (Phase 1: launches just work): a folder approved or removed while the host runs
// applies to the next launch, the same list every launch check reads, so a fleet launch is never refused for a workspace only a restart
// would show. Entries are read as the host reads them at start (one with a problem is skipped and said in the host log at start). A file
// that is gone or cannot be read or parsed, or whose launch section cannot be read (a bad launch.* value turns the whole section off),
// keeps the last list read (the start list at first). The file is parsed again only when its write time or length changes.
public sealed class LiveWorkspaces(string folder, IReadOnlyList<WorkspaceConfig> started)
{
    readonly object gate = new();
    (DateTime Written, long Length)? seen;
    IReadOnlyList<WorkspaceConfig> current = started;

    public IReadOnlyList<WorkspaceConfig> Read()
    {
        lock (gate)
        {
            (DateTime Written, long Length) stamp;
            try
            {
                var file = new FileInfo(Path.Combine(folder, HostSettings.FileName));
                if (!file.Exists) { return current; }
                stamp = (file.LastWriteTimeUtc, file.Length);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return current; }
            if (stamp == seen) { return current; }
            var (settings, problem) = HostSettings.Load(folder);
            if (problem is not null || LaunchConfig.SectionUnread(settings.LaunchProblems)) { return current; }
            (current, seen) = (settings.Launch.Workspaces, stamp);
            return current;
        }
    }
}
