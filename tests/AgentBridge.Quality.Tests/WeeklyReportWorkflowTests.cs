using System.Diagnostics;
using System.Globalization;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

[Trait("Category", "Process")]
public sealed class WeeklyReportWorkflowTests
{
    static readonly YamlMappingNode Workflow = Load();

    [Theory]
    [InlineData("2026-01-05T16:00:00Z", "0 16 * * 1")]
    [InlineData("2026-07-06T15:00:00Z", "0 15 * * 1")]
    [InlineData("2026-03-08T09:59:59Z", "0 16 * * 1")]
    [InlineData("2026-03-08T10:00:00Z", "0 15 * * 1")]
    [InlineData("2026-11-01T08:59:59Z", "0 15 * * 1")]
    [InlineData("2026-11-01T09:00:00Z", "0 16 * * 1")]
    public void Only_the_schedule_matching_Pacific_daylight_time_runs_and_posts(string now, string selected)
    {
        foreach (var cron in new[] { "0 15 * * 1", "0 16 * * 1", "unexpected" })
        {
            var result = Run("Whether to report, and to post", new()
            {
                ["EVENT"] = "schedule",
                ["CRON"] = cron,
                ["TEST_NOW"] = now
            });
            Assert.True(result.Code == 0, result.Log);
            var enabled = cron == selected ? "true" : "false";
            Assert.Equal($"run={enabled}\npost={enabled}\n", result.Output);
        }
    }

    [Theory]
    [InlineData("workflow_dispatch", "false", "refs/heads/main", "danswett/agent-bridge", "true")]
    [InlineData("workflow_dispatch", "true", "refs/heads/main", "danswett/agent-bridge", "false")]
    [InlineData("workflow_dispatch", "", "refs/heads/main", "danswett/agent-bridge", "false")]
    [InlineData("workflow_dispatch", "false", "refs/heads/topic", "danswett/agent-bridge", "false")]
    [InlineData("workflow_dispatch", "false", "refs/heads/main", "example/fork", "false")]
    [InlineData("pull_request", "", "refs/pull/42/merge", "danswett/agent-bridge", "false")]
    public void Dispatch_and_PR_dry_runs_preserve_the_posting_fences(string eventName, string dryRun,
        string reference, string repo, string post)
    {
        var result = Run("Whether to report, and to post", new()
        {
            ["EVENT"] = eventName,
            ["DRY_RUN"] = dryRun,
            ["REF"] = reference,
            ["REPO"] = repo
        });
        Assert.True(result.Code == 0, result.Log);
        Assert.Equal($"run=true\npost={post}\n", result.Output);
    }

    [Theory]
    [InlineData("true", "_Posting on #357._")]
    [InlineData("false", "_Dry run: posted nowhere but here._")]
    public void The_native_report_is_logged_and_preserved_verbatim_in_the_artifact_and_summary(string post, string note)
    {
        var result = Run("Report", new() { ["POST"] = post });
        Assert.True(result.Code == 0, result.Log);
        Assert.Contains("<report>\n<--slug>\n<danswett/agent-bridge>\n<--run-url>\n<https://example/run/42>\n<--out>\n",
            result.Calls, StringComparison.Ordinal);
        Assert.Contains(" space/weekly-report/report.md>", result.Calls, StringComparison.Ordinal);
        Assert.Contains(ReportText, result.Log, StringComparison.Ordinal);
        Assert.Equal(ReportText, result.Report);
        Assert.Equal(ReportText + "\n" + note + "\n", result.Summary);
    }

    [Fact]
    public void A_failed_native_report_cannot_publish_a_stale_summary()
    {
        var result = Run("Report", new() { ["REPORT_EXIT"] = "17" });
        Assert.NotEqual(0, result.Code);
        Assert.Contains("<report>", result.Calls, StringComparison.Ordinal);
        Assert.Empty(result.Summary);
    }

