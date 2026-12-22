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
        var next = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 100, 200), Update("n+1", "0.1.3", 300, 700)), Readings("....hh...."));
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
        Assert.Equal(["the outside probe recorded nothing"], UpdateLabVerdict.Judge(run, []).Reasons);
        var reached = Run(Update("n", "0.1.2", 4100, 8100));
        var stalled = UpdateLabVerdict.Judge(reached, Readings("......", step: 2001));
        Assert.Equal((UpdateLabVerdict.Invalid, 2001L), (stalled.Verdict, stalled.LongestSpacingMs));
        Assert.Equal(["the outside probe went 2001 ms without a reading (at most 2000 ms)"], stalled.Reasons);
        Assert.Equal(("n", true, 0L), (stalled.Updates[0].Name, stalled.Updates[0].Reached, stalled.Updates[0].LongestHostAwayMs));
        Assert.Equal(UpdateLabVerdict.Pass, UpdateLabVerdict.Judge(reached, Readings("......", step: 2000)).Verdict);
    }

    // #8454 P2a: what was proven against the candidate stays a fail whatever else went wrong with the lab.
    [Fact]
    public void A_proven_failure_is_still_a_fail_when_the_probe_stalled_or_the_lab_broke_afterwards()
    {
        var never = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 4100, null)), Readings("......", step: 2001));
        Assert.Equal(UpdateLabVerdict.Fail, never.Verdict);
        Assert.Equal(["n: never reached 0.1.2 within 1200 s (last read: app 0.1.2, host 0.1.2)",
            "the outside probe went 2001 ms without a reading (at most 2000 ms)"], never.Reasons);

        // Host away 700 ms, read every 100 ms throughout; the probe stalled only later.
        UpdateLabSample[] late = [.. Readings("..hhhhhh....."), new(3700, Start.AddMilliseconds(3700), true, true, true)];
        var away = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 150, 1000)), late, limitMs: 300);
        Assert.Equal(UpdateLabVerdict.Fail, away.Verdict);
        Assert.Equal(["n: the host was away 700 ms (limit 300 ms)", "the outside probe went 2500 ms without a reading (at most 2000 ms)"], away.Reasons);

        // A gap the stall falls inside was not watched, so its length proves nothing either way.
        UpdateLabSample[] blind = [.. Readings("..h"), new(2700, Start.AddMilliseconds(2700), true, true, true), new(2800, Start.AddMilliseconds(2800), true, true, true)];
        var unseen = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 150, 2700)), blind, limitMs: 300);
        Assert.Equal(UpdateLabVerdict.Invalid, unseen.Verdict);
        Assert.Equal(["the outside probe went 2500 ms without a reading (at most 2000 ms)"], unseen.Reasons);
        Assert.Equal(2600, unseen.Updates[0].LongestHostAwayMs);

        var broke = Run(Update("n", "0.1.2", 200, null)) with { After = [new("harness", "invalid", "probe-exited"), new("uninstall", "pass")] };
        var result = UpdateLabVerdict.Judge(broke, Readings("......"));
        Assert.Equal(UpdateLabVerdict.Fail, result.Verdict);
        Assert.Equal(["n: never reached 0.1.2 within 1200 s (last read: app 0.1.2, host 0.1.2)", "after: harness not checked: lab fault (probe-exited)"], result.Reasons);
    }

    // #8522: an outage the probe watched past the limit, still open, is proven however the lab ends after it.
    [Fact]
    public void An_open_outage_watched_past_the_limit_fails_even_when_the_probe_then_dies_or_stalls()
    {
        var died = Run(Update("n", "0.1.2", 150, 200)) with { After = [new("harness", "invalid", "probe-exited"), new("uninstall", "pass")] };
        var result = UpdateLabVerdict.Judge(died, Readings("..hhhhhh"), limitMs: 300);
        Assert.Equal(UpdateLabVerdict.Fail, result.Verdict);
        Assert.Equal(["n: the host was away at least 600 ms (limit 300 ms)", "after: harness not checked: lab fault (probe-exited)"], result.Reasons);

        UpdateLabSample[] stalled = [.. Readings("..hhhhhh"), new(3200, Start.AddMilliseconds(3200), false, false, true)];
        var stall = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 150, 200)), stalled, limitMs: 300);
        Assert.Equal(UpdateLabVerdict.Fail, stall.Verdict);
        Assert.Equal(["n: the host was away at least 600 ms (limit 300 ms)", "the outside probe went 2500 ms without a reading (at most 2000 ms)"], stall.Reasons);

        // Watched only up to the limit, it proves nothing yet: the lab fault leaves it unjudged.
        Assert.Equal(UpdateLabVerdict.Invalid, UpdateLabVerdict.Judge(died, Readings("..hhh"), limitMs: 300).Verdict);
    }

    // #8521: a stall splits an outage; what the probe watched after it resumed still proves a length.
    [Fact]
    public void An_outage_watched_past_the_limit_after_a_stall_still_fails()
    {
        UpdateLabSample[] resumed = [.. Readings("..hhh"), .. Enumerable.Range(0, 62).Select(i => new UpdateLabSample(2900 + i * 100, Start.AddMilliseconds(2900 + i * 100), false, false, true))];
        var result = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 150, 200)), resumed, limitMs: 5000);
        Assert.Equal(UpdateLabVerdict.Fail, result.Verdict);
        Assert.Equal(["n: the host was away at least 6100 ms (limit 5000 ms)", "the outside probe went 2500 ms without a reading (at most 2000 ms)"], result.Reasons);
    }

    // #8454 P2a: the lab's own machinery failing after the first offer (its relay, the harness) is not the candidate's failure.
    [Fact]
    public void A_lab_fault_after_the_first_offer_is_invalid_and_not_a_fail()
    {
        var relay = Run(Update("n", "0.1.2", 200, 400)) with { After = [new("relay-return", "invalid", "relay-down"), new("uninstall", "pass")] };
        var result = UpdateLabVerdict.Judge(relay, Readings("......"));
        Assert.Equal((UpdateLabVerdict.Invalid, 1), (result.Verdict, result.Updates.Count));
        Assert.Equal(["after: relay-return not checked: lab relay (relay-down)"], result.Reasons);
        var both = relay with { After = [.. relay.After, new("leftovers", "fail", "left-folder")] };
        var failed = UpdateLabVerdict.Judge(both, Readings("......"));
        Assert.Equal(UpdateLabVerdict.Fail, failed.Verdict);
        Assert.Equal(["after: leftovers fail (left-folder)", "after: relay-return not checked: lab relay (relay-down)"], failed.Reasons);
    }

    // #8454 P2b: a pass needs the probe to have watched the whole of every update, from a baseline before the first offer.
    [Fact]
    public void An_update_the_probe_did_not_watch_to_the_end_or_a_single_baseline_reading_is_invalid()
    {
        var unwatched = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, 900)), Readings(".."));
        Assert.Equal(UpdateLabVerdict.Invalid, unwatched.Verdict);
        Assert.Equal(["n: the outside probe has no reading from when it reached 0.1.2 or later"], unwatched.Reasons);
        var second = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 200, 900), Update("n+1", "0.1.3", 1000, 1900)), Readings("............"));
        Assert.Equal(["n+1: the outside probe has no reading from when it reached 0.1.3 or later"], second.Reasons);
        var single = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 50, 400)), Readings("......"));
        Assert.Equal(UpdateLabVerdict.Invalid, single.Verdict);
        Assert.Equal(["the outside probe had fewer than two readings by the first offer"], single.Reasons);
        Assert.Equal(UpdateLabVerdict.Pass, UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 100, 500)), Readings("......")).Verdict);
    }

    // #8399: the probe must watch the whole window, through a settle time after the last arrival, and be alive at the end.
    [Fact]
    public void A_run_the_probe_did_not_watch_through_to_the_end_is_invalid_and_never_erases_a_proven_failure()
    {
        var coverage = new UpdateLabCoverage(SettleMs: 300);
        var alive = Run(Update("n", "0.1.2", 100, 500)) with { After = [new(UpdateLabVerdict.ProbeAlive, "pass"), new("uninstall", "pass")] };
        Assert.Equal(UpdateLabVerdict.Pass, UpdateLabVerdict.Judge(alive, Readings("........."), coverage: coverage).Verdict);

        var early = UpdateLabVerdict.Judge(alive, Readings("......."), coverage: coverage);
        Assert.Equal(UpdateLabVerdict.Invalid, early.Verdict);
        Assert.Equal(["the lab did not watch the whole update: the readings stopped 100 ms after n arrived (at least 300 ms)"], early.Reasons);

        var unseen = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 100, 500)), Readings("........."), coverage: coverage);
        Assert.Equal(UpdateLabVerdict.Invalid, unseen.Verdict);
        Assert.Equal(["the lab did not watch the whole update: the probe was not seen alive at the end"], unseen.Reasons);

        var dead = alive with { After = [new(UpdateLabVerdict.ProbeAlive, "invalid", "probe-exited"), new("uninstall", "pass")] };
        Assert.Equal(["after: probe-alive not checked: lab fault (probe-exited)"], UpdateLabVerdict.Judge(dead, Readings("........."), coverage: coverage).Reasons);

        // A long unwatched middle: readings before the offer and after settling, but nothing in between.
        UpdateLabSample[] middle = [.. Readings("..."), .. Readings("......").Select(s => s with { T = s.T + 3000, Utc = s.Utc.AddMilliseconds(3000) })];
        var gap = UpdateLabVerdict.Judge(alive with { Updates = [Update("n", "0.1.2", 100, 3100)] }, middle, coverage: coverage);
        Assert.Equal(UpdateLabVerdict.Invalid, gap.Verdict);
        Assert.Equal(["the outside probe went 2800 ms without a reading (at most 2000 ms)"], gap.Reasons);

        // A wall clock that jumps is not time watched: 300 ms of readings and a 30 s jump is never a pass (#8522).
        var readings = Readings(".......");
        UpdateLabSample[] jumped = [.. readings[..^1], readings[^1] with { Utc = readings[^1].Utc.AddSeconds(30) }];
        var jump = UpdateLabVerdict.Judge(alive, jumped, coverage: coverage);
        Assert.Equal(UpdateLabVerdict.Invalid, jump.Verdict);
        Assert.Equal(["the wall clock moved 30000 ms apart from the probe's own clock between two readings (at most 1000 ms)"], jump.Reasons);

        var failed = UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 100, null)), Readings("..."), coverage: coverage);
        Assert.Equal(UpdateLabVerdict.Fail, failed.Verdict);
        Assert.Equal(["n: never reached 0.1.2 within 1200 s (last read: app 0.1.2, host 0.1.2)",
            "the lab did not watch the whole update: the probe was not seen alive at the end"], failed.Reasons);
    }

    [Fact]
    public void What_is_wrong_after_the_updates_fails_the_candidate_and_the_defaults_are_the_owners_five_seconds()
    {
        var run = Run(Update("n", "0.1.2", 200, 400)) with { After = [new("still-serving", "pass"), new("uninstall", "fail", "left-behind-3"), new("leftovers", "not-run")] };
        var result = UpdateLabVerdict.Judge(run, Readings("......"));
        Assert.Equal(UpdateLabVerdict.Fail, result.Verdict);
        Assert.Equal(["after: uninstall fail (left-behind-3)", "after: leftovers not-run"], result.Reasons);
        Assert.Equal((5000, 2000), (UpdateLabVerdict.LimitMs, UpdateLabVerdict.StallMs));
        var away = ".." + new string('h', 50) + "...";
        Assert.Equal(["n: the host was away 5100 ms (limit 5000 ms)"], UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 100, 5200)), Readings(away)).Reasons);
        Assert.Equal(UpdateLabVerdict.Pass, UpdateLabVerdict.Judge(Run(Update("n", "0.1.2", 100, 5200)), Readings(".." + new string('h', 49) + "...")).Verdict);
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
