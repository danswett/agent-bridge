using System.Diagnostics;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// The critical-fix override (docs/app-windows.md, "Spacing"): a run of ci.yml by hand passes the
// plan job's guard as a critical release only on main and only with a reason, before anything is
// read or built; and the publish path it opens keeps publish-gate's form (CiPlan: no ||).
// The release dispatch (release: dev or train, docs/design/validation-rings-and-release-train.md §3.10) passes it only for a
// commit main's R0 and R1 passed, after a daily ring that wasn't red, not released yet, and (dev) inside 4 a day.
public class CriticalReleaseTests
{
    const string Override = "!(github.event_name == 'workflow_dispatch' && !inputs.critical-release && inputs.release != 'dev' && inputs.release != 'train')";
    static readonly string Sha = new('a', 40);

    static string Root => ChangedFiles.RepoRoot(AppContext.BaseDirectory);

    static YamlMappingNode Ci()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(Root, ".github", "workflows", "ci.yml"))));
        return (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    static YamlMappingNode Job(string name) => (YamlMappingNode)((YamlMappingNode)Ci()["jobs"])[name];

    static YamlMappingNode Step(string job, string namePrefix) => ((YamlSequenceNode)Job(job)["steps"]).Children.Cast<YamlMappingNode>()
        .Single(s => s.Children.TryGetValue(new YamlScalarNode("name"), out var n) && n.ToString().StartsWith(namePrefix, StringComparison.Ordinal));

    static (int Code, string Output) RunGuard(string critical, string reason, string reference, string force = "false",
        string release = "none", Dictionary<string, string>? api = null)
    {
        // Git's bash on Windows, as GitHub's Windows runners have it; the guard itself runs on Ubuntu.
        var bash = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe")
            : "/bin/bash";
        // gh, if the guard reaches it, says so and fails: a critical release decides before reading anything. With api, it
        // answers each read (after --jq) from the first key its path contains, and fails a read no key names.
        var fake = api is null ? "gh() { echo 'gh was called'; return 1; }\n"
            : "gh() { echo \"gh $2\" >&2; case \"$2\" in " + string.Concat(api.Select(a => $"*'{a.Key}'*) echo '{a.Value}' ;; ")) + "*) return 1 ;; esac; }\n";
        var script = fake + Step("plan", "A run by hand")["run"];
        var start = new ProcessStartInfo(bash, ["-c", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (key, value) in new[] { ("CRITICAL", critical), ("REASON", reason), ("REF", reference), ("FORCE", force),
                     ("RELEASE", release), ("RUN_ID", "42"), ("SHA", Sha), ("REPO", "danswett/agent-bridge"), ("RUNNER_TEMP", Path.GetTempPath()) })
            start.Environment[key] = value;
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output);
    }

    [Fact]
    public void A_critical_release_on_main_with_a_reason_passes_the_plan_guard_without_reading_anything()
    {
        var (code, output) = RunGuard("true", "the relay drops every message", "refs/heads/main");
        Assert.True(code == 0, output);
        Assert.DoesNotContain("gh was called", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("true", "", "refs/heads/main", "false", "critical-release needs critical-reason")]
    [InlineData("true", " \t\n", "refs/heads/main", "false", "critical-release needs critical-reason")]
    [InlineData("true", "a reason", "refs/heads/fix", "false", "critical-release only on main")]
    [InlineData("false", "a reason", "refs/heads/main", "false", "a run by hand is only for critical-release=true")]
    [InlineData("true", "a reason", "refs/heads/main", "false", "critical-release and release=dev are two releases", "dev")]
    [InlineData("false", "", "refs/heads/fix", "false", "release=train only on main", "train")]
    [InlineData("false", "", "refs/heads/main", "false", "release is none, dev or train, not beta", "beta")]
    public void Any_other_run_by_hand_on_main_is_refused_before_the_build(string critical, string reason, string reference, string force, string says,
        string release = "none")
    {
        var (code, output) = RunGuard(critical, reason, reference, force, release);
        Assert.True(code != 0, output);
        Assert.Contains(says, output, StringComparison.Ordinal);
        Assert.DoesNotContain("gh was called", output, StringComparison.Ordinal);
    }

    static Dictionary<string, string> Green() => new()
    {
        ["ci.yml/runs?head_sha="] = "success", ["full.yml/runs"] = "success", ["event=schedule"] = "success",
        ["/releases?"] = "v0.1.100", ["/commits/v0.1.100"] = new string('b', 40), ["event=workflow_dispatch"] = "101\n102\n103",
    };

    [Theory]
    [InlineData("dev")]
    [InlineData("train")]
    public void A_release_dispatch_of_a_validated_unreleased_commit_passes_the_plan_guard(string release)
    {
        var (code, output) = RunGuard("false", "", "refs/heads/main", release: release, api: Green());
        Assert.True(code == 0, output);
        Assert.Contains($"release={release} of {Sha}: R0 and R1 green", output, StringComparison.Ordinal);
        // Only dev counts today's dispatches; the train's 4-hour cadence is publish-pending's.
        Assert.Equal(release == "dev", output.Contains("event=workflow_dispatch", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ci.yml/runs?head_sha=", "failure", "dev", "R0 (ci.yml's push run) for")]
    [InlineData("ci.yml/runs?head_sha=", "none", "train", "R0 (ci.yml's push run) for")]
    [InlineData("full.yml/runs", "none", "train", "R1 (full.yml, Full")]
    [InlineData("full.yml/runs", "failure", "dev", "R1 (full.yml, Full")]
    [InlineData("event=schedule", "failure", "train", "the latest daily whole ring is failure")]
    [InlineData("/commits/v0.1.100", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "train", "is already released as v0.1.100")]
    [InlineData("event=workflow_dispatch", "101\n102\n103\n104", "dev", "4 dev or critical releases in the last 24 hours")]
    [InlineData("full.yml/runs", null, "dev", "couldn't read R1")]
    public void A_release_dispatch_is_refused_before_the_build_unless_main_validated_it(string read, string? answer, string release, string says)
    {
        var api = Green();
        if (answer is null) api.Remove(read); else api[read] = answer;
        var (code, output) = RunGuard("false", "", "refs/heads/main", release: release, api: api);
        Assert.True(code != 0, output);
        Assert.Contains(says, output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_train_dispatch_is_not_counted_against_the_daily_cap()
    {
        var api = Green();
        api["event=workflow_dispatch"] = string.Join('\n', Enumerable.Range(101, 9));
        var (code, output) = RunGuard("false", "", "refs/heads/main", release: "train", api: api);
        Assert.True(code == 0, output);
    }

    [Fact]
    public void The_publish_path_is_a_push_or_a_critical_release_on_main_and_the_reason_reaches_publish_through_the_environment()
    {
        var gate = Job("publish-gate")["if"].ToString();
        Assert.DoesNotContain("||", gate, StringComparison.Ordinal);
        foreach (var expression in new[] { gate, ((YamlMappingNode)Ci()["env"])["APP_RELEASE"].ToString(), ((YamlMappingNode)Ci()["env"])["APP_SIGNING"].ToString() })
        {
            Assert.Contains(Override, expression, StringComparison.Ordinal);
            Assert.Contains("github.ref == 'refs/heads/main'", expression, StringComparison.Ordinal);
            Assert.Contains("github.event_name != 'pull_request'", expression, StringComparison.Ordinal);
        }
        var publish = Step("publish", "Publish the pre-release");
        var run = publish["run"].ToString();
        Assert.Contains("$sign.SkipSpacingReason = $env:CRITICAL_REASON", run, StringComparison.Ordinal);
        Assert.DoesNotContain("inputs.", run, StringComparison.Ordinal);
        Assert.Equal("${{ inputs.critical-reason }}", ((YamlMappingNode)publish["env"])["CRITICAL_REASON"].ToString());
    }
}
