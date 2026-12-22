using AgentBridge.Quality;

public sealed class UpdateLabCasesTests
{
    static readonly DateTimeOffset Start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    // One reading per character every 100 ms: '.' serving with a window, 'h' no host, 'w' no window, 'x' neither.
    static UpdateLabSample[] Readings(string states) => [.. states.Select((c, i) =>
        new UpdateLabSample(i * 100, Start.AddMilliseconds(i * 100), c is not ('h' or 'x'), c is '.' or 'w', c is '.' or 'h'))];

    static UpdateLabUpdate Update(string name, string target, int offeredMs, int? reachedMs, string app, string host, string from = "0.1.1") =>
        new(name, target, Start.AddMilliseconds(offeredMs), reachedMs is { } at ? Start.AddMilliseconds(at) : null, 1200, app, host, from);

    static (UpdateLabResult Result, string Standing) Judge(string name, string readings, UpdateLabPhase[]? after, params UpdateLabUpdate[] updates)
    {
        var @case = UpdateLabCases.Find(name);
        var result = UpdateLabVerdict.Judge(new([new("install", "pass")], updates, after ?? [new("uninstall", "pass")]), Readings(readings), limitMs: 300, @case: @case);
        return (result, UpdateLabCases.Standing(@case, result));
    }

    [Fact]
    public void The_cases_are_these_and_each_says_what_today_is_expected_to_get_wrong()
    {
        // A change here changes what the lab calls a surprise: it is made on purpose, with the hosted run that shows it.
        Assert.Equal([
            "main: n:host-away n:window-gone n+1:host-away n+1:window-gone",
            "app-closed: n:never-reached n:host-away n+1:host-away",
            "host-killed: n+1:host-away n+1:window-gone",
            "damaged-package: n+1:host-away n+1:window-gone",
            "feed-away: n:host-away n:window-gone",
            "in-tray: n:host-away n+1:host-away",
            "leftover-package: n:host-away n:window-gone n+1:host-away n+1:window-gone",
            "leftover-record: n:never-reached n:host-away n:window-gone n+1:host-away n+1:window-gone",
            "bad-release: bad:moved bad:still-away n+1:host-away n+1:window-gone",
            "slotted-update: n:host-away n:window-gone n+1:host-away n+1:window-gone after:host-log-refusals after:slot-notes",
            "junction-root: n:host-away n:window-gone n+1:host-away n+1:window-gone after:host-log-refusals after:slot-notes",
            "first-conversion: n:host-away n:window-gone n+1:host-away n+1:window-gone after:host-log-refusals after:slot-notes",
            "kept-file-deleted: n:host-away n:window-gone n+1:never-reached n+1:host-away n+1:window-gone n+1:still-away after:host-log-refusals after:slot-notes",
            "kept-file-corrupt: n:host-away n:window-gone n+1:never-reached n+1:host-away n+1:window-gone n+1:still-away after:host-log-refusals after:slot-notes",
            "pointer-truncated: n:host-away n:window-gone n+1:never-reached n+1:host-away n+1:window-gone n+1:still-away after:host-log-refusals after:slot-notes",
            "inplace-slots-off: n:host-away n:window-gone n+1:host-away n+1:window-gone after:host-log-refusals",
        ], UpdateLabCases.All.Select(c => $"{c.Name}: {string.Join(' ', c.KnownGaps)}"));
        Assert.Equal("main", UpdateLabCases.Main);
        Assert.Equal([new UpdateLabOffer("n", "n", "n"), new UpdateLabOffer("n+1", "next", "next")], UpdateLabCases.Find("main").Offers);
        Assert.Equal("case must be one of main, app-closed, host-killed, damaged-package, feed-away, in-tray, leftover-package, leftover-record, bad-release, slotted-update, junction-root, first-conversion, kept-file-deleted, kept-file-corrupt, pointer-truncated, inplace-slots-off, not 'Main'.",
            Assert.Throws<ArgumentException>(() => UpdateLabCases.Find("Main")).Message);
    }

