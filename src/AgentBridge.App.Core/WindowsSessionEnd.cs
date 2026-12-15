namespace AgentBridge.App.Core;

// #7530: Windows ending the session (a shutdown, a restart, Windows Update's restart, a sign-out) ends the app without its quit, so
// its run was never completed and the next start reported an unclean exit with no exception. The app's top-level window sees
// WM_ENDSESSION once the session's end is decided: the run is completed then, and the log says why. WM_QUERYENDSESSION, and a
// WM_ENDSESSION whose wParam is false (another program cancelled the shutdown), change nothing: the app runs on.
public sealed class WindowsSessionEnd(Action complete, Action<string> log)
{
    public const uint QueryEndSession = 0x0011;
    public const uint EndSession = 0x0016;
    bool ended;

    // True when this message completed the run (once).
    public bool Handle(uint message, nint wParam)
    {
        if (message != EndSession || wParam == 0 || ended) { return false; }
        ended = true;
        log("Windows is ending the session (shutdown, restart or sign-out): the run is complete");
        // Called from a native window procedure, where an exception that escapes ends the process: it is logged instead.
        try { complete(); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"the run could not be completed for the session end: {e.GetType().Name}"); }
        return true;
    }
}
