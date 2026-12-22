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

    static YamlMappingNode Named(string job) => (YamlMappingNode)Assert.Single(((YamlMappingNode)Workflow()["jobs"]).Children, j => j.Key.ToString() == job).Value;
    static YamlMappingNode Job => Named("lab");
    const string Go = "steps.decide.outputs.go == 'true'";
    static readonly YamlMappingNode[] Steps = ((YamlSequenceNode)Job["steps"]).Children.Cast<YamlMappingNode>().ToArray();
    static string Run(YamlMappingNode step) => step.Children.TryGetValue("run", out var run) ? run.ToString() : "";
    static YamlMappingNode Stage(string stage) => Assert.Single(Steps, s => Run(s).Contains($"update-lab.ps1 -Stage {stage} ", StringComparison.Ordinal));

    const string Main = "refs/heads/main";

    // GitHub's == on strings: no case, and a variable that is not set is the empty string.
    static bool Holds(Expr expression, string? variable, string gitRef) => expression switch
    {
        Expr.Or or => or.Arms.Any(arm => Holds(arm, variable, gitRef)),
        Expr.And and => and.Arms.All(arm => Holds(arm, variable, gitRef)),
        // The retry also runs after a first attempt whose job failed; a cancelled run is not judged here.
        Expr.Not { Operand: Expr.Call { Name: "cancelled", Args.Length: 0 } } => true,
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
    public void Neither_job_does_anything_unless_the_repository_variable_says_record_or_gate(string? variable, bool runs)
    {
        Assert.Equal(["lab", "retry"], ((YamlMappingNode)Workflow()["jobs"]).Children.Keys.Select(k => k.ToString()));
        Assert.Equal(runs, Holds(Expr.Parse(Job["if"].ToString()), variable, Main));
        Assert.Equal("${{ !cancelled() && github.ref == 'refs/heads/main' && (vars.AB_UPDATE_LAB == 'record' || vars.AB_UPDATE_LAB == 'gate') }}", Named("retry")["if"].ToString());
        Assert.Equal(runs, Holds(Expr.Parse(Named("retry")["if"].ToString()[3..^2]), variable, Main));
        Assert.All(new[] { Job, Named("retry") }, job => Assert.Equal("${{ vars.AB_UPDATE_LAB }}", ((YamlMappingNode)job["env"])["LAB_MODE"].ToString()));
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
        Assert.Equal(runs, Holds(Expr.Parse(Named("retry")["if"].ToString()[3..^2]), variable, gitRef));
    }

    // The job's if: compares without case, so a branch named Main would pass it. Its first step stops the job
    // unless the ref is main exactly, before anything is built, run or judged.
    [Theory]
    [Trait("Category", "Process")]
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
    public void An_invalid_run_is_run_once_more_on_a_fresh_runner_with_the_same_steps_and_only_then()
    {
        var jobs = (YamlMappingNode)Workflow()["jobs"];
        var (lab, retry) = ((YamlMappingNode)jobs["lab"], (YamlMappingNode)jobs["retry"]);
        Assert.Equal("lab", retry["needs"].ToString());
        Assert.Equal(("1", "2"), (((YamlMappingNode)lab["env"])["LAB_ATTEMPT"].ToString(), ((YamlMappingNode)retry["env"])["LAB_ATTEMPT"].ToString()));
        // The same steps, runner, limits and rights: an alias of the first attempt's, not a copy that can drift.
        foreach (var same in new[] { "steps", "strategy", "permissions" }) Assert.Same(lab[same], retry[same]);
        foreach (var same in new[] { "runs-on", "timeout-minutes" }) Assert.Equal(lab[same].ToString(), retry[same].ToString());
        Assert.Equal(["env", "if", "name", "needs", "permissions", "runs-on", "steps", "strategy", "timeout-minutes"], retry.Children.Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal));

        // Only the main-only stop, the lab's own checkout and the first attempt's verdict come before the decision; everything after waits for it.
        var decide = Array.IndexOf(Steps, Stage("decide"));
        Assert.Equal(3, decide);
        Assert.Equal("decide", Steps[decide]["id"].ToString());
        Assert.EndsWith(" -Attempt $env:LAB_ATTEMPT -First \"$env:RUNNER_TEMP/update-lab-first\"", Run(Steps[decide]), StringComparison.Ordinal);
        Assert.False(Steps[0].Children.ContainsKey("if") || Steps[1].Children.ContainsKey("if") || Steps[decide].Children.ContainsKey("if"));
        Assert.All(Steps[(decide + 1)..^1], step => Assert.Equal(Go, step["if"].ToString()));
        Assert.Contains(" -Attempt $env:LAB_ATTEMPT ", Run(Stage("run")), StringComparison.Ordinal);

        // The retry reads the first attempt's own artifact, and its absence is not an error: that attempt judged nothing.
        var first = Steps[2];
        Assert.Matches(@"\Aactions/download-artifact@[0-9a-f]{40}\z", first["uses"].ToString());
        Assert.Equal(("env.LAB_ATTEMPT == '2'", "true"), (first["if"].ToString(), first["continue-on-error"].ToString()));
        Assert.Equal(["name: update-lab-${{ matrix.arch }}-${{ matrix.case }}-attempt1", "path: ${{ runner.temp }}/update-lab-first"], ((YamlMappingNode)first["with"]).Children.Select(p => $"{p.Key}: {p.Value}"));
        // What the harness does with it: go on the first attempt, and on the second unless the first said pass or fail.
        Assert.Contains("$go = $Attempt -eq 1 -or $verdict -cnotin 'pass', 'fail'\n", Harness, StringComparison.Ordinal);
        Assert.Contains("--attempt $Attempt ", Harness, StringComparison.Ordinal);
    }

    [Fact]
    public void The_harness_runs_exactly_the_judges_cases_from_the_judges_own_plan()
    {
        var cases = string.Join(", ", UpdateLabCases.All.Select(c => $"'{c.Name}'"));
        Assert.Contains($"    [ValidateSet({cases})][string]$Case = 'main',\n", Harness, StringComparison.Ordinal);
        Assert.Contains("$state.Plan = dotnet $quality update-lab-plan --case $Case | ConvertFrom-Json -AsHashtable\n", Harness, StringComparison.Ordinal);
        Assert.Contains("foreach ($offer in $state.Plan.offers) {\n", Harness, StringComparison.Ordinal);
        Assert.Contains(" --attempt $Attempt --case $Case --out (Join-Path $Out 'result.json') @summary\n", Harness, StringComparison.Ordinal);
        // Every staging step a case names is one the harness has, and it has no other.
        var staged = Regex.Matches(Harness, @"(?m)^        (?:'([a-z-]+)'|\{ \$_ -in '([a-z-]+)', '([a-z-]+)' \}) \{").SelectMany(m => m.Groups.Values.Skip(1)).Where(g => g.Success).Select(g => g.Value);
        Assert.Equal(UpdateLabCases.All.SelectMany(c => c.Offers).SelectMany(o => o.Before ?? []).Distinct().Order(StringComparer.Ordinal), staged.Order(StringComparer.Ordinal));
        // What the plan says of an offer is what the harness does: no reading of a closed app, no waiting for what must not arrive.
        Assert.Contains("$update.appAfter = if ($offer.app) { Read-LabVersion 'AgentBridge' $offered $before } else { '' }\n", Harness, StringComparison.Ordinal);
        Assert.Contains("if ($offer.expect -eq 'stay') {\n", Harness, StringComparison.Ordinal);
        Assert.Contains("from = $before;", Harness, StringComparison.Ordinal);
    }

    [Fact]
    public void It_is_dispatched_by_hand_only_and_no_input_reaches_a_script()
    {
        var on = (YamlMappingNode)Workflow()["on"];
        Assert.Equal(["workflow_dispatch"], on.Children.Keys.Select(k => k.ToString()));
        Assert.Equal(["ref", "case"], ((YamlMappingNode)((YamlMappingNode)on["workflow_dispatch"])["inputs"]).Children.Keys.Select(k => k.ToString()));
        foreach (var run in Steps.Select(Run))
            Assert.All(Regex.Matches(run, @"\$\{\{\s*([^}]+?)\s*\}\}").Select(m => m.Groups[1].Value), used => Assert.Contains(used, new[] { "matrix.arch", "github.repository" }));
        // The candidate's ref goes to checkout alone, which treats it as a ref, never to a shell; the case only picks the matrix.
        Assert.Equal(["inputs.case", "inputs.case", "inputs.ref"], Regex.Matches(Text, @"\binputs\.\w+").Select(m => m.Value));
        var candidate = Assert.Single(Steps, s => s.Children.TryGetValue("with", out var with) && ((YamlMappingNode)with).Children.ContainsKey("ref"));
        Assert.Equal(("${{ inputs.ref }}", "candidate"), (((YamlMappingNode)candidate["with"])["ref"].ToString(), ((YamlMappingNode)candidate["with"])["path"].ToString()));
        Assert.EndsWith(" -Candidate candidate -Case $env:LAB_CASE", Run(Stage("pack")), StringComparison.Ordinal);
    }

    [Fact]
    public void The_case_input_is_a_choice_of_the_judges_cases_and_reaches_the_harness_only_as_a_checked_variable()
    {
        var cases = UpdateLabCases.All.Select(c => c.Name).ToArray();
        var input = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)((YamlMappingNode)Workflow()["on"])["workflow_dispatch"])["inputs"])["case"];
        Assert.Equal(("choice", "main"), (input["type"].ToString(), input["default"].ToString()));
        Assert.Equal(["main", "all", .. cases.Skip(1)], ((YamlSequenceNode)input["options"]).Children.Select(o => o.ToString()));
        // One leg for the case asked for, or one for every case the judge has: the list is the judge's, in its order.
        var all = "[" + string.Join(",", cases.Select(c => $"\"{c}\"")) + "]";
        var matrix = (YamlMappingNode)((YamlMappingNode)Job["strategy"])["matrix"];
        Assert.Equal("${{ fromJSON(inputs.case == 'all' && '" + all + "' || format('[\"{0}\"]', inputs.case)) }}", matrix["case"].ToString());
        // Neither job hands the case to a script as text of the workflow: only as a variable the harness's ValidateSet checks.
        Assert.All(new[] { Job, Named("retry") }, job => Assert.Equal("${{ matrix.case }}", ((YamlMappingNode)job["env"])["LAB_CASE"].ToString()));
        Assert.All(Steps.Select(Run), run => Assert.DoesNotContain("matrix.case", run, StringComparison.Ordinal));
        Assert.Contains(" -Case $env:LAB_CASE ", Run(Stage("run")), StringComparison.Ordinal);
        Assert.All(new[] { "decide", "download" }, stage => Assert.DoesNotContain("-Case", Run(Stage(stage)), StringComparison.Ordinal));
        Assert.Contains("[ValidateSet(" + string.Join(", ", cases.Select(c => $"'{c}'")) + ")][string]$Case = 'main',", Harness, StringComparison.Ordinal);
        // Each case's verdict is its own artifact, and the retry reads the one of its own architecture and case.
        Assert.Equal("update-lab-${{ matrix.arch }}-${{ matrix.case }}-attempt1", ((YamlMappingNode)Steps[2]["with"])["name"].ToString());
        Assert.Equal("update-lab-${{ matrix.arch }}-${{ matrix.case }}-attempt${{ env.LAB_ATTEMPT }}", ((YamlMappingNode)Steps[^1]["with"])["name"].ToString());
    }

    [Fact]
    public void It_can_only_read_the_repository_and_holds_no_secret_environment_or_cache()
    {
        Assert.Empty(((YamlMappingNode)Workflow()["permissions"]).Children);
        Assert.Equal(["contents: read"], ((YamlMappingNode)Job["permissions"]).Children.Select(p => $"{p.Key}: {p.Value}"));
        Assert.DoesNotMatch(@"secrets\.|environment:|id-token|actions/cache|:\s*write\b", Regex.Replace(Text, @"(?m)^\s*#.*$", ""));
        var uses = Steps.Where(s => s.Children.ContainsKey("uses")).Select(s => s["uses"].ToString()).ToArray();
        Assert.All(uses, action => Assert.Matches(@"\Aactions/(checkout|setup-dotnet|upload-artifact|download-artifact)@[0-9a-f]{40}\z", action));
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
        foreach (var later in new[] { "build/pack-app.ps1') -Version", "build/app-channels.ps1')", "& vpk pack", "'published-Setup.exe') -ArgumentList", "'current/AgentBridge.exe')", "'sign-in'", "'update-lab-probe'",
            "dotnet $quality update-lab-plan", "function Invoke-LabStaging", "Copy-Item", "Stop-Process", "CloseMainWindow" })
            Assert.All(Regex.Matches(Harness, Regex.Escape(later)).Select(m => m.Index).DefaultIfEmpty(-1), at => Assert.True(at > cleared, later));
    }

    [Fact]
    public void Both_architectures_run_on_hosted_runners_each_on_its_own_and_only_the_verdict_and_readings_are_uploaded()
    {
        var strategy = (YamlMappingNode)Job["strategy"];
        Assert.Equal("false", strategy["fail-fast"].ToString());
        Assert.Equal(["x64", "arm64"], ((YamlSequenceNode)((YamlMappingNode)strategy["matrix"])["arch"]).Children.Select(a => a.ToString()));
        Assert.Equal(["arch", "case", "include"], ((YamlMappingNode)strategy["matrix"]).Children.Keys.Select(k => k.ToString()));
        // Each include names an architecture of the matrix, so it only adds that architecture's runner.
        Assert.Equal(["x64 windows-latest", "arm64 windows-11-arm"], ((YamlSequenceNode)((YamlMappingNode)strategy["matrix"])["include"]).Children.Cast<YamlMappingNode>()
            .Select(leg => { Assert.Equal(2, leg.Children.Count); return $"{leg["arch"]} {leg["runner"]}"; }));
        Assert.Equal("${{ matrix.runner }}", Job["runs-on"].ToString());
        Assert.InRange(int.Parse(Job["timeout-minutes"].ToString(), System.Globalization.CultureInfo.InvariantCulture), 60, 180);
        Assert.All(Steps.Where(s => s.Children.ContainsKey("run")), step => Assert.Equal("pwsh", step["shell"].ToString()));
        var upload = Assert.Single(Steps, s => s.Children.TryGetValue("uses", out var action) && action.ToString().StartsWith("actions/upload-artifact@", StringComparison.Ordinal));
        Assert.Same(Steps[^1], upload);
        Assert.Equal($"always() && {Go}", upload["if"].ToString());
        Assert.Equal("update-lab-${{ matrix.arch }}-${{ matrix.case }}-attempt${{ env.LAB_ATTEMPT }}", ((YamlMappingNode)upload["with"])["name"].ToString());
        Assert.Equal(["result.json", "run.json", "samples.jsonl"], ((YamlMappingNode)upload["with"])["path"].ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(path => { Assert.StartsWith("${{ runner.temp }}/update-lab/", path, StringComparison.Ordinal); return path[30..]; }));
    }
    // #8399: the probe is asked whether it is still alive once the last offer has settled, and the lab's own fault there is invalid.
    // #8521: it first waits, bounded, for a complete reading past the settle time after the last arrival.
    [Fact]
    public void The_harness_checks_the_probe_is_alive_at_the_end_as_a_lab_fault()
    {
        var alive = Harness.IndexOf("        Phase after 'probe-alive' {\n", StringComparison.Ordinal);
        var relay = Harness.IndexOf("Phase after 'relay-return'", StringComparison.Ordinal);
        Assert.InRange(alive, relay, Harness.IndexOf("finally {", relay, StringComparison.Ordinal));
        var body = Harness[alive..Harness.IndexOf("        } 'invalid'\n", alive, StringComparison.Ordinal)];
        Assert.Contains("Wait-Lab 30 { $state.Probe.HasExited -or (Test-LabReadingSince $arrived.AddSeconds(30)) }", body, StringComparison.Ordinal);
        Assert.True(body.IndexOf("throw 'lab:probe-exited'", body.IndexOf("Wait-Lab", StringComparison.Ordinal), StringComparison.Ordinal) > 0);
        Assert.Contains("throw 'lab:probe-not-settled'", body, StringComparison.Ordinal);
        Assert.True(Harness.IndexOf("Set-Content $stopProbe 'stop'", StringComparison.Ordinal) > alive);
    }
    // #8521: a healthy relay without the host is the host not coming back (fail); only an unhealthy relay is the lab's fault.
    [Fact]
    public void The_harness_fails_a_host_missing_from_a_healthy_relay()
    {
        Assert.Contains("Phase after 'relay-return' { if (-not (Wait-Lab 60 { (Read-BetaHealth $state.Relay).online -eq 1 })) { throw 'lab:host-not-back-on-relay' } }\n", Harness, StringComparison.Ordinal);
        Assert.Contains("if ($back.outcome -eq 'fail' -and -not (Wait-Lab 10 { (Read-BetaHealth $state.Relay).ok })) { $back.outcome = 'invalid'; $back.detail = 'relay-down'; Save-Run }", Harness, StringComparison.Ordinal);
    }
    // #8399: the three uploaded files are chosen by name; once the verdict is written each is held to a cap, and the verdict's exit code survives.
    [Fact]
    public void The_harness_caps_each_uploaded_file_after_the_verdict_and_keeps_its_exit_code()
    {
        var verdict = Harness.IndexOf("dotnet $quality update-lab-verdict ", StringComparison.Ordinal);
        var tail = Harness[verdict..];
        Assert.StartsWith("dotnet $quality update-lab-verdict --run $runFile --samples $samples --mode $Mode.ToLowerInvariant() --attempt $Attempt --case $Case --out (Join-Path $Out 'result.json') @summary\n$code = $LASTEXITCODE\n", tail, StringComparison.Ordinal);
        Assert.Contains("foreach ($cap in @{ 'result.json' = 2MB; 'run.json' = 2MB; 'samples.jsonl' = 64MB }.GetEnumerator()) {\n"
            + "    $file = Get-Item -LiteralPath (Join-Path $Out $cap.Key) -Force -ErrorAction SilentlyContinue\n"
            + "    if ($file -and ($file.LinkType -or $file.PSIsContainer -or $file.Length -gt $cap.Value)) {\n"
            + "        Remove-Item -LiteralPath $file.FullName -Recurse -Force\n"
            + "        Set-Content -LiteralPath $file.FullName '{\"removed\":\"not a plain file within the lab''s upload cap\"}'\n", tail, StringComparison.Ordinal);
        Assert.EndsWith("}\nexit $code\n", tail, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(Harness, @"^exit ", RegexOptions.Multiline));
        // The caps are the upload's three paths and no others.
        var path = ((YamlMappingNode)Assert.Single(Steps, s => s.Children.TryGetValue("uses", out var a) && a.ToString().StartsWith("actions/upload-artifact@", StringComparison.Ordinal))["with"])["path"].ToString();
        Assert.Equal(["result.json", "run.json", "samples.jsonl"], path.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(p => p[30..]));
    }
}