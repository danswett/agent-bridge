namespace AgentBridge.App.Core;

// U3 of #6637 (no-restart-update-architecture.md, row U3: "The first commit routes the logon task and Run entry through
// the root aliases"): once the root aliases beside Update.exe exist (SlotMigration installs them, only under
// SlotActivation), what runs at sign-in goes through them, so it resolves the active slot rather than a payload copy a
// switch leaves behind. The host's logon task and the app's Run entry are each written again only if already on: nothing
// a person turned off is turned on. Without the aliases nothing is touched, so the legacy path is unchanged.
public static class StableEntryRoutes
{
    // Which were routed: the logon task, the Run entry.
    public static (bool Task, bool Run) Route(HostManager manager, IAppAtSignIn app, Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows()) { return (false, false); }
        string? host, appExe;
        try
        {
            host = SlotEntry.StablePath(manager.Layout.AppFolder, "agent-bridge-hostw.exe");
            appExe = SlotEntry.StablePath(manager.Layout.AppFolder, "AgentBridge.exe");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log?.Invoke($"stable-entry routes not changed: {e.GetType().Name}: {e.Message}");
            return (false, false);
        }
        // HostManager and Paths.Exe already prefer the root aliases, so writing again is what routes through them.
        // Registering writes the task enabled, so one a person disabled in Task Scheduler is left as it is.
        var task = host is not null && manager.TaskEnabled;
        if (task) { manager.SetStartAtSignIn(true); }
        var run = appExe is not null && app.Enabled;
        if (run) { app.Set(true); }
        if (task || run) { log?.Invoke($"stable-entry routes: logon task {(task ? "through the root alias" : "unchanged")}, Run entry {(run ? "through the root alias" : "unchanged")}"); }
        return (task, run);
    }
}
