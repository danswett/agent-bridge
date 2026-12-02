namespace AgentBridge.Local;

// A script-run launcher file as read without elevation: the one shipped beside the app, or the installed one. Version or Sha256 is null when it could not be read.
public sealed record LauncherFile(string Path, Version? Version, string? Sha256);

public enum LauncherChange { Install, Keep, Replace, Older, Conflict, Unreadable }

// The elevated step's exit codes, a closed set: it has no other channel back.
public enum ElevatedResult { Done = 0, Cancelled = 1, OlderLauncher = 2, ChangedSinceShown = 3, NotLocked = 4, TaskNotOurs = 5, Failed = 6 }

// docs/design/script-credentials-run.md section 4, decided once for the app's preview and the elevated step. Pure.
public static class ScriptLauncherRules
{
    // Never a downgrade; a version that names two different files can't be ordered, so it is refused too; anything unread is refused.
    public static LauncherChange Decide(LauncherFile? installed, LauncherFile offered)
    {
        if (offered is not { Version: not null, Sha256: not null } || installed is { } i && (i.Version is null || i.Sha256 is null)) { return LauncherChange.Unreadable; }
        if (installed is null) { return LauncherChange.Install; }
        var order = offered.Version.CompareTo(installed.Version);
        if (order != 0) { return order > 0 ? LauncherChange.Replace : LauncherChange.Older; }
        return string.Equals(offered.Sha256, installed.Sha256, StringComparison.OrdinalIgnoreCase) ? LauncherChange.Keep : LauncherChange.Conflict;
    }

    // Total: every code the process can end with is a result, and an unknown one is a failure, never success.
    public static ElevatedResult FromExit(int code) => Enum.IsDefined((ElevatedResult)code) ? (ElevatedResult)code : ElevatedResult.Failed;
}
