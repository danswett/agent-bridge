namespace AgentBridge.Quality;

// What the harness (quality/lab/update-lab.ps1) says it did. A phase's outcome is pass, fail,
// not-run, or invalid for a fault of the lab's own after the first offer; its detail is a
// fixed code or a version, never system text.
internal sealed record UpdateLabPhase(string Name, string Outcome, string Detail = "");

// One update the lab offered and then only watched: the feed override was pointed at Target at
// OfferedUtc, and the installed app and host read Target at ReachedUtc, or never did.
internal sealed record UpdateLabUpdate(string Name, string Target, DateTimeOffset OfferedUtc, DateTimeOffset? ReachedUtc,
    int WaitSeconds, string AppAfter, string HostAfter);

// Setup is everything before the candidate is first offered; After is what is checked once the
// last wait ended (still serving, uninstall, leftovers).
internal sealed record UpdateLabRun(IReadOnlyList<UpdateLabPhase> Setup, IReadOnlyList<UpdateLabUpdate> Updates, IReadOnlyList<UpdateLabPhase> After);

internal sealed record UpdateLabUpdateResult(string Name, string Target, bool Reached, long? TookMs, string AppAfter, string HostAfter,
    long LongestHostAwayMs, long LongestWindowGoneMs, IReadOnlyList<UpdateLabGap> Gaps);

internal sealed record UpdateLabResult(string Verdict, IReadOnlyList<string> Reasons, IReadOnlyList<UpdateLabUpdateResult> Updates,
    int Samples, long LongestSpacingMs);

// The lab's three verdicts (#8399):
//   invalid  the harness or the runner failed before the candidate was exercised, the lab's own
//            machinery failed after it, or the probe's readings cannot carry a judgement, and nothing
//            was proven against the candidate. The candidate was not judged: "lab not run".
//   fail     the candidate was offered and the product did not do what the owner's rules ask
//            (#8397): it never reached the version, came back on another one, was away longer
//            than the limit, or was not healthy or removable afterwards.
//   pass     neither.
// A setup phase is the published N-1 and the lab's own machinery, so its failure is never the
// candidate's: only what happens from the first offer on can fail a candidate.
internal static class UpdateLabVerdict
{
    public const string Pass = "pass", Fail = "fail", Invalid = "invalid";
    // #8397 D8: the host is never away for more than 5 s, the window never gone for more than 5 s.
    public const long LimitMs = 5000;
    // The probe reads every 100 ms. One that went this long without a reading saw too little.
    public const long StallMs = 2000;

