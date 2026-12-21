namespace AgentBridge.App.Core;

// A layout cycle that ended the last run can come back from the saved window, reading place and pane widths
// on every start, so the app crash-loops at boot (#3782). Those files are set aside (kept as *.layout-reset
// for diagnosis) so the next start lays out from defaults. Only layout state: settings, folds and order stay.
public static class LayoutReset
{
    const int LayoutCycle = unchecked((int)0x802B0014);
    // The same cycle as XAML's older code, raised as a COMException from a queued callback's layout pass.
    const int LayoutCycleDetected = unchecked((int)0x88000FA8);
    static readonly string[] Files = ["window", "reading", "panes"];

    public static bool IsLayoutCycle(Exception? error)
    {
        for (var e = error; e is not null; e = e.InnerException) { if (IsCycle(e.HResult)) { return true; } }
        return false;
    }

    static bool IsCycle(int? hresult) => hresult is LayoutCycle or LayoutCycleDetected;

    // A run that died after a layout cycle is reset whatever error ended it: a later crash replaces the recorded one, and
    // the cycle usually ends in a queued callback's 0x88000FA8 or a CoreMessaging fail-fast (HOME P0, Dec 14).
    // The marker keeps every nested exception's HResult in its description, not only the outer one's.
    static bool EndedByLayoutCycle(PreviousRun previous) => previous.Unclean && !previous.ShutdownCompleted && SawLayoutCycle(previous);

    static bool SawLayoutCycle(PreviousRun previous) => previous.LayoutCycle || IsCycle(previous.CrashHResult)
        || previous.Crash?.Contains($" 0x{LayoutCycle:X8}", StringComparison.Ordinal) == true
        || previous.Crash?.Contains($" 0x{LayoutCycleDetected:X8}", StringComparison.Ordinal) == true;

    // #8724, #8779: a run that survived a cycle and then quit cleanly saved the place and size it had, which may be what drove
    // the cycle, so the next start drops only that (never the reading place or pane widths, never during the run). The run's
    // record is kept by its clean quit only because it holds the cycle, and the start that reads it consumes it: once only.
    static bool SurvivedLayoutCycle(PreviousRun previous) => previous.Unclean && previous.ShutdownCompleted && SawLayoutCycle(previous);

    public static IReadOnlyList<string> Apply(PreviousRun previous, string folder, string profile, Action<string> log)
    {
        var all = EndedByLayoutCycle(previous);
        if (!all && !SurvivedLayoutCycle(previous)) { return []; }
        List<string> moved = [];
        foreach (var name in all ? Files : ["window"])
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
        log(all
            ? $"layout reset: the last run ended in a layout cycle; starting from default layout ({moved.Count} files set aside)"
            : $"layout reset: the last run survived a layout cycle; starting at the default place and size ({moved.Count} files set aside)");
        return moved;
    }
}
