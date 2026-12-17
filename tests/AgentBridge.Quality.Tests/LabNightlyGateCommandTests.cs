using System.Diagnostics;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class LabNightlyGateCommandTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("ab-nightly-").FullName;
    static readonly string[] Holds = ["contract-approval", "owner-authorization", "bootstrap", "s0-snapshot",
        "arm64-feasibility", "run-registration", "expiry-sweeper", "cost-alerts", "owner-device-flow", "v1-scenario"];

    (int Exit, string Text) Run(params (string Name, string? Value)[] changes)
    {
        var options = new Dictionary<string, string>
        {
            ["root"] = root,
            ["relay"] = "staging",
            ["event-name"] = "schedule",
            ["ref"] = "refs/heads/main",
            ["repository"] = "danswett/agent-bridge",
            ["github-run-id"] = "41973345451",
            ["run-attempt"] = "1"
        };
        foreach (var (name, value) in changes)
            if (value is null) options.Remove(name); else options[name] = value;
        using var output = new StringWriter();
        var exit = Program.Run(["lab-nightly-gate", .. options.SelectMany(p => new[] { "--" + p.Key, p.Value })], output);
        return (exit, output.ToString());
    }

    void Dependencies()
    {
        var lab = Path.Combine(root, "quality", "lab");
        Directory.CreateDirectory(lab);
        foreach (var name in new[] { "provision.ps1", "run.ps1" })
            File.WriteAllText(Path.Combine(lab, name), "throw 'synthetic dependency must never execute'");
    }

    [Theory]
    [InlineData("schedule", "staging", "1", "")]
    [InlineData("workflow_dispatch", "staging", "9999999999999999", "v0.1.600")]
    [InlineData("schedule", "ppe", "41973345451", "v12.34.56")]
    public void Complete_inputs_and_dependency_presence_never_clear_the_source_owned_holds(string trigger, string relay, string id, string cut)
    {
        Dependencies();
        var result = Run(("event-name", trigger), ("relay", relay), ("github-run-id", id), ("cut", cut));
        Assert.Equal(1, result.Exit);
        Assert.StartsWith("The lab nightly is refused before any sign-in, cut or Azure call:", result.Text);
        foreach (var hold in Holds) Assert.Contains("- " + hold + " (", result.Text);
        Assert.Equal(relay == "ppe" ? 11 : 10, result.Text.Split('\n').Count(l => l.StartsWith("- ", StringComparison.Ordinal)));
        Assert.Equal(relay == "ppe", result.Text.Contains("- ppe-relay (", StringComparison.Ordinal));
        Assert.DoesNotContain("is missing", result.Text);
    }

    [Theory]
    [InlineData("repository", "Danswett/agent-bridge", "runs only in danswett/agent-bridge")]
    [InlineData("repository", "other/repo", "runs only in danswett/agent-bridge")]
    [InlineData("ref", "refs/heads/Main", "runs only from refs/heads/main")]
    [InlineData("ref", "refs/pull/1/merge", "runs only from refs/heads/main")]
    [InlineData("event-name", "push", "runs only by its schedule or a dispatch")]
    [InlineData("event-name", "Schedule", "runs only by its schedule or a dispatch")]
    [InlineData("github-run-id", "0", "the GitHub run id must be a number")]
    [InlineData("github-run-id", "01", "the GitHub run id must be a number")]
    [InlineData("github-run-id", "-1", "the GitHub run id must be a number")]
    [InlineData("github-run-id", "1,2", "the GitHub run id must be a number")]
    [InlineData("github-run-id", "10000000000000000", "the GitHub run id must be a number")]
    [InlineData("github-run-id", "1\n", "the GitHub run id must be a number")]
    [InlineData("github-run-id", "١", "the GitHub run id must be a number")]
    [InlineData("run-attempt", "2", "re-runs are refused")]
    [InlineData("run-attempt", "01", "re-runs are refused")]
    [InlineData("run-attempt", "1\n", "re-runs are refused")]
    [InlineData("relay", "production", "the relay must be staging or ppe")]
    [InlineData("relay", "PPE", "the relay must be staging or ppe")]
    [InlineData("relay", "", "the relay must be staging or ppe")]
    [InlineData("cut", "v1.2.3-beta", "the cut must be empty")]
    [InlineData("cut", "V1.2.3", "the cut must be empty")]
    [InlineData("cut", "v1.2", "the cut must be empty")]
    [InlineData("cut", "v1.2.3;x", "the cut must be empty")]
    [InlineData("cut", "v1.2.3\n", "the cut must be empty")]
    public void Invalid_context_is_refused_with_its_reason_without_echoing_supplied_values(string name, string value, string reason)
    {
        var result = Run((name, value));
        Assert.Equal(1, result.Exit);
        Assert.Contains(reason, result.Text);
        Assert.Contains("- contract-approval (", result.Text);
        var secret = Run((name, "synthetic-secret-do-not-echo"));
        Assert.Equal(1, secret.Exit);
        Assert.DoesNotContain("synthetic-secret-do-not-echo", secret.Text);
    }

    [Fact]
    public void Missing_or_directory_dependencies_are_observations_and_all_refusals_are_aggregated()
    {
        Directory.CreateDirectory(Path.Combine(root, "quality", "lab", "provision.ps1"));
        var result = Run(("repository", "other"), ("ref", "other"), ("relay", "ppe"));
        Assert.Equal(1, result.Exit);
        Assert.Contains("quality/lab/provision.ps1 is missing: the sole nonexecuting provisioning draft, #849", result.Text);
        Assert.Contains("quality/lab/run.ps1 is missing: the shared nonexecuting runner interface, #1115, part of #736", result.Text);
        Assert.Contains("runs only in", result.Text);
        Assert.Contains("runs only from", result.Text);
        Assert.Contains("- ppe-relay (", result.Text);
        Assert.Equal(15, result.Text.Split('\n').Count(l => l.StartsWith("- ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("relay")]
    [InlineData("event-name")]
    [InlineData("ref")]
    [InlineData("repository")]
    [InlineData("github-run-id")]
    [InlineData("run-attempt")]
    public void Every_required_argument_is_explicit(string name)
    {
        var result = Run((name, null));
        Assert.Equal(2, result.Exit);
        Assert.Contains("--" + name, result.Text);
    }

    [Theory]
    [InlineData("--apply", "true")]
    [InlineData("--force", "true")]
    [InlineData("--prerequisites", "true")]
    [InlineData("--snapshot", "synthetic-secret")]
    [InlineData("--root", "first", "--root", "second")]
    [InlineData("--relay")]
    [InlineData("--root", "--help")]
    [InlineData("synthetic-secret")]
    public void Unknown_duplicate_and_valueless_arguments_cannot_override_the_guard(params string[] args)
    {
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["lab-nightly-gate", .. args], output));
        Assert.Contains("lab-nightly-gate:", output.ToString());
        Assert.DoesNotContain("synthetic-secret", output.ToString());
    }

    [Theory]
    [InlineData("force")]
    [InlineData("prerequisites")]
    [InlineData("snapshot")]
    public void Complete_inputs_do_not_admit_additional_override_options(string name)
    {
        var result = Run((name, "synthetic-secret"));
        Assert.Equal(2, result.Exit);
        Assert.DoesNotContain("synthetic-secret", result.Text);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("relay")]
    [InlineData("cut")]
    public void Complete_inputs_do_not_merge_or_replace_duplicate_values(string name)
    {
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["lab-nightly-gate", "--root", root, "--relay", "staging",
            "--event-name", "schedule", "--ref", "refs/heads/main", "--repository", "danswett/agent-bridge",
            "--github-run-id", "1", "--run-attempt", "1", "--cut", "", "--" + name, "synthetic-secret"], output));
        Assert.Contains("only once", output.ToString());
        Assert.DoesNotContain("synthetic-secret", output.ToString());
    }

    [Fact]
    public void Root_must_be_a_supplied_existing_directory_and_help_needs_no_catalog()
    {
        var file = Path.Combine(root, "root-file");
        File.WriteAllText(file, "not a directory");
        foreach (var path in new[] { "", Path.Combine(root, "missing"), "\0", file })
        {
            var result = Run(("root", path));
            Assert.Equal(2, result.Exit);
            Assert.Contains("--root", result.Text);
        }
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["lab-nightly-gate", "--help"], output));
        Assert.Contains("--root DIR", output.ToString());
        Assert.Contains("HELD", output.ToString());
        output.GetStringBuilder().Clear();
        Assert.Equal(0, Program.Run(["--help"], output));
        Assert.Contains("lab-nightly-gate", output.ToString());
    }

    [Fact]
    public void Environment_values_cannot_clear_the_source_or_ppe_holds()
    {
        const string name = "LAB_NIGHTLY_PREREQUISITES_MET";
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, "true");
            Dependencies();
            var result = Run(("relay", "ppe"));
            Assert.Equal(1, result.Exit);
            foreach (var hold in Holds.Append("ppe-relay")) Assert.Contains("- " + hold + " (", result.Text);
        }
        finally { Environment.SetEnvironmentVariable(name, previous); }
    }

    [Theory]
    [InlineData("schedule", "staging", "")]
    [InlineData("workflow_dispatch", "staging", "v0.1.600")]
    [InlineData("workflow_dispatch", "ppe", "")]
    [Trait("Category", "Process")]
    public async Task The_workflow_propagates_native_refusal_without_publishing_clearance_or_a_run_id(string trigger, string relay, string cut)
    {
        var repo = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(repo, ".github", "workflows", "lab-nightly.yml"))));
        var document = (YamlMappingNode)yaml.Documents[0].RootNode;
        var jobs = (YamlMappingNode)document.Children[new YamlScalarNode("jobs")];
        var gate = (YamlMappingNode)jobs.Children[new YamlScalarNode("gate")];
        var steps = (YamlSequenceNode)gate.Children[new YamlScalarNode("steps")];
        var step = Assert.Single(steps.Children.OfType<YamlMappingNode>(), s =>
            s.Children.TryGetValue(new YamlScalarNode("id"), out var id) && ((YamlScalarNode)id).Value == "gate");
        var body = ((YamlScalarNode)step.Children[new YamlScalarNode("run")]).Value!;
        // Use this test build's binary; the workflow's Release build is a separate step.
        body = body.Replace("tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll",
            "'" + typeof(Program).Assembly.Location.Replace("'", "''") + "'", StringComparison.Ordinal);
        var outputFile = Path.Combine(root, "github-output");
        var start = new ProcessStartInfo("pwsh")
        {
            WorkingDirectory = repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", body })
            start.ArgumentList.Add(argument);
        foreach (var (name, value) in new Dictionary<string, string>
        {
            ["RELAY"] = relay,
            ["CUT"] = cut,
            ["EVENT"] = trigger,
            ["REF"] = "refs/heads/main",
            ["REPO"] = "danswett/agent-bridge",
            ["GH_RUN_ID"] = "41973345451",
            ["GH_RUN_ATTEMPT"] = "1",
            ["GITHUB_OUTPUT"] = outputFile
        })
            start.Environment[name] = value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.Equal(1, process.ExitCode);
        var text = await stdout;
        Assert.Contains("The lab nightly is refused before any sign-in, cut or Azure call:", text);
        foreach (var hold in Holds) Assert.Contains("- " + hold + " (", text);
        Assert.Empty(await stderr);
        Assert.False(File.Exists(outputFile), "The held gate must leave both workflow outputs unset.");
    }

    [Fact]
    public void The_gate_restores_the_hosted_product_cache_into_the_builds_package_directory()
    {
        var repo = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        YamlMappingNode[] Steps(string workflow, string job)
        {
            var yaml = new YamlStream();
            yaml.Load(new StringReader(File.ReadAllText(Path.Combine(repo, ".github", "workflows", workflow))));
            return ((YamlSequenceNode)yaml.Documents[0].RootNode["jobs"][job]["steps"])
                .Children.Cast<YamlMappingNode>().ToArray();
        }
        var product = Steps("ci.yml", "product");
        var source = Assert.Single(product, s => s.Children.TryGetValue("id", out var id) && id.ToString() == "nuget");
        var save = Assert.Single(product, s => s.Children.TryGetValue("uses", out var uses) &&
            uses.ToString().StartsWith("actions/cache/save@", StringComparison.Ordinal));
        var gate = Steps("lab-nightly.yml", "gate");
        var restore = Assert.Single(gate, s => s.Children.TryGetValue("uses", out var uses) &&
            uses.ToString().StartsWith("actions/cache/restore@", StringComparison.Ordinal));
        var build = Assert.Single(gate, s => s.Children.TryGetValue("name", out var name) && name.ToString() == "Build the native gate");
        var hostedKey = source["with"]["key"].ToString()
            .Replace("${{ github.job }}", "product", StringComparison.Ordinal)
            .Replace("${{ runner.environment == 'self-hosted' && 'ab-ci-' || '' }}", "", StringComparison.Ordinal);
        Assert.Equal(hostedKey, restore["with"]["key"].ToString());
        Assert.Equal("${{ steps.nuget.outputs.cache-primary-key }}", save["with"]["key"].ToString());
        Assert.Equal(save["with"]["path"].ToString(), restore["with"]["path"].ToString());
        Assert.Equal(restore["with"]["path"].ToString(), build["env"]["NUGET_PACKAGES"].ToString());
        Assert.False(((YamlMappingNode)restore["with"]).Children.ContainsKey("restore-keys"));
        Assert.DoesNotContain(gate, s => s.Children.TryGetValue("uses", out var uses) &&
            uses.ToString().StartsWith("actions/cache/save@", StringComparison.Ordinal));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
