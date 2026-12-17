using System.Globalization;
using static AgentBridge.Quality.CiSpeed;

namespace AgentBridge.Quality.Tests;

public class CiSpeedTests
{
    static DateTimeOffset At(string stamp) => DateTimeOffset.Parse(stamp, CultureInfo.InvariantCulture);
    static DateTimeOffset T(string time, string day = "23") => At($"2026-11-{day}T{time}:00Z");
    static Run R(long id, string created, string started, string updated, string? conclusion = "success",
        string status = "completed", string day = "23") => new(id, status, conclusion, T(created, day), T(started, day), T(updated, day));
    static Job J(string name, string created, string started, string? completed, string day = "23") =>
        new(name, T(created, day), T(started, day), completed is null ? null : T(completed, day));
    internal static Run[] Runs =>
    [
        R(1, "10:00", "10:02", "10:40"),
        R(2, "11:00", "11:00", "11:20", "failure"),
        R(3, "12:00", "12:00", "12:05", "cancelled"),
        R(4, "13:00", "13:00", "13:03", null, "in_progress"),
        R(5, "09:00", "09:00", "09:30", day: "24")
    ];
    internal static Dictionary<long, IReadOnlyList<Job>> Jobs => new()
    {
        [1] = [J("product (ubuntu-latest)", "10:02", "10:05", "10:25"),
            J("product (windows-latest)", "10:02", "10:03", "10:30"),
            J("quality-gate", "10:31", "10:31", "10:33"), J("app (win-x64)", "10:05", "10:06", "10:40")],
        [2] = [J("product (ubuntu-latest)", "11:00", "11:10", "11:15"), J("quality-gate", "11:16", "11:16", "11:16")],
        [3] = [J("product (ubuntu-latest)", "12:00", "12:01", null)],
        [5] = [J("product (ubuntu-latest)", "09:00", "09:00", "09:20", "24"), J("quality-gate", "09:21", "09:21", "09:22", "24")]
    };

    [Fact]
    public void Legacy_fixture_preserves_each_clock_queue_rate_and_measured_row()
    {
        var result = Evaluate(Runs, Jobs);
        Assert.Equal(5, result.SampledRuns);
        Assert.Equal(1, result.Cancelled);
        Assert.Equal(1, result.Running);
        Assert.Equal(0, result.Unread);
        Assert.Equal(2, result.Success);
        Assert.Equal(1, result.Red);
        Assert.Equal(0, result.Other);
        Assert.Equal(new Stats(22, 33), result.GateFromCreated);
        Assert.Equal(new Stats(22, 31), result.GateFromStarted);
        Assert.Equal(new Stats(30, 38), result.Full);
        Assert.Equal(new Stats(3, 10), result.Queue);
        Assert.Equal(new[] { "product", "quality-gate" }, result.GateNames);
        Assert.Equal(33.3, result.RedPercent);
        Assert.Equal(new[] { new Day("2026-11-23", 1, 1, 50), new Day("2026-11-24", 1, 0, 0) }, result.Days);
        Assert.Equal(new long[] { 5, 2, 1 }, result.Rows.Select(r => r.RunId));
        var a = result.Rows.Single(r => r.RunId == 1);
        Assert.Equal(new Row(1, "2026-11-23T10:00:00Z", "2026-11-23", "success", 1, 3,
            "product|quality-gate", 33, 31, 38, 3), a);
        var b = result.Rows.Single(r => r.RunId == 2);
        Assert.Equal("failure", b.Conclusion);
        Assert.Equal(16, b.GateFromCreated);
        Assert.Equal(10, b.Queue);
    }

    [Fact]
    public void Custom_gate_and_newest_window_keep_legacy_selection()
    {
        var product = Evaluate(Runs, Jobs, gatePattern: "^product");
        Assert.Equal(new Stats(20, 30), product.GateFromCreated);
        Assert.Equal(new[] { "product" }, product.GateNames);
        var two = Evaluate(Runs, Jobs, runs: 2);
        Assert.Equal(2, two.SampledRuns);
        Assert.Equal(1, two.Success);
        Assert.Equal(0, two.Red);
        Assert.Equal(0, two.Cancelled);
        Assert.Equal(1, two.Running);
        Assert.Equal(5, Assert.Single(two.Rows).RunId);
    }