    [Fact]
    public void Every_case_is_well_formed_and_its_known_gaps_are_failures_its_own_offers_can_have()
    {
        string[] staging = ["end-app", "end-host-when-downloaded", "damage-feed", "fill-feed", "to-tray", "plant-partial-package", "plant-install-record",
            "slots-on", "install-through-junction", "delete-kept-verification", "corrupt-kept-verification", "truncate-pointer", "start-app-from-entry"];
        Assert.All(UpdateLabCases.All, c =>
        {
            Assert.Matches("^[a-z][a-z-]+$", c.Name);
            Assert.All(new[] { c.Stages, c.Today, c.Target }, text => Assert.True(text.Length > 20 && text.EndsWith('.') && !text.Contains('\n'), text));
            Assert.Equal(c.Offers.Count, c.Offers.Select(o => o.Name).Distinct().Count());
            Assert.All(c.Offers, o =>
            {
                Assert.Contains(o.Expect, new[] { UpdateLabOffer.Reach, UpdateLabOffer.Stay });
                Assert.Contains(o.Feed, new[] { "n", "next", "damaged", "later", "bad" });
                Assert.Contains(o.Version, new[] { "n", "next", "" });
                // Something to reach, or a bounded time to be watched staying put.
                Assert.True(o.Expect == UpdateLabOffer.Reach ? o.Version.Length > 0 : o.WaitSeconds is >= 60 and <= 900, o.Name);
                Assert.InRange(o.WaitSeconds, 0, 3600);
                Assert.All(o.Before ?? [], action => Assert.Contains(action, staging));
                // A window that is not judged with an app that is: the tray. No app, no window.
                Assert.True(o.App || !o.Window, o.Name);
            });
            Assert.All(c.KnownGaps, gap =>
            {
                // A check after the offers (the harness's after-phases): only those the harness runs for a case.
                if (gap.StartsWith("after:", StringComparison.Ordinal))
                {
                    Assert.Contains(gap, new[] { "after:host-log-refusals", "after:slot-notes" });
                    return;
                }
                var (offer, kind) = (c.Offers.Single(o => gap.StartsWith(o.Name + ":", StringComparison.Ordinal)), gap[(gap.IndexOf(':') + 1)..]);
                Assert.True(kind switch
                {
                    "never-reached" or "settled-elsewhere" => offer.Expect == UpdateLabOffer.Reach,
                    "moved" => offer.Expect == UpdateLabOffer.Stay,
                    "host-away" => offer.Timed,
                    "window-gone" => offer.Timed && offer.Window,
                    "still-away" => true,
                    _ => false,
                }, $"{c.Name}: {gap}");
            });
            Assert.Equal(c.KnownGaps.Count, c.KnownGaps.Distinct().Count());
        });
        // Every staging step the harness knows is one some case uses.
        Assert.Equal(staging.Order(), UpdateLabCases.All.SelectMany(c => c.Offers).SelectMany(o => o.Before ?? []).Distinct().Order());
    }

    [Fact]
    public void A_case_that_fails_only_as_expected_today_is_a_known_gap_and_any_other_failure_is_a_fail()
    {
        // The app is closed, so its window is gone throughout and its version unread: neither is this case's failure.
        var (closed, standing) = Judge("app-closed", "..wwwwwwww", null, Update("n", "0.1.2", 200, null, app: "", host: "0.1.1"));
        Assert.Equal((UpdateLabVerdict.Fail, UpdateLabCases.KnownGap), (closed.Verdict, standing));
        Assert.Equal(["n: never reached 0.1.2 within 1200 s (last read: host 0.1.1, the app being closed)"], closed.Reasons);
        Assert.Equal(["n:never-reached"], closed.Kinds);
        Assert.Equal(["n:host-away", "n+1:host-away"], UpdateLabCases.Unseen(UpdateLabCases.Find("app-closed"), closed));

        var (also, alsoStanding) = Judge("app-closed", "..wwwwwwww", [new("uninstall", "fail", "left-folder")], Update("n", "0.1.2", 200, null, "", "0.1.1"));
        Assert.Equal(("n:never-reached after:uninstall", UpdateLabVerdict.Fail), (string.Join(' ', also.Kinds), alsoStanding));

        // The same failure in a case that does not expect it is a fail.
        var (main, mainStanding) = Judge("main", "..........", null, Update("n", "0.1.2", 200, null, "0.1.1", "0.1.1"));
        Assert.Equal(("n:never-reached", UpdateLabVerdict.Fail), (string.Join(' ', main.Kinds), mainStanding));
        var (slow, slowStanding) = Judge("main", "...hhhh.wwww..", null, Update("n", "0.1.2", 200, 1300, "0.1.2", "0.1.2"));
        Assert.Equal(("n:host-away n:window-gone", UpdateLabCases.KnownGap), (string.Join(' ', slow.Kinds), slowStanding));
    }

