using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// The daily whole ring on main (#2567): the schedule runs every app job with both Arm64 legs and never releases, and a red run
// is one comment on the ring-drift issue naming each failed job and its runner image, on a stub gh.
public sealed class RingDriftCommandTests
{
    const string Sha = "abcdef0123456789abcdef0123456789abcdef01";
    const string RunUrl = "https://github.com/o/r/actions/runs/101";

    static YamlMappingNode Ci()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        return (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    static Dictionary<string, string?> Context(string eventName) => new()
    {
        ["github.event_name"] = eventName, ["github.ref"] = "refs/heads/main", ["github.repository"] = "danswett/agent-bridge",
        ["vars.APP_SIGNING"] = "true", ["needs.plan.outputs.app-installer"] = "true", ["needs.quality-gate.result"] = "success",
        ["needs.app-gate.result"] = "success", ["needs.app-gate.outputs.app"] = "success",
    };

    static object? Value(YamlNode node, string eventName)
    {
        var text = node.ToString().Trim();
        if (text.StartsWith("${{", StringComparison.Ordinal)) text = text[3..^2].Trim();
        if (text.StartsWith("fromJSON(", StringComparison.Ordinal)) text = text["fromJSON(".Length..^1];
        return MergeRuleTests.IfExpression.Value(text, Context(eventName));
    }

    [Fact]
    public void The_daily_schedule_runs_every_app_job_with_both_Arm64_legs_and_never_releases_signs_or_publishes()
    {
        var ci = Ci();
        var jobs = (YamlMappingNode)ci["jobs"];
        Assert.Equal("17 12 * * *", ((YamlMappingNode)((YamlSequenceNode)((YamlMappingNode)ci["on"])["schedule"])[0])["cron"].ToString());
        foreach (var id in new[] { "app-pack", "app" })
            Assert.Contains("\"runtime\":\"win-arm64\"", Assert.IsType<string>(Value(jobs[id]["strategy"]["matrix"]["include"], "schedule")), StringComparison.Ordinal);
        Assert.Equal(true, Value(jobs["app-installer"]["if"], "schedule"));
        Assert.Contains(((YamlSequenceNode)jobs["app-installer"]["strategy"]["matrix"]["include"]).Children, leg => leg["runtime"].ToString() == "win-arm64");

        var env = (YamlMappingNode)ci["env"];
        foreach (var (eventName, release) in new[] { ("schedule", false), ("push", true) })
        {
            Assert.Equal(release, Value(env["APP_RELEASE"], eventName));
            Assert.Equal(release, Value(env["APP_SIGNING"], eventName));
            Assert.Equal(release, Value(jobs["publish-gate"]["if"], eventName));
            Assert.Equal(release ? "signing" : "", Value(jobs["sign"]["environment"], eventName));
            Assert.Equal(release ? "windows-latest" : "ubuntu-latest", Value(jobs["sign"]["runs-on"], eventName));
        }

        // The release train (vars.AB_CI_RELEASE_TRAIN, design §3.10): a push builds no Arm64 app leg unless the installers run, whose
        // Arm64 leg installs it, and publishes nothing; the schedule and a critical release are unchanged.
        var include = jobs["app-pack"]["strategy"]["matrix"]["include"].ToString().Trim()[3..^2].Trim()["fromJSON(".Length..^1];
        foreach (var (eventName, installer, arm64, publishes) in new[]
                 { ("push", "true", true, false), ("push", "false", false, false), ("schedule", "false", true, false), ("workflow_dispatch", "false", true, true) })
        {
            var train = new Dictionary<string, string?>(Context(eventName))
                { ["vars.AB_CI_RELEASE_TRAIN"] = "true", ["needs.plan.outputs.app-installer"] = installer, ["inputs.critical-release"] = "true" };
            Assert.Equal(arm64, Assert.IsType<string>(MergeRuleTests.IfExpression.Value(include, train)).Contains("\"runtime\":\"win-arm64\"", StringComparison.Ordinal));
            Assert.Equal(publishes, MergeRuleTests.IfExpression.Value(jobs["publish-gate"]["if"].ToString().Trim(), train));
        }

        var drift = (YamlMappingNode)jobs["ring-drift"];
        Assert.Equal(true, Value(drift["if"], "schedule"));
        Assert.All(new[] { "push", "pull_request", "workflow_dispatch" }, eventName => Assert.Equal(false, Value(drift["if"], eventName)));
        Assert.Equal(["quality-gate", "app-gate"], ((YamlSequenceNode)drift["needs"]).Children.Select(n => n.ToString()));
        Assert.Equal("write", drift["permissions"]["issues"].ToString());
        Assert.Contains("ring-drift --run-id \"$RUN_ID\" --attempt \"$RUN_ATTEMPT\" --repository \"$REPOSITORY\" --issue 6020",
            ((YamlSequenceNode)drift["steps"]).Children.Last()["run"].ToString(), StringComparison.Ordinal);
    }

    sealed class Fixture
    {
        internal string Event = "schedule";
        internal object[] Jobs =
        [
            Job(10, "plan", "success"), Job(11, "app (win-arm64)", "failure"), Job(13, "ring-drift", null),
            Job(12, "product (windows-11-arm)", "timed_out"), Job(14, "app-installer (win-arm64)", "cancelled"),
        ];
        internal readonly List<string[]> Calls = [];
        internal string Output = "";

        static object Job(long id, string name, string? conclusion) =>
            new { id, name, conclusion, html_url = $"{RunUrl}/job/{id}", labels = new[] { name.Contains("arm", StringComparison.Ordinal) ? "windows-11-arm" : "ubuntu-latest" } };

        string Gh(IReadOnlyList<string> args)
        {
            Calls.Add([.. args]);
            return args[1] switch
            {
                "repos/o/r/actions/runs/101" => JsonSerializer.Serialize(new { @event = Event, head_branch = "main", head_sha = Sha, html_url = RunUrl }),
                "repos/o/r/actions/runs/101/attempts/1/jobs?per_page=100" => JsonSerializer.Serialize(new[] { new { jobs = Jobs.Take(3) }, new { jobs = Jobs.Skip(3) } }),
                "repos/o/r/actions/jobs/11/logs" => string.Join("\r\n",
                    "\uFEFF2026-12-01T12:17:01.0000000Z ##[group]Runner Image Provisioner", "2026-12-01T12:17:01.0000000Z Version: 20261101.9",
                    "2026-12-01T12:17:01.0000000Z ##[endgroup]", "2026-12-01T12:17:01.0000000Z ##[group]Runner Image",
                    "2026-12-01T12:17:01.0000000Z Image: windows-11-arm64", "2026-12-01T12:17:01.0000000Z Version: 20261124.1.0",
                    "2026-12-01T12:17:01.0000000Z ##[endgroup]", "2026-12-01T12:17:02.0000000Z Version: 1.2.3"),
                "repos/o/r/actions/jobs/12/logs" => throw new InvalidOperationException("HTTP 410: logs expired"),
                "-X" => "{}",
                _ => throw new InvalidOperationException("Unexpected API call"),
            };
        }

        internal void Execute()
        {
            using var output = new StringWriter();
            Assert.Equal(0, RingDriftCommand.Run(["--run-id", "101", "--attempt", "1", "--repository", "o/r", "--issue", "6020"], output, Gh));
            Output = output.ToString();
        }

        internal string[][] Writes => Calls.Where(call => call[1] == "-X").ToArray();
    }

    [Fact]
    public void A_red_scheduled_run_is_one_comment_naming_each_failed_job_and_its_runner_image()
    {
        var f = new Fixture();
        f.Execute();
        var write = Assert.Single(f.Writes);
        Assert.Equal(["api", "-X", "POST", "repos/o/r/issues/6020/comments", "-f"], write[..5]);
        Assert.Equal(string.Join("\n",
            "body=<!-- ring-drift-run:101/1 -->",
            $"Daily whole-ring run [101]({RunUrl}) on main at [abcdef0](https://github.com/o/r/commit/{Sha}) is red: 3 failed job(s).",
            "",
            "| Job | Result | Runner | Image | Image version |",
            "|---|---|---|---|---|",
            $"| [app (win-arm64)]({RunUrl}/job/11) | failure | windows-11-arm | windows-11-arm64 | 20261124.1.0 |",
            $"| [product (windows-11-arm)]({RunUrl}/job/12) | timed_out | windows-11-arm | not recorded | not recorded |",
            $"| [app-installer (win-arm64)]({RunUrl}/job/14) | cancelled | windows-11-arm | not recorded | not recorded |",
            "",
            "Each app job's \"SDK and runner image\" step logs the image and `dotnet --info`."), write[5]);
        Assert.Equal($"Commented on #6020: 3 failed job(s) in run 101.{Environment.NewLine}", f.Output);
    }

    [Fact]
    public void A_green_run_or_any_run_but_the_scheduled_main_one_writes_nothing()
    {
        var green = new Fixture { Jobs = [] };
        green.Execute();
        Assert.Empty(green.Writes);
        Assert.Equal($"No failed job in run 101: nothing written.{Environment.NewLine}", green.Output);

        var push = new Fixture { Event = "push" };
        push.Execute();
        Assert.Equal(["api", "repos/o/r/actions/runs/101"], Assert.Single(push.Calls));
        Assert.Throws<ArgumentException>(() => RingDriftCommand.Run(["--run-id", "101"], TextWriter.Null, _ => "{}"));
    }
}
