using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class ProbeResultCommandTests : IDisposable
{
    readonly string file = Path.GetTempFileName();
    readonly List<string[]> calls = [];
    readonly List<string> bodies = [];
    readonly StringWriter output = new() { NewLine = "\n" };
    const string Title = "Ops probe: production relay checks failing";
    const string Open = """[{"number":7,"title":"Ops probe: production relay checks failing"}]""";
    static string Probe(string status, string check = "healthz", string? host = "relay.example") =>
        JsonSerializer.Serialize(new { at = "2026-12-01 19:22 PT", results = new[] {
            new { Host = host, Target = "fallback", Check = check, Status = status, Detail = "a|b" } } });

    int Run(string? json, string issues = "[]", bool dry = false, int failOn = 0)
    {
        if (json is null) File.Delete(file); else File.WriteAllText(file, json);
        return ProbeResultCommand.Run(["--result-file", file, "--repository", "o/r", "--run-url", "https://example/run", .. dry ? new[] { "--dry-run" } : []],
            output, args =>
            {
                calls.Add(args.ToArray());
                if (args.Contains("--body-file")) bodies.Add(File.ReadAllText(args[^1]));
                return calls.Count == failOn ? (9, "", "failed") :
                    (0, calls.Count == 1 ? issues : args[1] == "create" ? "https://github.com/o/r/issues/8\n" : "ignored\n", "");
            });
    }

    [Theory]
    [InlineData(false, "FAIL", "healthz", "relay.example")]
    [InlineData(true, "warn", "TLS Certificate", null)]
    public void Opens_or_updates_exact_issue_and_preserves_body_bytes(bool existing, string status, string check, string? host)
    {
        var issues = existing ? """[{"number":6,"title":"Ops probe: production relay checks failing extra"},{"number":7,"title":"OPS PROBE: PRODUCTION RELAY CHECKS FAILING"},{"number":9,"title":"Ops probe: production relay checks failing"}]""" : """[{"number":6,"title":"Ops probe: production relay checks failing extra"}]""";
        Assert.Equal(0, Run(Probe(status, check, host), issues));
        Assert.Equal(new[] { "issue", "list", "-R", "o/r", "--state", "open", "--label", "area:ops", "--search", $"in:title \"{Title}\"", "--json", "number,title" }, calls[0]);
        var effect = calls[1];
        Assert.Equal(existing ? new[] { "issue", "comment", "7", "-R", "o/r", "--body-file", effect[^1] } :
            new[] { "issue", "create", "-R", "o/r", "--title", Title, "--label", "area:ops", "--body-file", effect[^1] }, effect);
        var target = host ?? "fallback";
        Assert.Equal($"Production probe at 2026-12-01 19:22 PT ([run](https://example/run)):\n\n| Target | Check | Status | Detail |\n|---|---|---|---|\n| {target} | {check} | {status} | a\\|b |\n\nWhat to do: [ops/runbooks](https://github.com/o/r/blob/main/ops/runbooks/README.md). Confirm by hand with `pwsh ops/tools/relay-probe.ps1`. This issue closes itself on the first clean daily run." + Environment.NewLine, Assert.Single(bodies));
        Assert.Equal(existing ? $"commented on #7: {target} {check} {status}\n" :
            $"https://github.com/o/r/issues/8\nopened: {target} {check} {status}\n", output.ToString());
        Assert.False(File.Exists(effect[^1]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dns_warning_never_closes_and_clean_run_closes_with_original_comment(bool dns)
    {
        Assert.Equal(0, Run(Probe(dns ? "WARN" : "PASS", dns ? "dns" : "healthz"), Open));
        Assert.Equal(dns ? new[] { "issue", "comment", "7", "-R", "o/r", "--body",
            "Not closing: the DNS checks couldn't complete at 2026-12-01 19:22 PT ([run](https://example/run)), so a DNS problem can't be confirmed fixed." } :
            new[] { "issue", "close", "7", "-R", "o/r", "--comment", "Clean again at 2026-12-01 19:22 PT ([run](https://example/run))." }, calls[1]);
        Assert.Equal(dns ? "left #7 open: dns not verified\n" : "closed #7\n", output.ToString());
    }

    [Theory]
    [InlineData("PASS", "healthz")]
    [InlineData("WARN", "healthz")]
    [InlineData("WARN", "dns")]
    public void Nonactionable_result_without_issue_is_a_no_op(string status, string check)
    {
        Assert.Equal(0, Run(Probe(status, check)));
        Assert.Single(calls);
        Assert.Equal("clean; no open issue\n", output.ToString());
    }

    [Theory]
    [InlineData("FAIL", "healthz", false, "would open an issue: relay.example healthz FAIL")]
    [InlineData("FAIL", "healthz", true, "would comment on #7: relay.example healthz FAIL")]
    [InlineData("WARN", "dns", true, "would leave #7 open: dns not verified")]
    [InlineData("PASS", "healthz", true, "would close #7")]
    public void Dry_run_only_reads(string status, string check, bool existing, string expected)
    {
        Assert.Equal(0, Run(Probe(status, check), existing ? Open : "[]", dry: true));
        Assert.Single(calls);
        Assert.Equal(expected + "\n", output.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"results":[]}""")]
    [InlineData("""{"at":"now","results":null}""")]
    [InlineData("""{"at":"now","results":[{"Status":"FAIL"}]}""")]
    [InlineData("""{"at":"now","results":[{"Host":"relay","Status":"FAIL","Detail":""}]}""")]
    public void Missing_or_malformed_probe_refuses_before_github(string? json)
    {
        Assert.Equal(1, Run(json));
        Assert.Empty(calls);
        Assert.StartsWith("publish-probe-result:", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "{", "FAIL", "healthz")]
    [InlineData(1, "[]", "FAIL", "healthz")]
    [InlineData(2, "[]", "FAIL", "healthz")]
    [InlineData(2, Open, "FAIL", "healthz")]
    [InlineData(2, Open, "WARN", "dns")]
    [InlineData(2, Open, "PASS", "healthz")]
    public void Bad_issue_response_or_failed_github_call_is_not_retried(int failOn, string issues, string status, string check)
    {
        Assert.Equal(1, Run(Probe(status, check), issues, failOn: failOn));
        Assert.Equal(failOn == 2 ? 2 : 1, calls.Count);
        Assert.DoesNotContain("opened:", output.ToString(), StringComparison.Ordinal);
        if (calls.Count == 2) Assert.False(File.Exists(calls[1][^1]));
    }

    [Fact]
    public void Mixed_results_publish_one_comment_with_all_rows_and_all_actionable_targets()
    {
        var json = """{"at":"now","results":[{"Host":"one","Check":"dns","Status":"WARN","Detail":""},{"Target":"two","Check":"healthz","Status":"FAIL","Detail":""},{"Host":"","Target":"three","Check":"tls certificate","Status":"WARN","Detail":""}]}""";
        Assert.Equal(0, Run(json, Open));
        Assert.Equal(2, calls.Count);
        Assert.Equal("commented on #7: two healthz FAIL, three tls certificate WARN\n", output.ToString());
        Assert.Contains("| one | dns | WARN |  |", Assert.Single(bodies), StringComparison.Ordinal);
    }

    [Fact]
    public void Workflow_builds_once_then_dispatches_with_unchanged_token_and_permissions()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ops-probe.yml"))));
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var job = (YamlMappingNode)((YamlMappingNode)root["jobs"])["probe"];
        var steps = ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>().ToList();
        var publish = steps.Single(s => s.Children.TryGetValue("name", out var n) && n.ToString() == "Open, update or close the ops issue");
        var build = steps.Single(s => s.Children.TryGetValue("run", out var r) && r.ToString() == "dotnet build tools/AgentBridge.Quality -c Release");
        Assert.True(steps.IndexOf(build) < steps.IndexOf(publish));
        Assert.Equal("${{ github.token }}", ((YamlMappingNode)publish["env"])["GH_TOKEN"].ToString());
        Assert.Equal("read", ((YamlMappingNode)job["permissions"])["contents"].ToString());
        Assert.Equal("write", ((YamlMappingNode)job["permissions"])["issues"].ToString());
        Assert.Equal("dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll publish-probe-result --result-file \"$env:RUNNER_TEMP/probe.json\" --repository $env:REPOSITORY --run-url $env:RUN_URL", publish["run"].ToString());
    }

    public void Dispose() { File.Delete(file); output.Dispose(); }
}
