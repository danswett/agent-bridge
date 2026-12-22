namespace AgentBridge.Quality;

// What the harness (quality/lab/update-lab.ps1) says it did. A phase's outcome is pass, fail,
// not-run, or invalid for a fault of the lab's own after the first offer; its detail is a
// fixed code or a version, never system text.
internal sealed record UpdateLabPhase(string Name, string Outcome, string Detail = "");

// One update the lab offered and then only watched: the feed override was pointed at Target at
// OfferedUtc, and the installed app and host read Target at ReachedUtc, or never did. From is
// the version the copy was on at the offer, which an offer it must not take is judged against.
internal sealed record UpdateLabUpdate(string Name, string Target, DateTimeOffset OfferedUtc, DateTimeOffset? ReachedUtc,
    int WaitSeconds, string AppAfter, string HostAfter, string From = "");

// Setup is everything before the candidate is first offered; After is what is checked once the
// last wait ended (still serving, uninstall, leftovers).
internal sealed record UpdateLabRun(IReadOnlyList<UpdateLabPhase> Setup, IReadOnlyList<UpdateLabUpdate> Updates, IReadOnlyList<UpdateLabPhase> After);

// #8399: what the lab must have watched to judge a run whole: readings for SettleMs past the last arrival,
// and the probe seen alive at the end (the after-phase ProbeAlive). The command always holds a run to it.
internal sealed record UpdateLabCoverage(long SettleMs = UpdateLabCoverage.SettleMsDefault)
{
    public const long SettleMsDefault = 30000;
}

internal sealed record UpdateLabUpdateResult(string Name, string Target, bool Reached, long? TookMs, string AppAfter, string HostAfter,
    long LongestHostAwayMs, long LongestWindowGoneMs, IReadOnlyList<UpdateLabGap> Gaps, string Expect = UpdateLabOffer.Reach);

