namespace AgentBridge.Quality.Tests;

public sealed class LabReleaseGateCommandTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("ab-release-gate-").FullName;
    static readonly string[] Holds = ["contract-approval", "nightly-landed", "nightly-cleared", "release-consumer"];
    static readonly string[] Dependencies = [".github/workflows/lab-nightly.yml",
        "tools/AgentBridge.Quality/LabNightlyGateCommand.cs", "tools/AgentBridge.Quality/LabNightlyVerdict.cs",
        "quality/lab/provision.ps1", "quality/lab/run.ps1"];

    string[] Args(params (string Name, string? Value)[] changes)
    {
        var options = new Dictionary<string, string>
        {
            ["root"] = root,
            ["release"] = "v0.1.600",
            ["relay"] = "staging",
            ["event-name"] = "workflow_dispatch",
            ["ref"] = "refs/heads/main",
            ["repository"] = "danswett/agent-bridge",
            ["github-run-id"] = "1",
            ["run-attempt"] = "1"
        };
        foreach (var (name, value) in changes)
            if (value is null) options.Remove(name); else options[name] = value;
        return ["lab-release-gate", .. options.SelectMany(p => new[] { "--" + p.Key, p.Value })];
    }

    static (int Exit, string Text) Run(string[] args)
    {
        using var output = new StringWriter();
        return (Program.Run(args, output), output.ToString());
    }

    string FilePath(string path) => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));

    void PopulateDependencies()
    {
        foreach (var path in Dependencies)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath(path))!);
            File.WriteAllText(FilePath(path), "throw 'synthetic dependencies must never execute'");
        }
    }

    [Theory]
    [InlineData("staging", "1", "v0.1.600")]
    [InlineData("ppe", "9999999999999999", "v12.34.56")]
    public void Valid_inputs_and_present_dependencies_still_report_all_four_source_holds(string relay, string id, string release)
    {
        PopulateDependencies();
        var result = Run(Args(("relay", relay), ("github-run-id", id), ("release", release)));
        Assert.Equal(1, result.Exit);
        Assert.StartsWith("The lab release verification is refused before the nightly is called:", result.Text);
        foreach (var hold in Holds) Assert.Contains("- " + hold + " (", result.Text);
        Assert.Equal(4, result.Text.Split('\n').Count(l => l.StartsWith("- ", StringComparison.Ordinal)));
        Assert.DoesNotContain("is missing", result.Text);
    }

    [Theory]
    [InlineData("repository", "Danswett/agent-bridge", "runs only in")]
    [InlineData("ref", "refs/heads/Main", "runs only from")]
    [InlineData("event-name", "schedule", "runs only by a dispatch")]
    [InlineData("event-name", "WORKFLOW_DISPATCH", "runs only by a dispatch")]
    [InlineData("run-attempt", "2", "re-runs are refused")]
    [InlineData("run-attempt", "01", "re-runs are refused")]
    [InlineData("github-run-id", "0", "positive number")]
    [InlineData("github-run-id", "01", "positive number")]
    [InlineData("github-run-id", "-1", "positive number")]
    [InlineData("github-run-id", "1,2", "positive number")]
    [InlineData("github-run-id", "10000000000000000", "positive number")]
    [InlineData("github-run-id", "1\n", "positive number")]
    [InlineData("github-run-id", "\u0661", "positive number")]
    [InlineData("release", "", "the release must be a release tag")]
    [InlineData("release", "V1.2.3", "the release must be a release tag")]
    [InlineData("release", "v1.2", "the release must be a release tag")]
    [InlineData("release", "v1.2.3-beta", "the release must be a release tag")]
    [InlineData("release", "v1.2.3\n", "the release must be a release tag")]
    [InlineData("relay", "production", "the relay must be staging or ppe")]
    [InlineData("relay", "PPE", "the relay must be staging or ppe")]
    [InlineData("relay", "", "the relay must be staging or ppe")]
    public void Invalid_values_have_explicit_redacted_refusals(string name, string value, string reason)
    {
        var result = Run(Args((name, value)));
        Assert.Equal(1, result.Exit);
        Assert.Contains(reason, result.Text);
        foreach (var hold in Holds) Assert.Contains("- " + hold + " (", result.Text);
        var secret = Run(Args((name, "synthetic-secret-do-not-echo")));
        Assert.Equal(1, secret.Exit);
        Assert.DoesNotContain("synthetic-secret-do-not-echo", secret.Text);
    }

    [Theory]
    [InlineData(".github/workflows/lab-nightly.yml")]
    [InlineData("tools/AgentBridge.Quality/LabNightlyGateCommand.cs")]
    [InlineData("tools/AgentBridge.Quality/LabNightlyVerdict.cs")]
    [InlineData("quality/lab/provision.ps1")]
    [InlineData("quality/lab/run.ps1")]
    public void Each_missing_or_directory_dependency_is_refused_without_execution(string dependency)
    {
        PopulateDependencies();
        File.Delete(FilePath(dependency));
        Directory.CreateDirectory(FilePath(dependency));
        var result = Run(Args(("repository", "other")));
        Assert.Equal(1, result.Exit);
        Assert.Contains(dependency + " is missing:", result.Text);
        Assert.Contains("runs only in", result.Text);
        Assert.Equal(6, result.Text.Split('\n').Count(l => l.StartsWith("- ", StringComparison.Ordinal)));
    }

    [Fact]
    public void An_empty_tree_reports_every_missing_dependency_and_source_hold()
    {
        var result = Run(Args());
        Assert.Equal(1, result.Exit);
        foreach (var dependency in Dependencies) Assert.Contains(dependency + " is missing:", result.Text);
        Assert.Equal(9, result.Text.Split('\n').Count(l => l.StartsWith("- ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Environment_values_cannot_clear_source_owned_prerequisites()
    {
        const string name = "LAB_RELEASE_PREREQUISITES_MET";
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, "true");
            PopulateDependencies();
            var result = Run(Args());
            Assert.Equal(1, result.Exit);
            foreach (var hold in Holds) Assert.Contains("- " + hold + " (", result.Text);
        }
        finally { Environment.SetEnvironmentVariable(name, previous); }
    }

    [Theory]
    [InlineData("root")]
    [InlineData("release")]
    [InlineData("relay")]
    [InlineData("event-name")]
    [InlineData("ref")]
    [InlineData("repository")]
    [InlineData("github-run-id")]
    [InlineData("run-attempt")]
    public void Every_required_argument_is_explicit_and_cannot_be_duplicated(string name)
    {
        var missing = Run(Args((name, null)));
        Assert.Equal(2, missing.Exit);
        Assert.Contains("--" + name, missing.Text);
        var duplicate = Run([.. Args(), "--" + name, "synthetic-secret"]);
        Assert.Equal(2, duplicate.Exit);
        Assert.Contains("only once", duplicate.Text);
        Assert.DoesNotContain("synthetic-secret", duplicate.Text);
    }

    [Theory]
    [InlineData("--apply", "true")]
    [InlineData("--force", "true")]
    [InlineData("--prerequisites", "true")]
    [InlineData("--root")]
    [InlineData("--release", "--help")]
    [InlineData("synthetic-secret")]
    public void Unknown_or_valueless_arguments_cannot_override_the_gate(params string[] extra)
    {
        var result = Run([.. Args(), .. extra]);
        Assert.Equal(2, result.Exit);
        Assert.Contains("lab-release-gate:", result.Text);
        if (extra[0] is "--root" or "--release") Assert.Contains("needs a value.", result.Text);
        Assert.DoesNotContain("synthetic-secret", result.Text);
    }

    [Fact]
    public void Root_validation_and_help_are_standalone_without_catalog_or_host_discovery()
    {
        var file = Path.Combine(root, "file");
        File.WriteAllText(file, "not a directory");
        foreach (var path in new[] { "", Path.Combine(root, "missing"), "\0", file })
        {
            var result = Run(Args(("root", path)));
            Assert.Equal(2, result.Exit);
            Assert.Contains("--root", result.Text);
        }
        var help = Run(["lab-release-gate", "--help"]);
        Assert.Equal(0, help.Exit);
        Assert.Contains("--root DIR", help.Text);
        Assert.Contains("HELD", help.Text);
        Assert.Contains("lab-release-gate", Run(["--help"]).Text);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
