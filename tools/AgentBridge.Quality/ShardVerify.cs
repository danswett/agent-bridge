using System.Diagnostics;

namespace AgentBridge.Quality;

/// <summary>
/// The verify-only CI gate for the test shards (S4, #4104). It runs in the unprivileged build job (no secrets, no write token), after the build: for every built test assembly it
/// reads the test METHODS from metadata (<see cref="TestMethodScanner"/>) and asks the plan (<see cref="ShardPlanFile.RunningShards"/>, VSTest's own containment rule, case ignored)
/// which shards would run each. Exactly one, or the pull request fails, naming the method: a name holding the terms of two shards (it would run twice), or a method no shard runs.
/// A look-alike of one listed class (<c>XAnswerFlowTests</c> beside a listed <c>AnswerFlowTests</c>) runs once, with it, and passes. Fail closed: an unreadable plan, a missing or
/// unloadable assembly, one with no tests, or no assemblies at all, is a failure.
/// </summary>
internal static class ShardVerify
{
    /// <summary>The methods that would run in other than exactly one shard, each with the shards that would run it.</summary>
    public static IReadOnlyList<string> Check(ShardPlanFile plan, string project, IEnumerable<string> methods) =>
        [.. methods.Select(m => Violation(project, m, [.. plan.RunningShards(project, m)])).OfType<string>()];

    /// <summary>The failure for a method that would run in the given shards, or null when that is exactly one. Zero fails too: a method no shard runs is dropped.</summary>
    public static string? Violation(string project, string method, IReadOnlyCollection<int> shards) =>
        shards.Count == 1 ? null : $"{project}: {method} would run in shards [{string.Join(", ", shards)}], not exactly one";

    const string Usage = """
          shard-verify --plan FILE --dll TESTS.dll [--dll ...] [--max-seconds N]
                       [--max-remainder-share FRACTION] [--fail-remainder-share FRACTION]
              The verify-only CI gate for the shards: reads each built test assembly's methods from
              metadata alone (no test code runs) and fails unless every one runs in exactly one shard
              under VSTest's containment rule; also fails on an unreadable plan or assembly, an assembly
              with no tests, or none given. Names the offending methods. The remainder guard: a share of
              methods in the remainder shard (unlisted by the plan) above --max-remainder-share prints a
              ::warning:: and still passes; above --fail-remainder-share it fails.

        """;

    [QualityCommand("shard-verify", Usage, 5)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        var options = Program.ParseOptions(args);
        return Run(options.GetValueOrDefault("plan") ?? throw new ArgumentException("shard-verify needs --plan."),
            (options.GetValueOrDefault("dll") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries), output,
            TimeSpan.FromSeconds(int.Parse(options.GetValueOrDefault("max-seconds") ?? "120", System.Globalization.CultureInfo.InvariantCulture)),
            Share(options, "max-remainder-share"), Share(options, "fail-remainder-share"));
    }

    static double? Share(Dictionary<string, string> options, string name) =>
        !options.TryGetValue(name, out var text) ? null
        : double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var share) && share is >= 0 and <= 1 ? share
        : throw new ArgumentException($"--{name} needs a fraction from 0 to 1, not '{text}'.");

    /// <summary>
    /// The remainder guard (audit B2, #6331): the plan rots as new classes land unlisted in the remainder shard, which grows until it nears the job's timeout.
    /// Above <paramref name="warnShare"/> this is a <c>::warning::</c> annotation and a pass, so plan drift never turns main red on an unrelated merge;
    /// only above <paramref name="failShare"/>, a hard ceiling, does it fail. Null when the share is within both.
    /// </summary>
    public static (string Message, bool Fails)? RemainderGuard(int remainder, int total, int remainderShard, double? warnShare, double? failShare)
    {
        var share = total == 0 ? 0 : (double)remainder / total;
        var fails = share > failShare;
        if (!fails && !(share > warnShare)) { return null; }
        var threshold = fails ? failShare!.Value : warnShare!.Value;
        return ($"the remainder shard (shard {remainderShard}) runs {remainder} of {total} test methods ({Percent(share)}) "
            + $"because the plan does not list them, above the {Percent(threshold)} {(fails ? "failure ceiling" : "threshold")}; "
            + "regenerate quality/test-shards.json with shard-plan from a recent main run's coverage-windows-latest-N TRX; see quality/README.md S4", fails);
    }

    static string Percent(double share) => (share * 100).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%";

    public static int Run(string planFile, IReadOnlyList<string> dlls, TextWriter output, TimeSpan timeout, double? warnShare = null, double? failShare = null)
    {
        var clock = Stopwatch.StartNew();
        ShardPlanFile plan;
        try { plan = ShardPlanFile.Parse(File.ReadAllText(planFile)); }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            output.WriteLine($"FAIL: the shard plan cannot be read: {e.Message}");
            return 1;
        }
        if (dlls.Count == 0)
        {
            output.WriteLine("FAIL: no test assemblies were given (--dll), so nothing was verified");
            return 1;
        }
        var problems = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var total = 0;
        var remainder = 0;
        foreach (var dll in dlls)
        {
            var project = Path.GetFileNameWithoutExtension(dll);
            seen.Add(project);
            if (clock.Elapsed > timeout) { problems.Add($"{project}: not verified, the {timeout.TotalSeconds:0}-second time box ran out"); continue; }
            IReadOnlyList<string> methods;
            try { methods = TestMethodScanner.Scan(dll); }
            catch (Exception e) when (e is IOException or BadImageFormatException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
            {
                problems.Add($"{project}: cannot be read: {e.Message}");
                continue;
            }
            if (methods.Count == 0) { problems.Add($"{project}: no test methods found in {dll}"); continue; }
            total += methods.Count;
            var runs = methods.Select(m => (Method: m, Shards: plan.RunningShards(project, m).ToArray())).ToList();
            problems.AddRange(runs.Select(r => Violation(project, r.Method, r.Shards)).OfType<string>());
            remainder += runs.Count(r => r.Shards is [var only] && only == plan.Shards);
        }
        problems.AddRange(plan.Projects.Where(p => !seen.Contains(p)).Select(p => $"{p}: named in the plan but its assembly was not given"));
        foreach (var problem in problems) { output.WriteLine($"FAIL: {problem}"); }
        if (problems.Count > 0) { return 1; }
        output.WriteLine($"ok: {total} test methods in {dlls.Count} assemblies each run in exactly one of {plan.Shards} shards; {remainder} run in the remainder");
        if (RemainderGuard(remainder, total, plan.Shards, warnShare, failShare) is not { } guard) { return 0; }
        output.WriteLine(guard.Fails ? $"FAIL: {guard.Message}" : $"::warning title=Shard plan drift::{guard.Message}");
        return guard.Fails ? 1 : 0;
    }
}