// Kinds: for a fail, what each reason is, in the reasons' order, as "<offer>:<kind>" or
// "after:<phase>". A case's known gaps are named in the same words (UpdateLabCases).
internal sealed record UpdateLabResult(string Verdict, IReadOnlyList<string> Reasons, IReadOnlyList<UpdateLabUpdateResult> Updates,
    int Samples, long LongestSpacingMs)
{
    public IReadOnlyList<string> Kinds { get; init; } = [];
}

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
    // How far the wall clock may drift from the probe's own between two readings before neither can be trusted (#8522).
    public const long ClockSkewMs = 1000;
    // The after-phase in which the harness says the probe was still reading at the end.
    public const string ProbeAlive = "probe-alive";

    // What an update is held to when no case says otherwise: it arrives, app and host, within the limits.
    static readonly UpdateLabOffer Plain = new("", "", "");

    public static UpdateLabResult Judge(UpdateLabRun run, IReadOnlyList<UpdateLabSample> samples, long limitMs = LimitMs, long stallMs = StallMs,
        UpdateLabCase? @case = null, UpdateLabCoverage? coverage = null)
    {
        var spacing = UpdateLabIntervals.LongestSpacingMs(samples);
        UpdateLabOffer? Offer(UpdateLabUpdate update) => @case is null ? Plain : @case.Offers.FirstOrDefault(o => o.Name == update.Name);
        List<string> invalid = [.. run.Setup.Where(p => p.Outcome != "pass").Select(p => $"setup: {p.Name} {Said(p)}")];
        if (invalid.Count == 0 && run.Updates.Count == 0) invalid.Add("the candidate was never offered");
        // The harness ran something the case does not have: its record cannot be judged as that case.
        if (invalid.Count == 0 && run.Updates.Any(u => Offer(u) is null)) invalid.Add($"the harness recorded an offer that case {@case!.Name} does not make");
        if (invalid.Count == 0 && samples.Count == 0) invalid.Add("the outside probe recorded nothing");
        if (invalid.Count > 0) return new(Invalid, invalid, [], samples.Count, spacing);

        var host = UpdateLabIntervals.Gaps(samples, UpdateLabIntervals.HostAway, UpdateLabIntervals.HostServing);
        var window = UpdateLabIntervals.Gaps(samples, UpdateLabIntervals.WindowGone, s => s.Window);
        // #8454 P2a: a lab fault (the probe stalled, or the lab's own machinery failed after the first
        // offer) makes what the probe did not see unjudgeable, but never erases what was proven.
        var stalled = spacing > stallMs;
        // #8399: the probe must have watched the whole update, from before the first offer (P2b, and no
        // stall between) through the settle time after the last arrival, and be seen alive at the end.
        List<string> unwatched = [];
        if (coverage is not null)
        {
            var last = run.Updates.Where(u => Offer(u)!.Expect != UpdateLabOffer.Stay && u.ReachedUtc is not null)
                .OrderBy(u => u.ReachedUtc!.Value).LastOrDefault();
            var settled = last is null ? 0 : (long)(samples[^1].Utc - last.ReachedUtc!.Value).TotalMilliseconds;
            if (last is not null && settled < coverage.SettleMs)
                unwatched.Add($"the lab did not watch the whole update: the readings stopped {Math.Max(settled, 0)} ms after {last.Name} arrived (at least {coverage.SettleMs} ms)");
            if (!run.After.Any(p => p.Name == ProbeAlive)) unwatched.Add("the lab did not watch the whole update: the probe was not seen alive at the end");
        }
        // #8522: offers, arrivals and the settle time are placed by the wall clock; if it jumped against the
        // probe's own clock, no stretch it places was watched, so nothing it places can pass.
        var skew = Enumerable.Range(1, samples.Count - 1)
            .Select(k => Math.Abs((long)(samples[k].Utc - samples[k - 1].Utc).TotalMilliseconds - (samples[k].T - samples[k - 1].T))).DefaultIfEmpty(0).Max();
        if (skew > ClockSkewMs) unwatched.Add($"the wall clock moved {skew} ms apart from the probe's own clock between two readings (at most {ClockSkewMs} ms)");
        var labFault = stalled || unwatched.Count > 0 || run.After.Any(p => p.Outcome == "invalid");
        // A stretch was watched when the probe never went longer than the stall limit across it.
        bool Watched(DateTimeOffset from, DateTimeOffset to)
        {
            for (var k = 1; k < samples.Count; k++)
                if (samples[k].Utc > from && samples[k - 1].Utc < to && samples[k].T - samples[k - 1].T > stallMs) return false;
            return true;
        }
        // The longest stretch of a gap the probe watched without a stall: a stall splits the gap, and
        // the stretch after it counts from the first reading that showed the gap still open.
        long WatchedFrom(UpdateLabGap gap)
        {
            long from = gap.StartMs, longest = 0;
            for (var k = 1; k < samples.Count && samples[k].T <= gap.EndMs; k++)
            {
                if (samples[k].T <= gap.StartMs) continue;
                if (samples[k].T - samples[k - 1].T > stallMs) from = samples[k].T;
                longest = Math.Max(longest, samples[k].T - from);
            }
            return longest;
        }
        List<string> failed = [], kinds = [];
        // #8454 P2b: one reading is not a baseline.
        if (samples.Count(s => s.Utc <= run.Updates[0].OfferedUtc) < 2) invalid.Add("the outside probe had fewer than two readings by the first offer");
        List<UpdateLabUpdateResult> updates = [];
        for (var i = 0; i < run.Updates.Count; i++)
        {
            var update = run.Updates[i];
            var offer = Offer(update)!;
            void Failed(string kind, string what) { kinds.Add($"{update.Name}:{kind}"); failed.Add($"{update.Name}: {what}"); }
            bool On(string version) => (!offer.App || update.AppAfter == version) && update.HostAfter == version;
            var read = offer.App ? $"app {Or(update.AppAfter)}, host {Or(update.HostAfter)}" : $"host {Or(update.HostAfter)}, the app being closed";
            // A gap belongs to every update it overlaps: one still open at an offer is not lost between them.
            var until = i + 1 < run.Updates.Count ? run.Updates[i + 1].OfferedUtc : DateTimeOffset.MaxValue;
            bool Mine(UpdateLabGap gap) => gap.EndUtc > update.OfferedUtc && gap.StartUtc < until;
            UpdateLabGap[] mine = [.. host.Where(Mine), .. window.Where(Mine)];
            var away = UpdateLabIntervals.LongestMs(mine.Where(g => g.Kind == UpdateLabIntervals.HostAway));
            var gone = UpdateLabIntervals.LongestMs(mine.Where(g => g.Kind == UpdateLabIntervals.WindowGone));
            var stay = offer.Expect == UpdateLabOffer.Stay;
            var reached = !stay && update.ReachedUtc is not null;
            updates.Add(new(update.Name, update.Target, reached, reached ? (long)(update.ReachedUtc!.Value - update.OfferedUtc).TotalMilliseconds : null,
                update.AppAfter, update.HostAfter, away, gone, mine, offer.Expect));
            // An offer the copy must not take, or must come back from: it ends where it began.
            if (stay) { if (!On(update.From)) Failed("moved", $"ended on {read}, not on {Or(update.From)} where it was before the offer"); }
            else if (!reached) Failed("never-reached", $"never reached {update.Target} within {update.WaitSeconds} s (last read: {read})");
            else if (!On(update.Target)) Failed("settled-elsewhere", $"settled on {read}, not {update.Target}");
            // #8454 P2b: a pass needs readings up to the moment the update landed, not only before it.
            else if (samples[^1].Utc < update.ReachedUtc!.Value)
                invalid.Add($"{update.Name}: the outside probe has no reading from when it reached {update.Target} or later");
            // Only what the probe watched proves a length: a closed gap watched end to end, its whole length;
            // any other, as a floor, the stretch it watched without a stall from where the gap began (#8522).
            // So a proven outage stays a fail whatever the lab does after it (stalls, ends, or the probe dies).
            (long Ms, bool Floor) Proven(string kind) => mine.Where(g => g.Kind == kind)
                .Select(g => !g.Open && Watched(g.StartUtc, g.EndUtc) ? (g.LengthMs, false) : (WatchedFrom(g), true))
                .OrderByDescending(p => p.Item1).ThenBy(p => p.Item2).FirstOrDefault();
            var (provenAway, awayFloor) = Proven(UpdateLabIntervals.HostAway);
            var (provenGone, goneFloor) = Proven(UpdateLabIntervals.WindowGone);
            if (offer.Timed && provenAway > limitMs) Failed("host-away", $"the host was away {(awayFloor ? "at least " : "")}{provenAway} ms (limit {limitMs} ms)");
            if (offer.Timed && offer.Window && provenGone > limitMs) Failed("window-gone", $"the app window was gone {(goneFloor ? "at least " : "")}{provenGone} ms (limit {limitMs} ms)");
            // Still away at the end is never right, timed or not, but only a lab that did not fail can say so;
            // a window that is not there by the case's own staging is not judged.
            string[] open = [.. mine.Where(g => g.Open && (offer.Window || g.Kind != UpdateLabIntervals.WindowGone)).Select(g => g.Kind)];
            if (!labFault && open.Length > 0) Failed("still-away", $"{string.Join(" and ", open)} had not ended when the readings stopped");
        }
        // A probe that stalled measured too little to judge the rest by: what it did see is still reported, as numbers.
        if (stalled) invalid.Add($"the outside probe went {spacing} ms without a reading (at most {stallMs} ms)");
        invalid.AddRange(unwatched);
        foreach (var p in run.After.Where(p => p.Outcome is not ("pass" or "invalid"))) { kinds.Add($"after:{p.Name}"); failed.Add($"after: {p.Name} {Said(p)}"); }
        // A lab fault is not the candidate's, so it names no kind: Kinds stays the failed reasons', in their order.
        invalid.AddRange(run.After.Where(p => p.Outcome == "invalid").Select(p => $"after: {p.Name} {NotChecked(p)}"));
        return new(failed.Count > 0 ? Fail : invalid.Count > 0 ? Invalid : Pass, [.. failed, .. invalid], updates, samples.Count, spacing) { Kinds = kinds };
    }

    // Whether the job fails (#8399): never while recording; under gate only a fail blocks, and
    // only this candidate. An invalid run did not judge the candidate, so it blocks nothing,
    // on the first attempt or the second.
    // Given a case's standing instead (UpdateLabCases.Standing), a known gap and a closed one block nothing either.
    public static int ExitCode(string verdict, string mode) => mode switch
    {
        "record" => 0,
        "gate" => verdict == Fail ? 1 : 0,
        _ => throw new ArgumentException($"mode must be record or gate, not '{mode}'."),
    };

    // An invalid run is run once more on a fresh runner (the workflow's retry job), and that run's
    // verdict is the final one. Invalid twice: the lab could not judge this candidate at all. The
    // lab's design (#8399, "How a failing lab blocks") has that candidate ship marked "lab not
    // run": an unusable lab must not hold every release, and it is not a pass either, so it is
    // said in its own words and as a warning on the run, under record and under gate alike.
    public const int Attempts = 2;

    public static bool Final(string verdict, int attempt) => verdict != Invalid || attempt >= Attempts;

    public static string Headline(string verdict, string mode, int attempt = 1) => verdict switch
    {
        Pass => "pass",
        UpdateLabCases.KnownGap => "known gap (fails today as expected, until #8397 lands: not blocked)",
        UpdateLabCases.GapClosed => "pass, and a known gap has closed: this case's expectation of today is out of date",
        Fail => mode == "gate" ? "fail: this candidate is blocked" : "fail (recorded only: the lab is not gating)",
        _ when attempt < Attempts => "lab not run (invalid: the candidate was not judged)",
        _ => mode == "gate" ? "lab not run twice (invalid again on a fresh runner): not judged, so not blocked, and not a pass"
            : "lab not run twice (invalid again on a fresh runner: the candidate was not judged)",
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
