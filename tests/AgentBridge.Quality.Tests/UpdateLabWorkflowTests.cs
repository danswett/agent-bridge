using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class UpdateLabWorkflowTests
{
    static readonly string Root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    static readonly string Text = File.ReadAllText(Path.Combine(Root, ".github", "workflows", "update-lab.yml")).Replace("\r\n", "\n");
    static readonly string Harness = File.ReadAllText(Path.Combine(Root, "quality", "lab", "update-lab.ps1")).Replace("\r\n", "\n");

    static YamlMappingNode Workflow()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(Text));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    static YamlMappingNode Job => (YamlMappingNode)Assert.Single(((YamlMappingNode)Workflow()["jobs"]).Children, j => j.Key.ToString() == "lab").Value;
    static readonly YamlMappingNode[] Steps = ((YamlSequenceNode)Job["steps"]).Children.Cast<YamlMappingNode>().ToArray();
    static string Run(YamlMappingNode step) => step.Children.TryGetValue("run", out var run) ? run.ToString() : "";
    static YamlMappingNode Stage(string stage) => Assert.Single(Steps, s => Run(s).Contains($"update-lab.ps1 -Stage {stage} ", StringComparison.Ordinal));

    const string Main = "refs/heads/main";

    // GitHub's == on strings: no case, and a variable that is not set is the empty string.
    static bool Holds(Expr expression, string? variable, string gitRef) => expression switch
    {
        Expr.Or or => or.Arms.Any(arm => Holds(arm, variable, gitRef)),
        Expr.And and => and.Arms.All(arm => Holds(arm, variable, gitRef)),
        Expr.Compare { Left: Expr.Path { Text: "vars.AB_UPDATE_LAB" }, Op: "==", Right: Expr.Literal { Value: string value } } =>
            string.Equals(variable ?? "", value, StringComparison.OrdinalIgnoreCase),
        Expr.Compare { Left: Expr.Path { Text: "github.ref" }, Op: "==", Right: Expr.Literal { Value: string value } } =>
            string.Equals(gitRef, value, StringComparison.OrdinalIgnoreCase),
        _ => throw new InvalidOperationException($"the lab's condition reads more than its own variable and ref: {expression}"),
    };

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("off", false)]
    [InlineData("on", false)]
    [InlineData("true", false)]
    [InlineData("record", true)]
    [InlineData("gate", true)]
    public void The_only_job_does_nothing_unless_the_repository_variable_says_record_or_gate(string? variable, bool runs)
    {
        Assert.Equal(["lab"], ((YamlMappingNode)Workflow()["jobs"]).Children.Keys.Select(k => k.ToString()));
        Assert.Equal(runs, Holds(Expr.Parse(Job["if"].ToString()), variable, Main));
        Assert.Equal("${{ vars.AB_UPDATE_LAB }}", ((YamlMappingNode)Job["env"])["LAB_MODE"].ToString());
        Assert.EndsWith(" -Mode $env:LAB_MODE", Run(Stage("run")), StringComparison.Ordinal);
    }

    // The lab that judges is the dispatched ref's own workflow and harness, so a dispatch from any other branch,
    // a tag or a pull request's ref would let that ref write the verdict. Only main's lab may run, in either mode.
    [Theory]
    [InlineData(Main, "record", true)]
    [InlineData(Main, "gate", true)]
    [InlineData("refs/heads/updates/lab-stage1-e", "record", false)]
    [InlineData("refs/heads/updates/lab-stage1-e", "gate", false)]
    [InlineData("refs/heads/main-next", "gate", false)]
    [InlineData("refs/heads/feature/refs/heads/main", "gate", false)]
    [InlineData("refs/tags/v1.2.3", "gate", false)]
    [InlineData("refs/pull/8454/merge", "gate", false)]
    [InlineData("", "gate", false)]
    public void The_lab_runs_only_when_dispatched_on_main(string gitRef, string variable, bool runs)
    {
        Assert.Equal(runs, Holds(Expr.Parse(Job["if"].ToString()), variable, gitRef));
    }

    // The job's if: compares without case, so a branch named Main would pass it. Its first step stops the job
    // unless the ref is main exactly, before anything is built, run or judged.
    [Theory]
    [InlineData(Main, true)]
    [InlineData("refs/heads/Main", false)]
    [InlineData("refs/heads/MAIN", false)]
    [InlineData("REFS/HEADS/main", false)]
    [InlineData("refs/heads/main-next", false)]
    [InlineData("", false)]
    public void Its_first_step_stops_any_ref_but_main_exactly(string gitRef, bool continues)
    {
        var first = Steps[0];
        Assert.Equal("pwsh", first.Children.TryGetValue("shell", out var shell) ? shell.ToString() : "");
        Assert.False(first.Children.ContainsKey("if"));
        var start = new System.Diagnostics.ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-Command", Run(first)]) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["GITHUB_REF"] = gitRef;
        using var p = System.Diagnostics.Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(continues == (p.ExitCode == 0), $"{gitRef}: exit {p.ExitCode}, {output}");
    }
    [Fact]
    public void It_is_dispatched_by_hand_only_and_no_input_reaches_a_script()
    {
        var on = (YamlMappingNode)Workflow()["on"];
        Assert.Equal(["workflow_dispatch"], on.Children.Keys.Select(k => k.ToString()));
        Assert.Equal(["ref"], ((YamlMappingNode)((YamlMappingNode)on["workflow_dispatch"])["inputs"]).Children.Keys.Select(k => k.ToString()));
        foreach (var run in Steps.Select(Run))
            Assert.All(Regex.Matches(run, @"\$\{\{\s*([^}]+?)\s*\}\}").Select(m => m.Groups[1].Value), used => Assert.Contains(used, new[] { "matrix.arch", "github.repository" }));
        // The candidate's ref goes to checkout alone, which treats it as a ref, never to a shell.
        Assert.Single(Regex.Matches(Text, @"\binputs\."));
        var candidate = Assert.Single(Steps, s => s.Children.TryGetValue("with", out var with) && ((YamlMappingNode)with).Children.ContainsKey("ref"));
        Assert.Equal(("${{ inputs.ref }}", "candidate"), (((YamlMappingNode)candidate["with"])["ref"].ToString(), ((YamlMappingNode)candidate["with"])["path"].ToString()));
        Assert.EndsWith(" -Candidate candidate", Run(Stage("pack")), StringComparison.Ordinal);
    }

    [Fact]
    public void It_can_only_read_the_repository_and_holds_no_secret_environment_or_cache()
    {
        Assert.Empty(((YamlMappingNode)Workflow()["permissions"]).Children);
        Assert.Equal(["contents: read"], ((YamlMappingNode)Job["permissions"]).Children.Select(p => $"{p.Key}: {p.Value}"));
        Assert.DoesNotMatch(@"secrets\.|environment:|id-token|actions/cache|:\s*write\b", Regex.Replace(Text, @"(?m)^\s*#.*$", ""));
        var uses = Steps.Where(s => s.Children.ContainsKey("uses")).Select(s => s["uses"].ToString()).ToArray();
        Assert.All(uses, action => Assert.Matches(@"\Aactions/(checkout|setup-dotnet|upload-artifact)@[0-9a-f]{40}\z", action));
        var checkouts = Steps.Where(s => s.Children.TryGetValue("uses", out var action) && action.ToString().StartsWith("actions/checkout@", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, checkouts.Length);
        Assert.All(checkouts, checkout => Assert.Equal("false", ((YamlMappingNode)checkout["with"])["persist-credentials"].ToString()));
        var sdk = Assert.Single(Steps, s => s.Children.TryGetValue("uses", out var action) && action.ToString().StartsWith("actions/setup-dotnet@", StringComparison.Ordinal));
        Assert.Equal(["dotnet-version"], ((YamlMappingNode)sdk["with"]).Children.Keys.Select(k => k.ToString()));
    }

    [Fact]
    public void Only_the_download_holds_a_token_and_the_harness_clears_the_jobs_tokens_before_candidate_or_product_code()
    {
        var steps = Steps;
        var holders = steps.Where(s => s.Children.ContainsKey("env")).ToArray();
        Assert.Same(Stage("download"), Assert.Single(holders));
        Assert.Equal(["GH_TOKEN: ${{ github.token }}"], ((YamlMappingNode)holders[0]["env"]).Children.Select(e => $"{e.Key}: {e.Value}"));
        Assert.True(Array.IndexOf(steps, Stage("download")) < Array.IndexOf(steps, Stage("pack")));
        Assert.True(Array.IndexOf(steps, Stage("pack")) < Array.IndexOf(steps, Stage("run")));

        var cleared = Harness.IndexOf("foreach ($n in 'GH_TOKEN', 'GITHUB_TOKEN', 'ACTIONS_RUNTIME_TOKEN', 'ACTIONS_ID_TOKEN_REQUEST_TOKEN', 'ACTIONS_ID_TOKEN_REQUEST_URL') {\n    [Environment]::SetEnvironmentVariable($n, $null)",
            StringComparison.Ordinal);
        Assert.True(cleared > 0, "the harness no longer clears the job's tokens");
        // Everything that needs the token is before the clearing, and returns before it.
        Assert.All(Regex.Matches(Harness, @"(?m)^[^#\n]*\bgh (release|api)\b").Select(m => m.Index), at => Assert.True(at < cleared));
        Assert.InRange(Harness.IndexOf("if ($Stage -eq 'download') {", StringComparison.Ordinal), 0, cleared);
        // Everything that builds the candidate or starts the product is after it.
        foreach (var later in new[] { "build/pack-app.ps1') -Version", "build/app-channels.ps1')", "& vpk pack", "'published-Setup.exe') -ArgumentList", "'current/AgentBridge.exe')", "'sign-in'", "'update-lab-probe'" })
            Assert.All(Regex.Matches(Harness, Regex.Escape(later)).Select(m => m.Index).DefaultIfEmpty(-1), at => Assert.True(at > cleared, later));
    }

    [Fact]
    public void Both_architectures_run_on_hosted_runners_each_on_its_own_and_only_the_verdict_and_readings_are_uploaded()
    {
        var strategy = (YamlMappingNode)Job["strategy"];
        Assert.Equal("false", strategy["fail-fast"].ToString());
        Assert.Equal(["x64 windows-latest", "arm64 windows-11-arm"], ((YamlSequenceNode)((YamlMappingNode)strategy["matrix"])["include"]).Children.Cast<YamlMappingNode>()
            .Select(leg => $"{leg["arch"]} {leg["runner"]}"));
        Assert.Equal("${{ matrix.runner }}", Job["runs-on"].ToString());
        Assert.InRange(int.Parse(Job["timeout-minutes"].ToString(), System.Globalization.CultureInfo.InvariantCulture), 60, 180);
        Assert.All(Steps.Where(s => s.Children.ContainsKey("run")), step => Assert.Equal("pwsh", step["shell"].ToString()));
        var upload = Assert.Single(Steps, s => s.Children.TryGetValue("uses", out var action) && action.ToString().StartsWith("actions/upload-artifact@", StringComparison.Ordinal));
        Assert.Same(Steps[^1], upload);
        Assert.Equal("always()", upload["if"].ToString());
        Assert.Equal(["result.json", "run.json", "samples.jsonl"], ((YamlMappingNode)upload["with"])["path"].ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(path => { Assert.StartsWith("${{ runner.temp }}/update-lab/", path, StringComparison.Ordinal); return path[30..]; }));
    }
}
