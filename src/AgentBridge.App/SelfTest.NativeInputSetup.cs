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

    // #4301's to-do, done: how long the view stays blank while the bottom-bounce burst scrolls it (nothing in view, its shape
    // intact: viewport, extent floors, offset and rows). One blank sample used to set a sticky latch that failed four checks; a
    // dated quarantine hid that on hosted ARM64 until Dec 16, and by Dec 18 the latch was failing the release train's Arm64
    // self-test on one rendered frame with nine history rows realised and none in view. A run is consecutive blank samples; it lasts
    // from its first to its last, the time the view is known to have stayed blank, so one blank frame is 0 ms however late the
    // next frame comes (a runner's hitch is not the view's doing). The worst run and the total are reported by every run,
    // passing or failing. Both bounds hold on every architecture: x64 used to fail on one blank sample, and that strictness
    // is given up on purpose for a measured bound. A blank that begins and ends between two samples is not seen at all.
    public sealed class BlankRun
    {
        // About the longest gap a person takes as unbroken (the 0.1 s limit for "instant"; six frames at 60 Hz): rows drawn a
        // frame or more behind a view scrolled faster than anyone can read are not seen as an empty conversation; longer is.
        public static readonly TimeSpan Bound = TimeSpan.FromMilliseconds(100);

        // All runs together (#8382's review: 90 ms blank, one drawn sample, 90 ms blank, over and over, passed the bound above
        // while a person would see the view flicker). A quarter of a second blank in one scroll to the end is long enough to be
        // noticed for itself, about a person's reaction time, and takes three runs near the bound above, which is a flicker and
        // not a late row. A fixed time, not a share of the burst: a slow runner stretches the burst, not what a person notices.
        public static readonly TimeSpan TotalBound = TimeSpan.FromMilliseconds(250);

        bool open;
        int frames;
        long first, previous;

        public int WorstFrames { get; private set; }
        public long WorstMs { get; private set; }
        public long TotalMs { get; private set; }
        public int Samples { get; private set; }
        public int Runs { get; private set; }
        public bool Exceeded => WorstMs > Bound.TotalMilliseconds;
        public bool TotalExceeded => TotalMs > TotalBound.TotalMilliseconds;

        // One sample of the surface; says why it is invalid for good, or null. scrolling: the burst or its tail, where a blank
        // view is measured; in the quiet after, nothing moves and a blank view is a flash, so it is invalid at once, as a broken
        // shape or no drawn history always is. rendered: taken on a rendered frame, not on a scroll event between two.
        public string? Observe(bool shape, bool drawnHistory, bool inView, bool scrolling, bool rendered, long ms)
        {
            var blank = shape && !inView;
            if (!(blank && scrolling)) { open = false; }
            else
            {
                if (!open) { open = true; frames = 0; first = previous = ms; Runs++; }
                Samples++;
                if (rendered) { frames++; }
                TotalMs += ms - previous;
                previous = ms;
                if (ms - first > WorstMs || (ms - first == WorstMs && frames > WorstFrames)) { (WorstMs, WorstFrames) = (ms - first, frames); }
            }
            return Exceeded ? "a blank run over the bound" : TotalExceeded ? "blank runs over the total bound" : !shape ? "broken shape"
                : blank ? (scrolling ? null : "blank in the quiet") : drawnHistory ? null : "no drawn history";
        }

        public override string ToString() =>
            $"worst blank run {WorstFrames} rendered frames over {WorstMs} ms, bound {Bound.TotalMilliseconds:0} ms; "
            + $"{TotalMs} ms blank in {Runs} runs, bound {TotalBound.TotalMilliseconds:0} ms; {Samples} blank samples";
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

// When a growing reply's follow has finished: every stored turn drawn again, no correction of ours on its way to the
// end, and the offset the same one step apart. A still offset alone is not enough: the pinned view holds still for a
// layout pass while its correction to the end is pending, and older history keeps drawing in batches after a reopen.
static class GrowthSettle
{
    public static bool Ready(int? drawn, int turns, bool moving, double before, double after) =>
        drawn == turns && !moving && Math.Abs(after - before) < 0.5;

    public static async Task<bool> Wait(Func<int?> drawn, int turns, Func<bool> moving, Func<double> offset,
        Func<TimeSpan, Task> delay, Func<TimeSpan> elapsed, TimeSpan step, TimeSpan timeout)
    {
        // Elapsed time, not requested delays: a busy dispatcher resumes a step late, and counted steps would overrun the cap.
        var deadline = elapsed() + timeout;
        while (elapsed() < deadline)
        {
            var before = offset();
            await delay(step);
            // A delay that resumes past the cap would read a state sampled after the timeout.
            if (elapsed() >= deadline) { break; }
            if (Ready(drawn(), turns, moving(), before, offset())) { return true; }
        }
        return false;
    }
}