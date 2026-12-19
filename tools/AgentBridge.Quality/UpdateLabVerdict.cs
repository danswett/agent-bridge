namespace AgentBridge.Quality;

// What the harness (quality/lab/update-lab.ps1) says it did. A phase's outcome is pass, fail or
// not-run; its detail is a fixed code or a version, never system text.
internal sealed record UpdateLabPhase(string Name, string Outcome, string Detail = "");

// One update the lab offered and then only watched: the feed override was pointed at Target at
// OfferedUtc, and the installed app and host read Target at ReachedUtc, or never did. From is
// the version the copy was on at the offer, which an offer it must not take is judged against.
// Complete: the harness watched the offer to its end (the version was reached, or the whole wait
// ran out). One it did not is recorded all the same, and proves nothing by what it lacks.
internal sealed record UpdateLabUpdate(string Name, string Target, DateTimeOffset OfferedUtc, DateTimeOffset? ReachedUtc,
    int WaitSeconds, string AppAfter, string HostAfter, string From = "", bool Complete = true);

// Setup is everything before the candidate is first offered; After is what is checked once the
// last wait ended (still serving, uninstall, leftovers); an After phase the lab could not look at
// is "not-checked", which is nobody's failure. Lab is the lab's own machinery from the first
// offer on: staging for a later offer, the harness itself, the probe at the end.
internal sealed record UpdateLabRun(IReadOnlyList<UpdateLabPhase> Setup, IReadOnlyList<UpdateLabUpdate> Updates, IReadOnlyList<UpdateLabPhase> After,
    IReadOnlyList<UpdateLabPhase>? Lab = null);

// What the probe must have watched for a run to pass: readings from before the first offer
// (BaselineReadings of them), on until SettleMs after the last version arrived, and its process
// seen alive at the end (the harness's lab phase "probe-alive"). The spacing between readings is
// held to the stall bound everywhere, with or without this.
internal sealed record UpdateLabCoverage(int BaselineReadings = 20, long SettleMs = 30000);

internal sealed record UpdateLabUpdateResult(string Name, string Target, bool Reached, long? TookMs, string AppAfter, string HostAfter,
    long LongestHostAwayMs, long LongestWindowGoneMs, IReadOnlyList<UpdateLabGap> Gaps, string Expect = UpdateLabOffer.Reach);

// Kinds: for a fail, what each reason is, in the reasons' order, as "<offer>:<kind>" or
// "after:<phase>". A case's known gaps are named in the same words (UpdateLabCases).
internal sealed record UpdateLabResult(string Verdict, IReadOnlyList<string> Reasons, IReadOnlyList<UpdateLabUpdateResult> Updates,
    int Samples, long LongestSpacingMs)
{
    public IReadOnlyList<string> Kinds { get; init; } = [];
    // Set when the probe stalled and the run is a fail all the same: what the stall hid is not in Reasons.
    public string? Stalled { get; init; }
    // The lab's own troubles from the first offer on, and what it could not check: said beside a
    // verdict that does not rest on them, never as the product's failure.
    public IReadOnlyList<string> Beside { get; init; } = [];
}

// The lab's three verdicts (#8399):
//   invalid  the harness or the runner failed before the candidate was exercised, or the probe's
//            readings cannot carry a judgement. The candidate was not judged: "lab not run".
//            A probe that stalled never hides a fail: what the harness read, and every gap whose
//            own readings were not interrupted, is judged as it is, and the stall is said beside it.
//   fail     the candidate was offered and the product did not do what the owner's rules ask
//            (#8397): it never reached the version, came back on another one, was away longer
//            than the limit, or was not healthy or removable afterwards.
//   pass     neither.
// Who a failure belongs to goes by phase and by evidence. Before the first offer everything is
// the published N-1 and the lab's own machinery: any failure there is the lab's, and invalid.
// From the first offer on, what the product did is judged on the evidence there is: a version
// never reached in a wait that ran to its end, a copy settled elsewhere, a gap over the limit
// with good readings either side and no stall inside it, a host or window still away at the end
// of an offer watched to its end. Any of those is a fail whatever went wrong around it. What goes
// wrong on the lab's side after the offer (the harness, staging, a stalled or dead probe, readings
// that did not cover the update) is said beside the verdict, and makes the run invalid only when
// no such evidence is left: a lab that did not watch the whole update cannot pass it.
internal static class UpdateLabVerdict
{
    public const string Pass = "pass", Fail = "fail", Invalid = "invalid";
    // #8397 D8: the host is never away for more than 5 s, the window never gone for more than 5 s.
    public const long LimitMs = 5000;
    // The probe reads every 100 ms. One that went this long without a reading saw too little.
    public const long StallMs = 2000;

