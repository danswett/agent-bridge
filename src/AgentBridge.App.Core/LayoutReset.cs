namespace AgentBridge.App.Core;

// A layout cycle that ended the last run can come back from the saved window, reading place and pane widths
// on every start, so the app crash-loops at boot (#3782). Those files are set aside (kept as *.layout-reset
// for diagnosis) so the next start lays out from defaults. Only layout state: settings, folds and order stay.
public static class LayoutReset
{
    const int LayoutCycle = unchecked((int)0x802B0014);
    static readonly string[] Files = ["window", "reading", "panes"];

    public static bool IsLayoutCycle(Exception? error)
    {
        for (var e = error; e is not null; e = e.InnerException) { if (e.HResult == LayoutCycle) { return true; } }
        return false;
    }

    // The marker keeps every nested exception's HResult in its description, not only the outer one's.
    static bool EndedByLayoutCycle(PreviousRun previous) => previous.Unclean && !previous.ShutdownCompleted
        && (previous.CrashHResult == LayoutCycle || previous.Crash?.Contains($" 0x{LayoutCycle:X8}", StringComparison.Ordinal) == true);

    public static IReadOnlyList<string> Apply(PreviousRun previous, string folder, string profile, Action<string> log)
    {
        if (!EndedByLayoutCycle(previous)) { return []; }
        List<string> moved = [];
        foreach (var name in Files)
        {
            var file = Path.Combine(folder, $"{profile}-{name}.json");
            try
            {
                if (!File.Exists(file)) { continue; }
                File.Move(file, file + ".layout-reset", overwrite: true);
                moved.Add(Path.GetFileName(file));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                log($"layout reset: {name} state not set aside: {error.GetType().Name}");
            }
        }
        log($"layout reset: the last run ended in a layout cycle; starting from default layout ({moved.Count} files set aside)");
        return moved;
    }
}
