using AgentBridge.Quality;
using static AgentBridge.Quality.UpdateLabIntervals;

public sealed class UpdateLabVerdictTests
{
    static readonly DateTimeOffset Start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    // One reading per character every 100 ms: '.' serving with a window, 'h' host process and pipe
    // gone, 'p' the pipe alone not answering, 'w' no window, 'x' neither host nor window.
    static UpdateLabSample[] Readings(string states, long step = 100) => [.. states.Select((c, i) =>
        new UpdateLabSample(i * step, Start.AddMilliseconds(i * step), c is not ('h' or 'x'), c is '.' or 'w', c is '.' or 'h' or 'p'))];

    static UpdateLabUpdate Update(string name, string target, int offeredMs, int? reachedMs, string? app = null, string? host = null) =>
        new(name, target, Start.AddMilliseconds(offeredMs), reachedMs is { } at ? Start.AddMilliseconds(at) : null, 1200, app ?? target, host ?? target);

    static UpdateLabRun Run(params UpdateLabUpdate[] updates) =>
        new([new("install", "pass", "0.1.1")], updates, [new("uninstall", "pass")]);

    [Fact]
    public void A_gap_runs_from_the_last_good_reading_to_the_next_good_one_and_is_never_rounded_down()
    {
        var gap = Assert.Single(Gaps(Readings("..hhh.."), HostAway, HostServing));
        Assert.Equal((100, 500, 400, 200, false), (gap.StartMs, gap.EndMs, gap.LengthMs, gap.SeenMs, gap.Open));
        Assert.Equal((Start.AddMilliseconds(100), Start.AddMilliseconds(500)), (gap.StartUtc, gap.EndUtc));
        Assert.Equal(HostAway, gap.Kind);
        Assert.Empty(Gaps(Readings("......"), HostAway, HostServing));
        Assert.Empty(Gaps([], HostAway, HostServing));
    }

    [Fact]
    public void Separate_gaps_stay_separate_and_one_reading_is_still_a_gap()
    {
        var gaps = Gaps(Readings(".h..hh."), HostAway, HostServing);
        Assert.Equal([(0L, 200L, 0L), (300L, 600L, 100L)], gaps.Select(g => (g.StartMs, g.EndMs, g.SeenMs)));
        Assert.Equal(300, LongestMs(gaps));
        Assert.Equal(0, LongestMs([]));
    }

    [Fact]
    public void A_gap_at_either_end_is_counted_from_the_readings_there_and_an_unended_one_is_open()
    {
        var gaps = Gaps(Readings("hh..hh"), HostAway, HostServing);
        Assert.Equal([(0L, 200L, 100L, false), (300L, 500L, 100L, true)], gaps.Select(g => (g.StartMs, g.EndMs, g.SeenMs, g.Open)));
        var all = Assert.Single(Gaps(Readings("hhh"), HostAway, HostServing));
        Assert.Equal((0, 200, true), (all.StartMs, all.EndMs, all.Open));
    }

    [Fact]
    public void A_host_whose_pipe_does_not_answer_is_away_and_the_window_is_judged_on_its_own()
    {
        var readings = Readings("..pp.ww.x.");
        Assert.Equal([(100L, 400L), (700L, 900L)], Gaps(readings, HostAway, HostServing).Select(g => (g.StartMs, g.EndMs)));
        Assert.Equal([(400L, 700L), (700L, 900L)], Gaps(readings, WindowGone, s => s.Window).Select(g => (g.StartMs, g.EndMs)));
        Assert.False(HostServing(new(0, Start, HostProcess: false, HostPipe: true, Window: true)));
    }

    [Fact]
    public void Readings_that_go_back_in_time_are_refused_and_the_longest_silence_is_reported()
    {
        UpdateLabSample[] back = [new(200, Start, true, true, true), new(100, Start, true, true, true)];
        Assert.Contains("not monotonic", Assert.Throws<InvalidDataException>(() => Gaps(back, HostAway, HostServing)).Message);
        UpdateLabSample[] sparse = [new(0, Start, true, true, true), new(100, Start, true, true, true), new(900, Start, true, true, true), new(1000, Start, true, true, true)];
        Assert.Equal(800, LongestSpacingMs(sparse));
        Assert.Equal(0, LongestSpacingMs([]));
        Assert.Equal(0, LongestSpacingMs([sparse[0]]));
    }