    [Fact]
    public void A_case_that_meets_the_target_before_its_gap_was_expected_to_close_says_so_and_is_not_a_fail()
    {
        var (reached, standing) = Judge("app-closed", "..wwwwwwww", null, Update("n", "0.1.2", 200, 700, app: "", host: "0.1.2"), Update("n+1", "0.1.3", 800, 900, "", "0.1.3", "0.1.2"));
        Assert.Equal((UpdateLabVerdict.Pass, UpdateLabCases.GapClosed), (reached.Verdict, standing));
        Assert.Empty(reached.Kinds);
        Assert.Equal(UpdateLabCases.Find("app-closed").KnownGaps, UpdateLabCases.Unseen(UpdateLabCases.Find("app-closed"), reached));
        // With the app closed only the host's version is read: the wrong one is still elsewhere.
        var (wrong, _) = Judge("app-closed", "..wwwwwwww", null, Update("n", "0.1.2", 200, 700, "", "0.1.3"));
        Assert.Equal(("n:settled-elsewhere", "n: settled on host 0.1.3, the app being closed, not 0.1.2"), (string.Join(' ', wrong.Kinds), wrong.Reasons[0]));
        // A case with nothing expected to go wrong passes plainly.
        var none = UpdateLabCases.Find("main") with { KnownGaps = [] };
        var plain = UpdateLabVerdict.Judge(new([], [Update("n", "0.1.2", 200, 700, "0.1.2", "0.1.2")], []), Readings("........"), @case: none);
        Assert.Equal(UpdateLabVerdict.Pass, UpdateLabCases.Standing(none, plain));
        Assert.Empty(UpdateLabCases.Unseen(none, plain));
    }

    [Fact]
    public void An_offer_that_must_not_be_taken_is_judged_by_where_the_copy_ends_and_by_staying_up()
    {
        var good = Update("n+1", "0.1.3", 1000, 1500, "0.1.3", "0.1.3");
        var (refused, standing) = Judge("damaged-package", "....................", null, Update("damaged", "0.1.2", 200, null, "0.1.1", "0.1.1"), good);
        Assert.Equal((UpdateLabVerdict.Pass, UpdateLabCases.GapClosed), (refused.Verdict, standing));
        Assert.Equal([(UpdateLabOffer.Stay, false), (UpdateLabOffer.Reach, true)], refused.Updates.Select(u => (u.Expect, u.Reached)));
        // Taking the damaged package is not a known gap, in the app or in the host alone, whatever the harness wrote as reached.
        var (taken, takenStanding) = Judge("damaged-package", "..........", null, Update("damaged", "0.1.2", 200, 400, "0.1.2", "0.1.2"));
        Assert.Equal(("damaged:moved", UpdateLabVerdict.Fail, false), (string.Join(' ', taken.Kinds), takenStanding, taken.Updates[0].Reached));
        Assert.Equal(["damaged: ended on app 0.1.2, host 0.1.2, not on 0.1.1 where it was before the offer"], taken.Reasons);
        Assert.Equal(["damaged:moved"], Judge("damaged-package", "..........", null, Update("damaged", "0.1.2", 200, null, "0.1.1", "")).Result.Kinds);
        Assert.Equal(["damaged:moved"], Judge("damaged-package", "..........", null, Update("damaged", "0.1.2", 200, null, "", "0.1.1")).Result.Kinds);
        // Nor is going away while refusing it: host and window stay up throughout.
        var (away, awayStanding) = Judge("damaged-package", "...hhhh.wwww........", null, Update("damaged", "0.1.2", 200, null, "0.1.1", "0.1.1"), good with { OfferedUtc = Start.AddMilliseconds(1300) });
        Assert.Equal(("damaged:host-away damaged:window-gone", UpdateLabVerdict.Fail), (string.Join(' ', away.Kinds), awayStanding));
        // The slow switch of the good one after it is today's known gap.
        var (slow, slowStanding) = Judge("damaged-package", "...........hhhh.....", null, Update("damaged", "0.1.2", 200, null, "0.1.1", "0.1.1"), good);
        Assert.Equal(("n+1:host-away", UpdateLabCases.KnownGap), (string.Join(' ', slow.Kinds), slowStanding));
    }