    public static UpdateLabResult Judge(UpdateLabRun run, IReadOnlyList<UpdateLabSample> samples, long limitMs = LimitMs, long stallMs = StallMs)
    {
        var spacing = UpdateLabIntervals.LongestSpacingMs(samples);
        List<string> invalid = [.. run.Setup.Where(p => p.Outcome != "pass").Select(p => $"setup: {p.Name} {Said(p)}")];
        if (invalid.Count == 0 && run.Updates.Count == 0) invalid.Add("the candidate was never offered");
        if (invalid.Count == 0 && samples.Count == 0) invalid.Add("the outside probe recorded nothing");
        if (invalid.Count > 0) return new(Invalid, invalid, [], samples.Count, spacing);

        var host = UpdateLabIntervals.Gaps(samples, UpdateLabIntervals.HostAway, UpdateLabIntervals.HostServing);
        var window = UpdateLabIntervals.Gaps(samples, UpdateLabIntervals.WindowGone, s => s.Window);
        // #8454 P2a: a lab fault (the probe stalled, or the lab's own machinery failed after the first
        // offer) makes what the probe did not see unjudgeable, but never erases what was proven.
        var stalled = spacing > stallMs;
        var labFault = stalled || run.After.Any(p => p.Outcome == "invalid");
        // A stretch was watched when the probe never went longer than the stall limit across it.
        bool Watched(DateTimeOffset from, DateTimeOffset to)
        {
            for (var k = 1; k < samples.Count; k++)
                if (samples[k].Utc > from && samples[k - 1].Utc < to && samples[k].T - samples[k - 1].T > stallMs) return false;
            return true;
        }
        List<string> failed = [];
        // #8454 P2b: one reading is not a baseline.
        if (samples.Count(s => s.Utc <= run.Updates[0].OfferedUtc) < 2) invalid.Add("the outside probe had fewer than two readings by the first offer");
        List<UpdateLabUpdateResult> updates = [];
        for (var i = 0; i < run.Updates.Count; i++)
        {
            var update = run.Updates[i];
            // A gap belongs to every update it overlaps: one still open at an offer is not lost between them.
            var until = i + 1 < run.Updates.Count ? run.Updates[i + 1].OfferedUtc : DateTimeOffset.MaxValue;
            bool Mine(UpdateLabGap gap) => gap.EndUtc > update.OfferedUtc && gap.StartUtc < until;
            UpdateLabGap[] mine = [.. host.Where(Mine), .. window.Where(Mine)];
            var away = UpdateLabIntervals.LongestMs(mine.Where(g => g.Kind == UpdateLabIntervals.HostAway));
            var gone = UpdateLabIntervals.LongestMs(mine.Where(g => g.Kind == UpdateLabIntervals.WindowGone));
            var reached = update.ReachedUtc is not null;
            updates.Add(new(update.Name, update.Target, reached, reached ? (long)(update.ReachedUtc!.Value - update.OfferedUtc).TotalMilliseconds : null,
                update.AppAfter, update.HostAfter, away, gone, mine));
            if (!reached)
                failed.Add($"{update.Name}: never reached {update.Target} within {update.WaitSeconds} s (last read: app {Or(update.AppAfter)}, host {Or(update.HostAfter)})");
            else if (update.AppAfter != update.Target || update.HostAfter != update.Target)
                failed.Add($"{update.Name}: settled on app {Or(update.AppAfter)}, host {Or(update.HostAfter)}, not {update.Target}");
            // #8454 P2b: a pass needs readings up to the moment the update landed, not only before it.
            else if (samples[^1].Utc < update.ReachedUtc!.Value)
                invalid.Add($"{update.Name}: the outside probe has no reading from when it reached {update.Target} or later");
            // Only a gap the probe watched from end to end proves its length; an open one also needs a lab that did not fail.
            UpdateLabGap[] proven = [.. mine.Where(g => !g.Open && Watched(g.StartUtc, g.EndUtc))];
            var provenAway = UpdateLabIntervals.LongestMs(proven.Where(g => g.Kind == UpdateLabIntervals.HostAway));
            var provenGone = UpdateLabIntervals.LongestMs(proven.Where(g => g.Kind == UpdateLabIntervals.WindowGone));
            if (provenAway > limitMs) failed.Add($"{update.Name}: the host was away {provenAway} ms (limit {limitMs} ms)");
            if (provenGone > limitMs) failed.Add($"{update.Name}: the app window was gone {provenGone} ms (limit {limitMs} ms)");
            if (!labFault && mine.Any(g => g.Open)) failed.Add($"{update.Name}: {string.Join(" and ", mine.Where(g => g.Open).Select(g => g.Kind))} had not ended when the readings stopped");
        }
        // A probe that stalled measured too little to judge the rest by: what it did see is still reported, as numbers.
        if (stalled) invalid.Add($"the outside probe went {spacing} ms without a reading (at most {stallMs} ms)");
        failed.AddRange(run.After.Where(p => p.Outcome is not ("pass" or "invalid")).Select(p => $"after: {p.Name} {Said(p)}"));
        invalid.AddRange(run.After.Where(p => p.Outcome == "invalid").Select(p => $"after: {p.Name} {NotChecked(p)}"));
        return new(failed.Count > 0 ? Fail : invalid.Count > 0 ? Invalid : Pass, [.. failed, .. invalid], updates, samples.Count, spacing);
    }

    // Whether the job fails (#8399): never while recording; under gate only a fail blocks, and
    // only this candidate. An invalid run did not judge the candidate, so it blocks nothing.
    public static int ExitCode(string verdict, string mode) => mode switch
    {
        "record" => 0,
        "gate" => verdict == Fail ? 1 : 0,
        _ => throw new ArgumentException($"mode must be record or gate, not '{mode}'."),
    };

    public static string Headline(string verdict, string mode) => verdict switch
    {
        Pass => "pass",
        Fail => mode == "gate" ? "fail: this candidate is blocked" : "fail (recorded only: the lab is not gating)",
        _ => "lab not run (invalid: the candidate was not judged)",
    };

    // A lab fault is said as what it is, so a run the lab could not check is never read as a product result.
    static string NotChecked(UpdateLabPhase phase)
    {
        var what = phase.Name.Contains("relay", StringComparison.Ordinal) ? "lab relay" : "lab fault";
        return phase.Detail.Length == 0 ? $"not checked: {what}" : $"not checked: {what} ({phase.Detail})";
    }

    static string Said(UpdateLabPhase phase) => phase.Detail.Length == 0 ? phase.Outcome : $"{phase.Outcome} ({phase.Detail})";
    static string Or(string version) => version.Length == 0 ? "unread" : version;
}