    [Fact]
    public void Unfinished_unmatched_empty_and_unread_gates_are_not_zero_durations()
    {
        var jobs = Jobs;
        jobs[5] = [J("product (ubuntu-latest)", "09:00", "09:00", null, "24"),
            J("quality-gate", "09:20", "09:20", "09:22", "24")];
        var partial = Evaluate(Runs, jobs);
        Assert.Equal(new Stats(16, 33), partial.GateFromCreated);
        Assert.Null(partial.Rows[0].GateFromCreated);
        Assert.Null(partial.Rows[0].GateFromStarted);
        Assert.Equal(0, partial.Rows[0].Queue);
        jobs[5] = [];
        var empty = Evaluate(Runs, jobs);
        Assert.Equal(0, empty.Rows[0].GateJobs);
        Assert.Null(empty.Rows[0].Queue);
        Assert.Equal(3, empty.Rows.Count);
        jobs.Remove(5);
        var unread = Evaluate(Runs, jobs);
        Assert.Equal(1, unread.Unread);
        Assert.Equal(2, unread.Rows.Count);
        var unmatched = Evaluate(Runs, Jobs, gatePattern: "^absent$");
        Assert.Null(unmatched.GateFromCreated);
        Assert.Null(unmatched.Queue);
        Assert.Empty(unmatched.GateNames);
        var noQueue = Evaluate([Runs[0]], new Dictionary<long, IReadOnlyList<Job>> { [1] = [new("product", null, null, T("10:10"))] });
        Assert.Equal(10, Assert.Single(noQueue.Rows).GateFromCreated);
        Assert.Null(noQueue.Queue);
    }

    [Fact]
    public void Cancelled_skipped_running_and_other_conclusions_keep_distinct_denominators()
    {
        var conclusions = new[] { "SUCCESS", "FAILURE", "timed_out", "STARTUP_FAILURE", "neutral", "stale", "action_required", "CANCELLED", "skipped" };
        var runs = conclusions.Select((c, i) => R(i, "10:00", "10:00", "10:10", c)).Append(
            R(20, "10:00", "10:00", "10:10", "failure", "in_progress")).Append(
            R(21, "10:00", "10:00", "10:10", null, "queued")).ToArray();
        var jobs = runs.ToDictionary(r => r.Id, _ => (IReadOnlyList<Job>)[]);
        var result = Evaluate(runs, jobs);
        Assert.Equal(2, result.Cancelled);
        Assert.Equal(2, result.Running);
        Assert.Equal(1, result.Success);
        Assert.Equal(3, result.Red);
        Assert.Equal(3, result.Other);
        Assert.Equal(75, result.RedPercent);
        Assert.Equal(new Day("2026-11-23", 1, 3, 75), Assert.Single(result.Days));
        var other = Evaluate([runs[4]], jobs);
        Assert.Null(other.RedPercent);
        Assert.Null(Assert.Single(other.Days).RedPercent);
        var none = Evaluate([runs[7]], jobs);
        Assert.Empty(none.Rows);
        Assert.Empty(none.Days);
        Assert.Null(none.GateFromCreated);
        Assert.Null(none.GateFromStarted);
        Assert.Null(none.Full);
        Assert.Null(none.Queue);
        Assert.Null(none.RedPercent);
        Assert.Empty(Evaluate([], jobs).Rows);
    }

    [Theory]
    [InlineData("2026-11-24T07:59:00Z", "2026-11-23")]
    [InlineData("2026-11-24T08:01:00Z", "2026-11-24")]
    [InlineData("2026-07-24T06:59:00Z", "2026-07-23")]
    [InlineData("2026-07-24T07:01:00Z", "2026-07-24")]
    public void Pacific_days_use_the_offset_and_daylight_saving_rules(string stamp, string day)
    {
        var at = At(stamp).ToOffset(TimeSpan.FromHours(5));
        var result = Evaluate([new(1, "completed", "success", at, at, at)], new Dictionary<long, IReadOnlyList<Job>> { [1] = [] });
        Assert.Equal(day, Assert.Single(result.Days).Date);
        Assert.Equal(stamp, Assert.Single(result.Rows).CreatedAt);
    }