    [Fact]
    public void A_failed_Pacific_time_lookup_produces_no_permission_outputs()
    {
        var result = Run("Whether to report, and to post", new()
        {
            ["EVENT"] = "schedule",
            ["DATE_EXIT"] = "19"
        });
        Assert.NotEqual(0, result.Code);
        Assert.Empty(result.Output);
    }

    const string ReportText = "# Report\nLiteral $(printf injected), `code`, and *Markdown*.\n";
    sealed record Result(int Code, string Log, string Output, string Calls, string Report, string Summary);

    static Result Run(string name, Dictionary<string, string> overrides)
    {
        var steps = (YamlSequenceNode)((YamlMappingNode)((YamlMappingNode)Workflow["jobs"])["report"])["steps"];
        var step = steps.Children.Cast<YamlMappingNode>().Single(s =>
            s.Children.TryGetValue("name", out var value) && value.ToString() == name);
        Assert.Equal("bash", step["shell"].ToString());
        Assert.False(step.Children.ContainsKey("continue-on-error"));
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"weekly-{Guid.NewGuid():N} space")).FullName;
        try
        {
            var bash = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe")
                : "/bin/bash";
            var script = """
                date() {
                  if [[ "$DATE_EXIT" != 0 ]]; then return "$DATE_EXIT"; fi
                  [[ "$TZ" == America/Los_Angeles && "$*" == +%z ]] || return 99
                  printf '%s\n' "$TEST_OFFSET"
                }
                gh() { echo 'Unexpected GitHub call' >&2; return 99; }
                dotnet() {
                  printf '<%s>\n' "$@" >> "$CALLS"
                  while (( $# )); do
                    if [[ "$1" == --out ]]; then printf '%s' "$REPORT_TEXT" > "$2"; break; fi
                    shift
                  done
                  printf '%s' "$REPORT_TEXT"
                  return "$REPORT_EXIT"
                }
                """ + "\n" + step["run"];
            var start = new ProcessStartInfo(bash, ["--noprofile", "--norc", "-e", "-o", "pipefail", "-c", script])
            {
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            var instant = DateTimeOffset.Parse(overrides.GetValueOrDefault("TEST_NOW") ?? "2026-01-05T16:00:00Z", CultureInfo.InvariantCulture);
            var offset = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles").GetUtcOffset(instant);
            foreach (var key in new[] { "GH_TOKEN", "GITHUB_TOKEN", "BASH_ENV", "ENV" }) start.Environment.Remove(key);
            foreach (var (key, value) in new Dictionary<string, string>
            {
                ["EVENT"] = "workflow_dispatch",
                ["CRON"] = "",
                ["DRY_RUN"] = "",
                ["POST"] = "false",
                ["DATE_EXIT"] = "0",
                ["REF"] = "refs/heads/main",
                ["REPO"] = "danswett/agent-bridge",
                ["EPIC"] = "357",
                ["RUN_URL"] = "https://example/run/42",
                ["REPORT_EXIT"] = "0",
                ["REPORT_TEXT"] = ReportText,
                ["TEST_OFFSET"] = (offset < TimeSpan.Zero ? "-" : "+") + offset.ToString("hhmm", CultureInfo.InvariantCulture),
                ["RUNNER_TEMP"] = dir.Replace('\\', '/'),
                ["CALLS"] = Path.Combine(dir, "calls").Replace('\\', '/'),
                ["GITHUB_OUTPUT"] = Path.Combine(dir, "output").Replace('\\', '/'),
                ["GITHUB_STEP_SUMMARY"] = Path.Combine(dir, "summary").Replace('\\', '/')
            }.Concat(overrides))
                start.Environment[key] = value;
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15_000))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("The fake-only weekly report step did not finish.");
            }
            string Read(string path) => File.Exists(Path.Combine(dir, path)) ? File.ReadAllText(Path.Combine(dir, path)) : "";
            return new(process.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult(),
                Read("output"), Read("calls"), Read(Path.Combine("weekly-report", "report.md")), Read("summary"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    static YamlMappingNode Load()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory),
            ".github", "workflows", "weekly-report.yml"))));
        return (YamlMappingNode)yaml.Documents[0].RootNode;
    }
}
