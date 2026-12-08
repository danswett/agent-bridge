using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class CiSpeed
{
    internal sealed record Run(long Id, string Status, string? Conclusion, DateTimeOffset Created,
        DateTimeOffset Started, DateTimeOffset Updated, int Attempt = 1);
    internal sealed record Job(string Name, DateTimeOffset? Created, DateTimeOffset? Started, DateTimeOffset? Completed);
    internal sealed record Row(long RunId, string CreatedAt, string Day, string? Conclusion, int Attempt,
        int GateJobs, string GateNames, double? GateFromCreated, double? GateFromStarted, double Full, double? Queue);
    internal sealed record Stats(double Median, double P90);
    internal sealed record Day(string Date, int Success, int Red, double? RedPercent);
    internal sealed record Result(int SampledRuns, int Cancelled, int Running, int Unread, IReadOnlyList<Row> Rows,
        IReadOnlyList<Day> Days, IReadOnlyList<string> GateNames, Stats? GateFromCreated, Stats? GateFromStarted,
        Stats? Full, Stats? Queue)
    {
        internal int Success => Rows.Count(r => Same(r.Conclusion, "success"));
        internal int Red => Rows.Count(r => IsRed(r.Conclusion));
        internal int Other => Rows.Count - Success - Red;
        internal int Reruns => Rows.Count(r => r.Attempt > 1);
        internal double? RedPercent => Rate(Red, Success);
    }

    static readonly StringComparer Names = StringComparer.InvariantCultureIgnoreCase;
    static bool Same(string? value, string expected) => Names.Equals(value, expected);
    static bool Excluded(Run run) => Same(run.Conclusion, "cancelled") || Same(run.Conclusion, "skipped");
    static bool IsRed(string? value) => Same(value, "failure") || Same(value, "timed_out") || Same(value, "startup_failure");
    static double? Rate(int red, int success) => red + success == 0 ? null : Math.Round(100d * red / (red + success), 1);

    internal static Result Evaluate(IEnumerable<Run> input, IReadOnlyDictionary<long, IReadOnlyList<Job>> jobs,
        int runs = 100, string gatePattern = @"^(product|quality-gate)( \(|$)")
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(runs);
        var pattern = new Regex(gatePattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var all = input.OrderByDescending(r => r.Created).Take(runs).ToArray();
        var measured = all.Where(r => Same(r.Status, "completed") && !Excluded(r)).ToArray();
        var rows = measured.Where(r => jobs.ContainsKey(r.Id)).Select(r => Measure(r, jobs[r.Id], pattern)).ToArray();
        var days = rows.GroupBy(r => r.Day).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g =>
        {
            var success = g.Count(r => Same(r.Conclusion, "success"));
            var red = g.Count(r => IsRed(r.Conclusion));
            return new Day(g.Key, success, red, Rate(red, success));
        }).ToArray();
        var names = rows.SelectMany(r => r.GateNames.Split('|')).Where(n => n.Length > 0)
            .Distinct(Names).Order(Names).ToArray();
        return new(all.Length, all.Count(Excluded), all.Count(r => !Same(r.Status, "completed")),
            measured.Length - rows.Length, rows, days, names,
            Summarize(rows.Select(r => r.GateFromCreated)), Summarize(rows.Select(r => r.GateFromStarted)),
            Summarize(rows.Select(r => (double?)r.Full)), Summarize(rows.Select(r => r.Queue)));
    }

    static Row Measure(Run run, IReadOnlyList<Job> jobs, Regex pattern)
    {
        var gate = jobs.Where(j => pattern.IsMatch(j.Name)).ToArray();
        var ends = gate.Where(j => j.Completed.HasValue).Select(j => j.Completed!.Value).ToArray();
        DateTimeOffset? last = gate.Length > 0 && ends.Length == gate.Length ? ends.Max() : null;
        var waits = gate.Where(j => j.Started.HasValue && j.Created.HasValue)
            .Select(j => (j.Started!.Value - j.Created!.Value).TotalMinutes).ToArray();
        var names = gate.Select(j => Regex.Replace(j.Name, @" \(.*$", "")).Distinct(Names).Order(Names);
        return new(run.Id, run.Created.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            PacificDay(run.Created), run.Conclusion, run.Attempt > 0 ? run.Attempt : 1, gate.Length,
            string.Join('|', names), last.HasValue ? Math.Round((last.Value - run.Created).TotalMinutes, 1) : null,
            last.HasValue ? Math.Round((last.Value - run.Started).TotalMinutes, 1) : null,
            Math.Round((run.Updated - run.Started).TotalMinutes, 1), waits.Length > 0 ? Math.Round(waits.Max(), 1) : null);
    }

    static Stats? Summarize(IEnumerable<double?> input)
    {
        var values = input.Where(v => v.HasValue).Select(v => v!.Value).Order().ToArray();
        if (values.Length == 0) return null;
        return new(values[(int)Math.Ceiling(.5 * values.Length) - 1], values[(int)Math.Ceiling(.9 * values.Length) - 1]);
    }

    static string PacificDay(DateTimeOffset at)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "Pacific Standard Time" : "America/Los_Angeles");
        return TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