    [Fact]
    public void A_bad_release_is_not_timed_but_must_end_back_on_the_version_that_worked_with_a_host()
    {
        // Today: the app is on the bad version and no host ever comes back.
        var (left, standing) = Judge("bad-release", "...hhhhhhh", null, Update("bad", "0.1.2", 200, null, "0.1.2", ""));
        Assert.Equal(("bad:moved bad:still-away", UpdateLabCases.KnownGap), (string.Join(' ', left.Kinds), standing));
        Assert.Equal(["bad: ended on app 0.1.2, host unread, not on 0.1.1 where it was before the offer", "bad: host-away had not ended when the readings stopped"], left.Reasons);
        // The target: a trial as long as it takes, then back, and the next good one taken.
        var (back, backStanding) = Judge("bad-release", "...hhhhhhhhhhhh.....", null, Update("bad", "0.1.2", 200, null, "0.1.1", "0.1.1"), Update("n+1", "0.1.3", 1600, 1800, "0.1.3", "0.1.3"));
        Assert.Equal((UpdateLabVerdict.Pass, UpdateLabCases.GapClosed, 1300L), (back.Verdict, backStanding, back.Updates[0].LongestHostAwayMs));
        // Back on the old version but with no host at the end is still a gap, and a window gone for good is one too.
        Assert.Equal(["bad:moved", "bad:still-away"], Judge("bad-release", "...hhhhhhh", null, Update("bad", "0.1.2", 200, null, "0.1.1", "")).Result.Kinds);
        var (window, windowStanding) = Judge("bad-release", "...wwwwwww", null, Update("bad", "0.1.2", 200, null, "0.1.1", "0.1.1"));
        Assert.Equal(("bad:still-away", "bad: window-gone had not ended when the readings stopped", UpdateLabCases.KnownGap), (string.Join(' ', window.Kinds), window.Reasons[0], windowStanding));
    }

    [Fact]
    public void A_slot_case_whose_host_refused_its_own_app_is_a_known_gap_today_and_a_fail_where_slots_are_off()
    {
        // #8485's real-machine checks: today's host refuses an app it does not trust, said after the offers.
        UpdateLabPhase[] refused = [new("host-log-refusals", "fail", "app-refused"), new("slot-notes", "pass"), new("uninstall", "pass")];
        UpdateLabUpdate[] both = [Update("n", "0.1.2", 200, 300, "0.1.2", "0.1.2"), Update("n+1", "0.1.3", 400, 500, "0.1.3", "0.1.3", "0.1.2")];
        var (slotted, standing) = Judge("slotted-update", "..........", refused, both);
        Assert.Equal(("after:host-log-refusals", UpdateLabCases.KnownGap), (string.Join(' ', slotted.Kinds), standing));
        Assert.Equal(["after: host-log-refusals fail (app-refused)"], slotted.Reasons);
        // With slots off nothing is in a slot to distrust: a refusal there is a surprise, and slot notes are not expected at all.
        Assert.DoesNotContain("after:slot-notes", UpdateLabCases.Find("inplace-slots-off").KnownGaps);
        var (off, offStanding) = Judge("inplace-slots-off", "..........", [new("slot-notes", "fail", "slot-note-with-slots-off")], both);
        Assert.Equal(("after:slot-notes", UpdateLabVerdict.Fail), (string.Join(' ', off.Kinds), offStanding));
        // Every staged fault says which steps a person takes that it does not exercise.
        Assert.All(UpdateLabCases.All.Where(c => c.Offers.Any(o => o.Before?.Contains("slots-on") == true) || c.Name == "inplace-slots-off"),
            c => Assert.Contains("Not exercised: Stop, Restart, sign-in and Settings", c.Stages));
    }