    [Fact]
    public void Two_updates_that_arrive_within_the_limit_pass_with_each_gap_under_its_own_update()
    {
        var result = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, 900), Update("n+1", "0.1.3", 1000, 1900)),
            Readings("...hh.ww......xx...."), limitMs: 300);
        Assert.Equal((UpdateLabVerdict.Pass, 20, 100L), (result.Verdict, result.Samples, result.LongestSpacingMs));
        Assert.Empty(result.Reasons);
        Assert.Equal([("n", true, 700L, 300L, 300L, 2), ("n+1", true, 900L, 300L, 300L, 2)],
            result.Updates.Select(u => (u.Name, u.Reached, u.TookMs!.Value, u.LongestHostAwayMs, u.LongestWindowGoneMs, u.Gaps.Count)));
    }

    [Fact]
    public void A_gap_one_millisecond_over_the_limit_fails_only_the_update_it_fell_under()
    {
        var run = Run(Update("n", "0.1.2", 200, 900), Update("n+1", "0.1.3", 1000, 1900));
        var result = UpdateLabVerdict.Judge(run, Readings("...hh.ww......xx...."), limitMs: 299);
        Assert.Equal(UpdateLabVerdict.Fail, result.Verdict);
        Assert.Equal(["n: the host was away 300 ms (limit 299 ms)", "n: the app window was gone 300 ms (limit 299 ms)",
            "n+1: the host was away 300 ms (limit 299 ms)", "n+1: the app window was gone 300 ms (limit 299 ms)"], result.Reasons);
        var window = UpdateLabVerdict.Judge(run, Readings("......www..........."), limitMs: 300);
        Assert.Equal(["n: the app window was gone 400 ms (limit 300 ms)"], window.Reasons);
        Assert.Equal((0, 400), (window.Updates[0].LongestHostAwayMs, window.Updates[0].LongestWindowGoneMs));
        Assert.Empty(window.Updates[1].Gaps);
    }

    [Fact]
    public void A_product_that_never_updates_or_settles_elsewhere_fails_with_what_was_last_read()
    {
        var never = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, null, app: "0.1.1", host: "")), Readings("......"));
        Assert.Equal(UpdateLabVerdict.Fail, never.Verdict);
        Assert.Equal(["n: never reached 0.1.2 within 1200 s (last read: app 0.1.1, host unread)"], never.Reasons);
        Assert.Equal((false, null), (never.Updates[0].Reached, never.Updates[0].TookMs));
        var split = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, 400, host: "0.1.1")), Readings("......"));
        Assert.Equal(["n: settled on app 0.1.2, host 0.1.1, not 0.1.2"], split.Reasons);
        var app = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, 400, app: "0.1.1")), Readings("......"));
        Assert.Equal(["n: settled on app 0.1.1, host 0.1.2, not 0.1.2"], app.Reasons);
    }

    [Fact]
    public void A_gap_still_open_at_an_offer_or_at_the_end_is_charged_and_one_before_the_offer_is_not()
    {
        var open = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 300, 500)), Readings(".hh..h..xx"));
        Assert.Equal(["n: host-away and window-gone had not ended when the readings stopped"], open.Reasons);
        Assert.Equal([(HostAway, 400L), (HostAway, 700L), (WindowGone, 700L)], open.Updates[0].Gaps.Select(g => (g.Kind, g.StartMs)));
        var spans = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 300, 500)), Readings(".hhhhh...."), limitMs: 599);
        Assert.Equal(["n: the host was away 600 ms (limit 599 ms)"], spans.Reasons);
        Assert.Equal(UpdateLabVerdict.Pass, UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 300, 500)), Readings(".h........"), limitMs: 1).Verdict);
        var next = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 0, 200), Update("n+1", "0.1.3", 300, 700)), Readings("....hh...."));
        Assert.Equal([0, 1], next.Updates.Select(u => u.Gaps.Count));
    }

    [Fact]
    public void A_setup_failure_or_an_unusable_probe_is_invalid_and_never_a_fail()
    {
        var run = Run(Update("n", "0.1.2", 200, null));
        var setup = UpdateLabVerdict.Judge(run with { Setup = [new("download", "pass"), new("install", "fail", "setup-exit-1"), new("start", "not-run")] }, Readings("hhhhhh"));
        Assert.Equal((UpdateLabVerdict.Invalid, 6), (setup.Verdict, setup.Samples));
        Assert.Equal(["setup: install fail (setup-exit-1)", "setup: start not-run"], setup.Reasons);
        Assert.Empty(setup.Updates);
        Assert.Equal(["setup: pack fail"], UpdateLabVerdict.Judge(new([new("pack", "fail")], [], []), []).Reasons);
        Assert.Equal(["the candidate was never offered"], UpdateLabVerdict.Judge(Run(), Readings("......")).Reasons);
        // A stalled probe, or one that read nothing, cannot pass a run in which nothing else went wrong: it saw too little.
        var arrived = Run(Update("n", "0.1.2", 200, 400));
        var blind = UpdateLabVerdict.Judge(arrived, []);
        Assert.Equal((UpdateLabVerdict.Invalid, "the outside probe recorded nothing"), (blind.Verdict, blind.Reasons.Single()));
        // But a version the harness never saw arrive, in a wait that ran out, is the product's fail with or without readings.
        var unseen = UpdateLabVerdict.Judge(run, []);
        Assert.Equal((UpdateLabVerdict.Fail, "n:never-reached", "the outside probe recorded nothing"), (unseen.Verdict, unseen.Kinds.Single(), unseen.Beside.Single()));
        var stalled = UpdateLabVerdict.Judge(arrived, Readings("......", step: 2001));
        Assert.Equal((UpdateLabVerdict.Invalid, 2001L, null), (stalled.Verdict, stalled.LongestSpacingMs, stalled.Stalled));
        Assert.Equal(["the outside probe went 2001 ms without a reading (at most 2000 ms)"], stalled.Reasons);
        Assert.Equal(("n", true, 0L), (stalled.Updates[0].Name, stalled.Updates[0].Reached, stalled.Updates[0].LongestHostAwayMs));
        Assert.Equal(UpdateLabVerdict.Pass, UpdateLabVerdict.Judge(arrived, Readings("......", step: 2000)).Verdict);
    }

    // Readings at the times given, in the letters of Readings.
    static UpdateLabSample[] At(params (long T, char C)[] readings) => [.. readings.Select(r =>
        new UpdateLabSample(r.T, Start.AddMilliseconds(r.T), r.C is not ('h' or 'x'), r.C is '.' or 'w', r.C is '.' or 'h' or 'p'))];

    [Fact]
    public void A_stalled_probe_never_hides_a_fail_the_harness_read_or_a_gap_it_saw_whole()
    {
        const string stall = "the outside probe went 2500 ms without a reading (at most 2000 ms)";
        // Never reaching the version is the harness's own reading: a fail, with the stall said beside it.
        var never = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, null, app: "0.1.1", host: "0.1.1")), At((0, '.'), (100, '.'), (2600, '.')));
        Assert.Equal((UpdateLabVerdict.Fail, stall), (never.Verdict, never.Stalled));
        Assert.Equal(["n: never reached 0.1.2 within 1200 s (last read: app 0.1.1, host 0.1.1)"], never.Reasons);
        Assert.Equal(["n:never-reached"], never.Kinds);
        // So is what failed after the updates.
        var after = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, 400)) with { After = [new("uninstall", "fail", "left-folder")] }, At((0, '.'), (100, '.'), (2600, '.')));
        Assert.Equal((UpdateLabVerdict.Fail, "after: uninstall fail (left-folder)", stall), (after.Verdict, after.Reasons.Single(), after.Stalled));
        // A gap over the limit with good readings either side and no stall inside it was seen whole, wherever else the probe stalled.
        var whole = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 0, 600)), At((0, '.'), (100, '.'), (200, 'h'), (300, 'h'), (400, 'h'), (500, '.'), (3000, '.'), (3100, '.')), limitMs: 300);
        Assert.Equal((UpdateLabVerdict.Fail, "n: the host was away 400 ms (limit 300 ms)", stall), (whole.Verdict, whole.Reasons.Single(), whole.Stalled));
        // A host or window still away at the last reading is away, stall or no stall.
        var open = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 0, 100)), At((0, '.'), (2500, '.'), (2600, 'h'), (2700, 'h')), limitMs: 300);
        Assert.Equal((UpdateLabVerdict.Fail, "n: host-away had not ended when the readings stopped", stall), (open.Verdict, open.Reasons.Single(), open.Stalled));
        // A short gap seen whole does not lend its proof to a long one the probe stalled inside.
        var lent = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 0, 3000)), At((0, '.'), (100, 'h'), (200, '.'), (300, 'h'), (2800, 'h'), (2900, '.')), limitMs: 300);
        Assert.Equal((UpdateLabVerdict.Invalid, 2700L), (lent.Verdict, lent.Updates[0].LongestHostAwayMs));
        // With no stall nothing is said of one.
        Assert.Null(UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, null)), Readings("......")).Stalled);
    }

    static readonly UpdateLabPhase Alive = new(UpdateLabVerdict.ProbeAlive, "pass");

    [Fact]
    public void From_the_first_offer_on_what_is_proved_is_a_fail_whatever_the_lab_got_wrong_beside_it()
    {
        var never = Update("n", "0.1.2", 200, null, app: "0.1.1", host: "0.1.1");
        // The harness broke after a wait that had run out: the product's fail stands, the lab's trouble is said beside it.
        var proved = UpdateLabVerdict.Judge(Run(never) with { Lab = [new("harness", "fail", "command-failed"), new("stage-fill-feed", "not-run")] }, Readings("......"));
        Assert.Equal((UpdateLabVerdict.Fail, "n:never-reached"), (proved.Verdict, proved.Kinds.Single()));
        Assert.Equal(["lab: harness fail (command-failed)", "lab: stage-fill-feed not-run"], proved.Beside);
        // The harness broke during the wait: that the version had not arrived yet proves nothing, and nothing else is left.
        var cut = UpdateLabVerdict.Judge(Run(never with { Complete = false }) with { Lab = [new("harness", "fail", "command-failed")] }, Readings("...hhh"));
        Assert.Equal(UpdateLabVerdict.Invalid, cut.Verdict);
        Assert.Equal(["lab: harness fail (command-failed)", "n: the lab stopped watching before the wait for it was over"], cut.Reasons);
        Assert.Empty(cut.Kinds);
        // A gap seen whole in a watch that was cut short is still evidence; the host away when the watch stopped is not.
        var gap = UpdateLabVerdict.Judge(Run(never with { Complete = false }), Readings("...hhhh..."), limitMs: 300);
        Assert.Equal((UpdateLabVerdict.Fail, "n:host-away", "n: the lab stopped watching before the wait for it was over"), (gap.Verdict, gap.Kinds.Single(), gap.Beside.Single()));
        // Watched to its end, a host still away is the product's, whatever the lab did after.
        var away = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, 300)) with { Lab = [new("harness", "fail")] }, Readings("....hh"));
        Assert.Equal((UpdateLabVerdict.Fail, "n:still-away", "lab: harness fail"), (away.Verdict, away.Kinds.Single(), away.Beside.Single()));
        // So is a copy that settled on another version than the one offered.
        var split = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, 400, host: "0.1.1")) with { Lab = [new("harness", "fail")] }, Readings("......"));
        Assert.Equal((UpdateLabVerdict.Fail, "n:settled-elsewhere", "lab: harness fail"), (split.Verdict, split.Kinds.Single(), split.Beside.Single()));
        // A lab that broke after the offer cannot pass a run in which nothing is proved either way.
        var unproved = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, 400)) with { Lab = [Alive, new("harness", "fail")] }, Readings("......"));
        Assert.Equal((UpdateLabVerdict.Invalid, "lab: harness fail"), (unproved.Verdict, unproved.Reasons.Single()));
        // Before the first offer every failure is the lab's, whatever was recorded after it.
        var before = UpdateLabVerdict.Judge(Run(never) with { Setup = [new("install", "fail", "setup-failed")] }, Readings("......"));
        Assert.Equal((UpdateLabVerdict.Invalid, "setup: install fail (setup-failed)"), (before.Verdict, before.Reasons.Single()));
    }

    [Fact]
    public void What_the_lab_could_not_check_is_never_the_products_failure_and_a_probe_in_the_hosts_way_voids_the_run()
    {
        var arrived = Run(Update("n", "0.1.2", 200, 400));
        // The lab's relay stand-in was down, so "the host is back on the relay" was not looked at: said, not failed.
        var relay = UpdateLabVerdict.Judge(arrived with { After = [new("relay-return", UpdateLabVerdict.NotChecked, "lab-relay-down"), new("uninstall", "pass")] }, Readings("......"));
        Assert.Equal((UpdateLabVerdict.Pass, "after: relay-return not checked (lab-relay-down)"), (relay.Verdict, relay.Beside.Single()));
        Assert.Empty(relay.Kinds);
        // The host itself not coming back to a relay that is up is still the product's.
        Assert.Equal(["after:relay-return"], UpdateLabVerdict.Judge(arrived with { After = [new("relay-return", "fail", "host-not-back-on-relay")] }, Readings("......")).Kinds);
        // The host answered on its pipe only once the probe had gone: no reading of "host away" can be trusted, proved fail or not.
        var held = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, null)) with { Lab = [new(UpdateLabVerdict.ProbeHeldPipe, "fail", "host-claimed-its-pipe-once-the-probe-left")] }, Readings("...ppp"));
        Assert.Equal(UpdateLabVerdict.Invalid, held.Verdict);
        Assert.Equal(["the host claimed its pipe only once the probe had let go of it: the probe was in the host's way, so its readings judge nothing"], held.Reasons);
        Assert.Equal(UpdateLabVerdict.Fail, UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, null)) with { Lab = [new(UpdateLabVerdict.ProbeHeldPipe, "pass")] }, Readings("...ppp")).Verdict);
    }

    [Theory]
    // Readings, the offer, the arrival, whether the probe was seen alive; then what was not watched, or nothing.
    [InlineData(29, 2000, 2500, true, "")]
    [InlineData(28, 2000, 2500, true, "the readings stopped 200 ms after n arrived (at least 300 ms)")]
    [InlineData(29, 1900, 2500, true, "19 readings before the first offer (at least 20)")]
    [InlineData(29, 2000, 2500, false, "the probe was not seen alive at the end")]
    // The hole there was: two healthy readings, then an offer and an arrival nobody watched.
    [InlineData(2, 200, 900, true, "2 readings before the first offer (at least 20)|the readings stopped 0 ms after n arrived (at least 300 ms)")]
    [InlineData(1, 200, 900, true, "1 readings before the first offer (at least 20)|the readings stopped 0 ms after n arrived (at least 300 ms)")]
    public void A_pass_needs_the_probe_to_have_watched_from_before_the_offer_until_after_the_arrival_and_to_be_alive(int readings, int offered, int reached, bool alive, string missing)
    {
        var run = Run(Update("n", "0.1.2", offered, reached)) with { Lab = alive ? [Alive] : [] };
        var result = UpdateLabVerdict.Judge(run, Readings(new string('.', readings)), coverage: new(20, 300));
        Assert.Equal(missing.Length == 0 ? UpdateLabVerdict.Pass : UpdateLabVerdict.Invalid, result.Verdict);
        Assert.Equal(missing.Length == 0 ? [] : missing.Split('|').Select(m => "the lab did not watch the whole update: " + m), result.Reasons);
        // A fail that is proved does not wait on coverage: it is a fail, with the shortfall beside it.
        var failed = UpdateLabVerdict.Judge(run with { After = [new("uninstall", "fail", "left-folder")] }, Readings(new string('.', readings)), coverage: new(20, 300));
        Assert.Equal((UpdateLabVerdict.Fail, "after:uninstall", missing.Length == 0 ? 0 : missing.Split('|').Length), (failed.Verdict, failed.Kinds.Single(), failed.Beside.Count));
        Assert.Equal((20, 30000L), (new UpdateLabCoverage().BaselineReadings, new UpdateLabCoverage().SettleMs));
    }

    [Theory]
    // The stall is between two readings of the host away, between the last good reading and the first away, or between the last away and the next good one.
    [InlineData(100, 2600, 2700)]
    [InlineData(2500, 2600, 2700)]
    [InlineData(100, 200, 2700)]
    public void A_gap_the_probe_stalled_inside_proves_nothing_so_only_then_is_the_run_invalid(int first, int second, int back)
    {
        (long, char)[] readings = [(0, '.'), (first, 'h'), (second, 'h'), (back, '.'), (back + 100, '.')];
        var undecided = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 0, 2800)), At(readings), limitMs: 300);
        Assert.Equal((UpdateLabVerdict.Invalid, null), (undecided.Verdict, undecided.Stalled));
        Assert.Equal(["the outside probe went 2500 ms without a reading (at most 2000 ms)"], undecided.Reasons);
        Assert.Empty(undecided.Kinds);
        Assert.Equal(back, undecided.Updates[0].LongestHostAwayMs);
        // Beside a fail that does not rest on it, the undecided gap is left out: the fail stands on what was seen.
        var mixed = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 0, null, app: "0.1.1", host: "0.1.1")), At(readings), limitMs: 300);
        Assert.Equal((UpdateLabVerdict.Fail, "n:never-reached"), (mixed.Verdict, mixed.Kinds.Single()));
        // The same readings with a probe allowed that silence are a plain fail on the gap.
        Assert.Equal(["n:host-away"], UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 0, 2800)), At(readings), limitMs: 300, stallMs: 2500).Kinds);
    }

    [Fact]
    public void What_is_wrong_after_the_updates_fails_the_candidate_and_the_defaults_are_the_owners_five_seconds()
    {
        var run = Run(Update("n", "0.1.2", 200, 400)) with { After = [new("still-serving", "pass"), new("uninstall", "fail", "left-behind-3"), new("leftovers", "not-run")] };
        var result = UpdateLabVerdict.Judge(run, Readings("......"));
        Assert.Equal(UpdateLabVerdict.Fail, result.Verdict);
        Assert.Equal(["after: uninstall fail (left-behind-3)", "after: leftovers not-run"], result.Reasons);
        Assert.Equal((5000, 2000), (UpdateLabVerdict.LimitMs, UpdateLabVerdict.StallMs));
        var away = "." + new string('h', 50) + ".";
        Assert.Equal(["n: the host was away 5100 ms (limit 5000 ms)"], UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 0, 5200)), Readings(away)).Reasons);
        Assert.Equal(UpdateLabVerdict.Pass, UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 0, 5200)), Readings("." + new string('h', 49) + ".")).Verdict);
    }

    [Theory]
    [InlineData("pass", "record", 0, "pass")]
    [InlineData("fail", "record", 0, "fail (recorded only: the lab is not gating)")]
    [InlineData("invalid", "record", 0, "lab not run (invalid: the candidate was not judged)")]
    [InlineData("pass", "gate", 0, "pass")]
    [InlineData("fail", "gate", 1, "fail: this candidate is blocked")]
    [InlineData("invalid", "gate", 0, "lab not run (invalid: the candidate was not judged)")]
    public void Only_a_fail_under_gate_fails_the_job_and_an_invalid_run_is_reported_as_not_run(string verdict, string mode, int exit, string headline)
    {
        Assert.Equal(exit, UpdateLabVerdict.ExitCode(verdict, mode));
        Assert.Equal(headline, UpdateLabVerdict.Headline(verdict, mode));
    }

    [Theory]
    [InlineData("invalid", "record", 1, false, "lab not run (invalid: the candidate was not judged)")]
    [InlineData("invalid", "gate", 1, false, "lab not run (invalid: the candidate was not judged)")]
    [InlineData("invalid", "record", 2, true, "lab not run twice (invalid again on a fresh runner: the candidate was not judged)")]
    [InlineData("invalid", "gate", 2, true, "lab not run twice (invalid again on a fresh runner): not judged, so not blocked, and not a pass")]
    [InlineData("pass", "gate", 1, true, "pass")]
    [InlineData("pass", "gate", 2, true, "pass")]
    [InlineData("fail", "gate", 1, true, "fail: this candidate is blocked")]
    [InlineData("fail", "gate", 2, true, "fail: this candidate is blocked")]
    [InlineData("fail", "record", 2, true, "fail (recorded only: the lab is not gating)")]
    public void Only_an_invalid_first_attempt_is_not_final_and_invalid_twice_is_said_in_its_own_words(string verdict, string mode, int attempt, bool final, string headline)
    {
        Assert.Equal(2, UpdateLabVerdict.Attempts);
        Assert.Equal(final, UpdateLabVerdict.Final(verdict, attempt));
        Assert.Equal(headline, UpdateLabVerdict.Headline(verdict, mode, attempt));
        // Which attempt it was never changes whether the job fails: only a fail under gate does.
        Assert.Equal(verdict == "fail" && mode == "gate" ? 1 : 0, UpdateLabVerdict.ExitCode(verdict, mode));
    }

    [Theory]
    [InlineData("off")]
    [InlineData("")]
    [InlineData("Gate")]
    public void Any_other_mode_is_refused(string mode) =>
        Assert.Equal($"mode must be record or gate, not '{mode}'.", Assert.Throws<ArgumentException>(() => UpdateLabVerdict.ExitCode("fail", mode)).Message);
}
