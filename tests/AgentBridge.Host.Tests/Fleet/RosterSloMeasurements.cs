using System.Diagnostics;
using System.Globalization;

// Test-only, directed offline samples, not a production availability estimate.
internal sealed class RosterSloMeasurements(Action<string> output)
{
    internal enum Miss { Truncated, Stale, RelayReadFailed, Timeout }
    internal sealed record Sample(string Operation, double Milliseconds, Miss? Cause);
    internal readonly List<Sample> Reads = [];
    internal readonly List<double> FleetVisibility = [];
    internal const decimal Target = 99.999m;
    internal decimal Availability => 100m * Reads.Count(s => s.Cause is null) / Reads.Count;
    internal decimal Budget => ErrorBudget(Reads.Count);
    internal int Misses => Reads.Count(s => s.Cause is not null);
    internal bool WithinBudget => FitsBudget(Reads.Count, Misses);
    internal static decimal ErrorBudget(int reads) => reads * (1m - Target / 100m);
    internal static bool FitsBudget(int reads, int misses) => misses <= ErrorBudget(reads);

    internal void Read(string operation, Func<Miss?> read)
    {
        var started = Stopwatch.GetTimestamp();
        Miss? cause;
        try { cause = read(); }
        catch (TimeoutException) { cause = Miss.Timeout; }
        catch (IOException) { cause = Miss.RelayReadFailed; }
        Reads.Add(new(operation, Stopwatch.GetElapsedTime(started).TotalMilliseconds, cause));
        if (cause is { } miss) { output($"miss read={Reads.Count} op={operation} cause={Code(miss)}"); }
    }

    internal static string Code(Miss cause) => cause switch
    {
        Miss.Truncated => "truncated", Miss.Stale => "stale",
        Miss.RelayReadFailed => "relay_read_failed", Miss.Timeout => "timeout",
        _ => throw new ArgumentOutOfRangeException(nameof(cause)),
    };

    // Nearest rank: for 20 observations p95 is index 18, not the maximum.
    internal static double Percentile(IEnumerable<double> values, double percentile)
    {
        var sorted = values.Order().ToArray();
        return sorted[(int)Math.Ceiling(sorted.Length * percentile) - 1];
    }
    internal double P95(string operation) => Percentile(Reads.Where(s => s.Operation == operation).Select(s => s.Milliseconds), .95);

    internal string Report(string scope)
    {
        var causes = string.Join(" ", Enum.GetValues<Miss>().Select(m => $"{Code(m)}={Reads.Count(s => s.Cause == m)}"));
        var latency = string.Join(" ", Reads.Select(s => s.Operation).Distinct().Select(op => string.Create(CultureInfo.InvariantCulture, $"{op}.p95={P95(op):F2}ms")));
        var freshness = FleetVisibility.Count == 0 ? "not-measured" : string.Create(CultureInfo.InvariantCulture, $"{Percentile(FleetVisibility, .99):F2}ms");
        return string.Create(CultureInfo.InvariantCulture,
            $"OFFLINE {scope}: reads={Reads.Count} correct={Reads.Count - Misses} availability={Availability:F6}% target={Target}% " +
            $"budget={Budget:F6}reads remaining={Budget - Misses:F6}reads slo={(WithinBudget ? "PASS" : "FAIL")} " +
            $"freshness.p99={freshness} {latency} {causes}");
    }
}