    [Fact]
    public void A_window_in_the_tray_is_not_judged_but_the_apps_version_is()
    {
        var (tray, standing) = Judge("in-tray", "..wwwxxxxwwwww", null, Update("n", "0.1.2", 200, 1000, "0.1.2", "0.1.2"));
        Assert.Equal(("n:host-away", UpdateLabCases.KnownGap), (string.Join(' ', tray.Kinds), standing));
        Assert.Equal(1200, tray.Updates[0].LongestWindowGoneMs);
        var (old, oldStanding) = Judge("in-tray", "..wwwwwwww", null, Update("n", "0.1.2", 200, 700, "0.1.1", "0.1.2"));
        Assert.Equal(("n:settled-elsewhere", UpdateLabVerdict.Fail), (string.Join(' ', old.Kinds), oldStanding));
        // A host still away at the end is charged even there; the window is not.
        Assert.Equal(["n:still-away"], Judge("in-tray", "..wwwwwxxx", null, Update("n", "0.1.2", 200, 300, "0.1.2", "0.1.2")).Result.Kinds);
    }

    [Fact]
    public void A_record_of_an_offer_the_case_does_not_make_or_a_run_that_judged_nothing_is_invalid_not_a_known_gap()
    {
        var (other, standing) = Judge("app-closed", "..........", null, Update("bad", "0.1.2", 200, null, "", "0.1.1"));
        Assert.Equal((UpdateLabVerdict.Invalid, UpdateLabVerdict.Invalid), (other.Verdict, standing));
        Assert.Equal(["the harness recorded an offer that case app-closed does not make"], other.Reasons);
        Assert.Empty(UpdateLabCases.Unseen(UpdateLabCases.Find("app-closed"), other));
        var @case = UpdateLabCases.Find("bad-release");
        var setup = UpdateLabVerdict.Judge(new([new("install", "fail")], [], []), [], @case: @case);
        Assert.Equal(UpdateLabVerdict.Invalid, UpdateLabCases.Standing(@case, setup));
        // A fail with no kind at all can never be explained away as known.
        Assert.Equal(UpdateLabVerdict.Fail, UpdateLabCases.Standing(@case, new(UpdateLabVerdict.Fail, ["something"], [], 1, 0)));
    }

    [Theory]
    [InlineData("pass", "gate", 0, "pass")]
    [InlineData("known-gap", "gate", 0, "known gap (fails today as expected, until #8397 lands: not blocked)")]
    [InlineData("known-gap", "record", 0, "known gap (fails today as expected, until #8397 lands: not blocked)")]
    [InlineData("gap-closed", "gate", 0, "pass, and a known gap has closed: this case's expectation of today is out of date")]
    [InlineData("fail", "gate", 1, "fail: this candidate is blocked")]
    [InlineData("fail", "record", 0, "fail (recorded only: the lab is not gating)")]
    [InlineData("invalid", "gate", 0, "lab not run (invalid: the candidate was not judged)")]
    public void Under_gate_only_an_unexpected_failure_fails_the_job(string standing, string mode, int exit, string headline)
    {
        Assert.Equal(exit, UpdateLabVerdict.ExitCode(standing, mode));
        Assert.Equal(headline, UpdateLabVerdict.Headline(standing, mode));
        if (standing != "invalid") Assert.Equal(headline, UpdateLabVerdict.Headline(standing, mode, attempt: 2));
    }
}
