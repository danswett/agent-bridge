using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class LogcapAlerts
{
    const string Usage = """
          logcap-alerts [--repo DIR]
              Checks the A-LOGCAP queries, Bicep alert wiring and Built alert inventory offline.

        """;

    [QualityCommand("logcap-alerts", Usage, 2)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(Program.ParseOptions(args).GetValueOrDefault("repo") ?? ChangedFiles.RepoRoot(Directory.GetCurrentDirectory()), output);

    internal static int Run(string root, TextWriter output)
    {
        try
        {
            return CheckInputs(root, output);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            output.WriteLine($"FAIL: {e.Message}");
            return 1;
        }
    }

    static int CheckInputs(string root, TextWriter output)
    {
        var kql = File.ReadAllText(Path.Combine(root, "ops", "queries", "relay.kql"));
        var monitoring = File.ReadAllText(Path.Combine(root, "infra", "modules", "monitoring.bicep"));
        var main = File.ReadAllText(Path.Combine(root, "infra", "main.bicep"));
        var alerts = File.ReadAllLines(Path.Combine(root, "ops", "alerts.md"));
        var failures = new List<string>();
        void Check(bool ok, string what) { if (!ok) failures.Add(what); }
        static bool Match(string text, string pattern) =>
            Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        foreach (var id in new[] { "logcap-80", "logcap-overquota" })
        {
            Check(Match(kql, $@"(?m)^// ==== {id}:"), $"relay.kql has no '// ==== {id}' query");
            Check(monitoring.Contains($"'{id}:'", StringComparison.Ordinal), $"monitoring.bicep does not load the '{id}' query from relay.kql");
        }
        Check(Match(monitoring, @"loadTextContent\(.*ops/queries/relay\.kql"), "monitoring.bicep does not read ops/queries/relay.kql");
        Check(Regex.Matches(monitoring, @"Microsoft\.Insights/scheduledQueryRules").Count >= 3, "monitoring.bicep needs two new scheduledQueryRules");
        Check(Match(monitoring, "(?s)A-LOGCAP 80 percent.*?severity: 2.*?autoMitigate: true"), "the 80% rule must be severity 2 with autoMitigate");
        Check(Match(monitoring, "(?s)A-LOGCAP collection stopped.*?severity: 2.*?autoMitigate: true"), "the stopped rule must be severity 2 with autoMitigate");
        Check(Regex.Matches(monitoring, @"ops/runbooks/log-cap\.md").Count >= 2, "both rule descriptions must name ops/runbooks/log-cap.md");
        Check(Match(main, @"logDailyCapGb:\s*logDailyCapGb"), "main.bicep does not pass logDailyCapGb to the monitoring module");
        Check(alerts.Count(line => Match(line, @"^\| A-LOGCAP ") && Match(line, @"\| Built \|")) == 1, "ops/alerts.md does not list A-LOGCAP as Built");

        if (failures.Count == 0)
            output.WriteLine("A-LOGCAP checks passed");
        else
            foreach (var failure in failures)
                output.WriteLine($"FAIL: {failure}");
        return failures.Count == 0 ? 0 : 1;
    }
}