    // What an update is held to when no case says otherwise: it arrives, app and host, within the limits.
    static readonly UpdateLabOffer Plain = new("", "", "");

    // The lab phase that voids a run whatever else it shows: the probe's own end of the pipe kept
    // a restarted host from claiming its name, so every "host away" in the readings may be the probe's doing.
    public const string ProbeHeldPipe = "probe-held-pipe", ProbeAlive = "probe-alive", NotChecked = "not-checked";

    // coverage: null judges the readings as they are (the arithmetic's own tests); the command always gives one.
    public static UpdateLabResult Judge(UpdateLabRun run, IReadOnlyList<UpdateLabSample> samples, long limitMs = LimitMs, long stallMs = StallMs,
        UpdateLabCase? @case = null, UpdateLabCoverage? coverage = null)
    {
        var lab = run.Lab ?? [];
        var spacing = UpdateLabIntervals.LongestSpacingMs(samples);
        UpdateLabOffer? Offer(UpdateLabUpdate update) => @case is null ? Plain : @case.Offers.FirstOrDefault(o => o.Name == update.Name);
        List<string> invalid = [.. run.Setup.Where(p => p.Outcome != "pass").Select(p => $"setup: {p.Name} {Said(p)}")];
        if (invalid.Count == 0 && run.Updates.Count == 0) invalid.Add("the candidate was never offered");
        // The harness ran something the case does not have: its record cannot be judged as that case.
        if (invalid.Count == 0 && run.Updates.Any(u => Offer(u) is null)) invalid.Add($"the harness recorded an offer that case {@case!.Name} does not make");
        if (invalid.Count == 0 && lab.Any(p => p.Name == ProbeHeldPipe && p.Outcome != "pass"))
            invalid.Add("the host claimed its pipe only once the probe had let go of it: the probe was in the host's way, so its readings judge nothing");
        if (invalid.Count > 0) return new(Invalid, invalid, [], samples.Count, spacing);

        var host = UpdateLabIntervals.Gaps(samples, UpdateLabIntervals.HostAway, UpdateLabIntervals.HostServing);
        var window = UpdateLabIntervals.Gaps(samples, UpdateLabIntervals.WindowGone, s => s.Window);
        List<string> failed = [], kinds = [];
        // For each failure, whether a stalled probe could have made it up: only a gap it stalled inside.
        List<bool> sure = [];
        // A gap is measured from the good reading before it to the good reading after it. One the
        // probe stalled inside may have ended unseen, so its length proves nothing.
        bool Unbroken(UpdateLabGap gap)
        {
            for (var s = 1; s < samples.Count; s++)
                if (samples[s].T - samples[s - 1].T > stallMs && samples[s - 1].T >= gap.StartMs && samples[s].T <= gap.EndMs) return false;
            return true;
        }
        List<UpdateLabUpdateResult> updates = [];
        for (var i = 0; i < run.Updates.Count; i++)
        {
            var update = run.Updates[i];
            var offer = Offer(update)!;
            void Failed(string kind, string what, bool proved = true) { kinds.Add($"{update.Name}:{kind}"); failed.Add($"{update.Name}: {what}"); sure.Add(proved); }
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
            // A version read that is neither where the copy began nor nothing is evidence however short the watch was.
            var elsewhere = (offer.App && update.AppAfter.Length > 0 && update.AppAfter != update.From) || (update.HostAfter.Length > 0 && update.HostAfter != update.From);
            // An offer the copy must not take, or must come back from: it ends where it began.
            if (stay) { if (!On(update.From)) Failed("moved", $"ended on {read}, not on {Or(update.From)} where it was before the offer", update.Complete || elsewhere); }
            else if (!reached) Failed("never-reached", $"never reached {update.Target} within {update.WaitSeconds} s (last read: {read})", update.Complete);
            else if (!On(update.Target)) Failed("settled-elsewhere", $"settled on {read}, not {update.Target}");
            bool Proved(string kind) => mine.Any(g => g.Kind == kind && g.LengthMs > limitMs && Unbroken(g));
            if (offer.Timed && away > limitMs) Failed("host-away", $"the host was away {away} ms (limit {limitMs} ms)", Proved(UpdateLabIntervals.HostAway));
            if (offer.Timed && offer.Window && gone > limitMs) Failed("window-gone", $"the app window was gone {gone} ms (limit {limitMs} ms)", Proved(UpdateLabIntervals.WindowGone));
            // Still away at the end is never right, timed or not; a window that is not there by the case's own staging is not judged.
            string[] open = [.. mine.Where(g => g.Open && (offer.Window || g.Kind != UpdateLabIntervals.WindowGone)).Select(g => g.Kind)];
            // A watch cut short may have stopped in the middle of a switch that was about to end.
            if (open.Length > 0) Failed("still-away", $"{string.Join(" and ", open)} had not ended when the readings stopped", update.Complete);
        }
        List<string> beside = [];
        foreach (var p in run.After.Where(p => p.Outcome != "pass"))
        {
            // What the lab could not look at (its own relay stand-in down) is not the product's failure.
            if (p.Outcome == NotChecked) { beside.Add($"after: {p.Name} not checked{(p.Detail.Length > 0 ? $" ({p.Detail})" : "")}"); continue; }
            kinds.Add($"after:{p.Name}"); failed.Add($"after: {p.Name} {Said(p)}"); sure.Add(true);
        }

        // The lab's side, from the first offer on. Any of it leaves a pass unproven.
        var stall = spacing > stallMs ? $"the outside probe went {spacing} ms without a reading (at most {stallMs} ms)" : null;
        List<string> unwatched = [];
        if (stall is not null) unwatched.Add(stall);
        if (samples.Count == 0) unwatched.Add("the outside probe recorded nothing");
        unwatched.AddRange(lab.Where(p => p.Outcome != "pass").Select(p => $"lab: {p.Name} {Said(p)}"));
        unwatched.AddRange(run.Updates.Where(u => !u.Complete).Select(u => $"{u.Name}: the lab stopped watching before the wait for it was over"));
        if (coverage is not null && samples.Count > 0)
        {
            const string not = "the lab did not watch the whole update: ";
            var baseline = samples.Count(s => s.Utc < run.Updates[0].OfferedUtc);
            if (baseline < coverage.BaselineReadings) unwatched.Add($"{not}{baseline} readings before the first offer (at least {coverage.BaselineReadings})");
            if (run.Updates.LastOrDefault(u => u.ReachedUtc is not null) is { } last && (long)(samples[^1].Utc - last.ReachedUtc!.Value).TotalMilliseconds is var settled && settled < coverage.SettleMs)
                unwatched.Add($"{not}the readings stopped {Math.Max(settled, 0)} ms after {last.Name} arrived (at least {coverage.SettleMs} ms)");
            if (!lab.Any(p => p.Name == ProbeAlive && p.Outcome == "pass")) unwatched.Add($"{not}the probe was not seen alive at the end");
        }
        if (unwatched.Count > 0)
        {
            // A product's fail is never hidden as "lab not run": what is proved stands, and the lab's
            // troubles are said beside it. With nothing proved the run is undecided, and invalid;
            // what the probe did see is still reported as numbers.
            int[] kept = [.. Enumerable.Range(0, failed.Count).Where(i => sure[i])];
            if (kept.Length == 0) return new(Invalid, unwatched, updates, samples.Count, spacing) { Beside = beside };
            return new(Fail, [.. kept.Select(i => failed[i])], updates, samples.Count, spacing)
                { Kinds = [.. kept.Select(i => kinds[i])], Stalled = stall, Beside = [.. unwatched.Where(u => u != stall), .. beside] };
        }
        return new(failed.Count > 0 ? Fail : Pass, failed, updates, samples.Count, spacing) { Kinds = kinds, Beside = beside };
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

    static string Said(UpdateLabPhase phase) => phase.Detail.Length == 0 ? phase.Outcome : $"{phase.Outcome} ({phase.Detail})";
    static string Or(string version) => version.Length == 0 ? "unread" : version;
}