    [Fact]
    public void Reruns_keep_both_clocks_and_midnight_days_separate()
    {
        Run[] runs = [R(31, "07:59", "07:59", "08:20", day: "24"), R(32, "08:01", "08:01", "08:20", day: "24"),
            R(33, "10:00", "10:30", "10:55", "failure") with { Attempt = 2 }];
        var jobs = new Dictionary<long, IReadOnlyList<Job>>
        {
            [31] = [J("product (ubuntu-latest)", "07:59", "07:59", "08:10", "24"), J("quality-gate", "08:11", "08:11", "08:12", "24")],
            [32] = [J("product (ubuntu-latest)", "08:01", "08:01", "08:10", "24"), J("quality-gate", "08:11", "08:11", "08:12", "24")],
            [33] = [J("product (ubuntu-latest)", "10:30", "10:30", "10:49"), J("quality-gate", "10:50", "10:50", "10:50")]
        };
        var result = Evaluate(runs, jobs);
        Assert.Equal(2, result.Days.Count);
        Assert.Equal("2026-11-23", result.Rows.Single(r => r.RunId == 31).Day);
        Assert.Equal("2026-11-24", result.Rows.Single(r => r.RunId == 32).Day);
        var rerun = result.Rows.Single(r => r.RunId == 33);
        Assert.Equal(2, rerun.Attempt);
        Assert.Equal(50, rerun.GateFromCreated);
        Assert.Equal(20, rerun.GateFromStarted);
        Assert.Equal(1, result.Reruns);
    }

    [Fact]
    public void The_ninetieth_rank_is_not_the_maximum_of_ten_runs()
    {
        var at = T("10:00");
        var runs = Enumerable.Range(1, 10).Select(i => new Run(i, "completed", "success", at, at, at.AddMinutes(i))).ToArray();
        var jobs = runs.ToDictionary(r => r.Id, r => (IReadOnlyList<Job>)[new("product", at, at, r.Updated)]);
        var result = Evaluate(runs, jobs);
        Assert.Equal(new Stats(5, 9), result.GateFromCreated);
        Assert.Equal(new Stats(5, 9), result.Full);
    }

    [Fact]
    public void Even_rank_rounding_and_name_order_are_invariant_across_cultures()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "en-US", "tr-TR", "ar-SA" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                var at = T("10:00");
                Run[] runs = [new(1, "COMPLETED", "SUCCESS", at, at, at.AddSeconds(3), 0),
                    new(2, "completed", "failure", at.AddMinutes(1), at.AddMinutes(1), at.AddMinutes(1).AddSeconds(9))];
                var jobs = new Dictionary<long, IReadOnlyList<Job>>
                {
                    [1] = [new("quality-gate", at, at.AddSeconds(3), at.AddSeconds(3)),
                        new("product (z)", at, at.AddSeconds(3), at.AddSeconds(3)),
                        new("product (a)", at, at, at), new("not-a-gate", at, at, at.AddHours(1))],
                    [2] = [new("quality-gate", at, at.AddSeconds(9), at.AddSeconds(69))]
                };
                var result = Evaluate(runs, jobs, gatePattern: "^(QUALITY-GATE|PRODUCT)( \\(|$)");
                Assert.Equal(new Stats(0, .2), result.GateFromCreated);
                Assert.Equal(new Stats(0, .2), result.Full);
                Assert.Equal(new Stats(0, .2), result.Queue);
                Assert.Equal(new[] { "product", "quality-gate" }, result.GateNames);
                Assert.Equal(1, result.Rows.Single(r => r.RunId == 1).Attempt);
                Assert.Equal("2026-11-23", Assert.Single(result.Days).Date);
            }
        }
        finally { CultureInfo.CurrentCulture = original; }
    }
}
