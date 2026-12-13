namespace AgentBridge.App;

static class NativeInputSetup
{
    public static async Task<bool> RestoreFocus<T>(T focused, Action<T, bool> holdBringIntoView, Func<Task<bool>> restore)
    {
        holdBringIntoView(focused, true);
        try { return await restore(); }
        finally { holdBringIntoView(focused, false); }
    }

    public static (T Target, string Method) PressWithTarget<T>(Func<T> target, Func<string> press)
    {
        var sent = target();
        return (sent, press());
    }

    public static bool CanQuarantineHistoryForeground(bool hostedArm64, bool foregroundMatches, DateTimeOffset now) =>
        hostedArm64 && !foregroundMatches && now < new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);

    // #4301: on a hosted ARM64 runner the drawn surface can go blank during the bottom-bounce rapid wheel burst, so its reach,
    // settle and bounce checks measure nothing. Only when every invalid sample was that blank surface (its shape intact: viewport,
    // extent floors, offset and rows), and only until the expiry, are they inconclusive; any other invalid sample, x64, or a run
    // off GitHub's runners stays strict (#1756's bounce itself is never waived). The fleet register's ARM quarantine limit is three
    // days with a passes-on-rerun check (each failing run here passed on re-run): Dec 13 to Dec 16.
    public static readonly DateTimeOffset BlankBurstQuarantineExpiry = new(2026, 12, 16, 8, 0, 0, TimeSpan.Zero);

    public static bool CanQuarantineBlankBurst(bool hostedArm64, bool blankOnly, DateTimeOffset now) =>
        hostedArm64 && blankOnly && now < BlankBurstQuarantineExpiry;

    // The burst's surface samples: blank only when some sample had nothing in view with its shape intact, and no sample failed
    // any other way (a broken shape, or no drawn history while something was still in view).
    public sealed class BlankBurstEvidence
    {
        bool blank, other;
        public void Observe(bool shape, bool drawnHistory, bool inView)
        {
            if (shape && !inView) { blank = true; }
            if (!shape || (inView && !drawnHistory)) { other = true; }
        }
        public bool BlankOnly => blank && !other;
    }

    public static void RequireForeground(Func<bool> acquireAndVerify, Func<string> describeForeground) =>
        RequireForeground(acquireAndVerify, describeForeground, () => { });

    public static void RequireForeground(Func<bool> acquireAndVerify, Func<string> describeForeground, Action beforeRetry)
    {
        if (acquireAndVerify()) { return; }
        beforeRetry();
        if (!acquireAndVerify()) { throw new InvalidOperationException($"setup: window not foreground ({describeForeground()})"); }
    }

    public static bool AcquireForeground(Func<bool> ownsForeground, Func<bool> attach, Action activate, Action<bool> release)
    {
        if (ownsForeground()) { return true; }
        var attached = false;
        try { attached = attach(); activate(); }
        finally { release(attached); }
        return ownsForeground();
    }

    public static bool CanMinimizeTerminal(bool hostedArm64, string? windowClass, string? process) =>
        hostedArm64 && windowClass == "CASCADIA_HOSTING_WINDOW_CLASS"
        && string.Equals(process, "WindowsTerminal", StringComparison.OrdinalIgnoreCase);

    public static string Foreground(string? className, string? title, string? process) =>
        $"class: {Quote(className)}; title: {Quote(title)}; process: {Quote(process)}";

    public static bool TargetReady(nint window, nint focus, nint root, nint foreground,
        uint thread, uint process, uint windowThread, uint windowProcess) =>
        window != 0 && focus != 0 && focus != window && root == window
        && foreground == window && windowThread != 0 && thread == windowThread
        && windowProcess != 0 && process == windowProcess;

    static string Quote(string? value) => System.Text.Json.JsonSerializer.Serialize(string.IsNullOrEmpty(value) ? "unknown" : value);
}
