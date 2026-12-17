using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

[Trait("Category", "Process")]
public sealed class PlanCommandTests : GitRepoTestBase
{
    const string Jobs = "product,ha-integration,app,app-installer,light";
    [Fact]
    public void The_native_planner_needs_no_retired_script() =>
        Assert.False(File.Exists(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "plan.ps1")));

    const string CatalogYaml = """
        global_triggers: [.github/workflows/**, .github/actions/**, quality/**, tests/AgentBridge.Quality.Tests/**, '**/Directory.Build.*']
        no_test_paths: [docs/*.md, .github/CODEOWNERS]
        suites:
          - {id: checks, validation_plan: ha-compatibility, kind: unit, ring: 1, select: always, triggers: [docs/protocol/**, docs/fleet-load-limits.json, docs/design/*.json], platforms: [linux-x64, win-x64, win-arm64], runner: hosted, command: see ci.yml, where: 'ci.yml product, ha-integration, light', status: exists}
          - {id: docs, validation_plan: native, kind: static, ring: 1, select: affected, platforms: [linux-x64], runner: hosted, triggers: [docs/**], command: see ci.yml light, where: ci.yml light, status: exists}
          - {id: app, validation_plan: native, kind: packaging, ring: 1, select: affected, platforms: [win-x64], runner: hosted, builds: src/AgentBridge.App, triggers: [build/**, docs/protocol/**], command: see ci.yml app, where: ci.yml app, tier: post_merge, status: exists}
          - {id: app-installer, validation_plan: native, kind: packaging, ring: 1, select: affected, platforms: [win-x64], runner: hosted, builds: src/AgentBridge.App, triggers: [build/**, docs/protocol/**], command: see ci.yml app-installer, where: ci.yml app-installer, tier: post-merge, tier_jobs: [app-installer (win-arm64)], status: exists}
          - {id: tests, validation_plan: native, kind: unit, ring: 1, select: affected, platforms: [linux-x64], runner: hosted, project: tests/Example.Tests, command: see ci.yml product, where: ci.yml product, status: exists}
        """;

    public static IEnumerable<object[]> Cases()
    {
        foreach (var path in new[] { "docs/nested/guide.md", "docs/nested/diagram.svg", "docs/protocol/contract.md", "docs/protocol/vectors/demo.json",
            "docs/fleet-load-limits.json", "docs/design/session-details.json", "pwa/README.md", "src/AgentBridge.App/README.md",
            "tests/Example.Tests/README.md", "quality/README.md", "docs/protocol/examples/demo.json" })
            yield return ["pull_request", path, path.StartsWith("quality/", StringComparison.Ordinal), "", "", false];
        foreach (var path in new[] { ".github/workflows/merge-rule.yml", "quality/merge-rule.yml", ".github/workflows/ci.yml",
            "src/AgentBridge.App/View.cs", "build/pack-app.ps1", "Directory.Build.props", ".github/actions/install-trivy/action.yml" })
            yield return ["pull_request", path, true, "", "", false];
        foreach (var path in new[] { "docs/guide.md", ".github/workflows/merge-rule.yml", ".github/CODEOWNERS", "quality/merge-rule.yml",
            ".github/workflows/ci.yml", "src/AgentBridge.App/View.cs", "build/pack-app.ps1", "Directory.Build.props",
            ".github/actions/install-trivy/action.yml", "tests/Example.Tests/Test.cs", "tests/Example.Tests/Shared.cs",
            "tests/AgentBridge.Quality.Tests/Test.cs", "docs/protocol/examples/demo.json", "unknown/input.txt" })
        {
            yield return ["push", path, true, "", "", false];
            yield return ["push", path, false, "", "", false];
        }
        yield return ["pull_request", "tests/Example.Tests/Test.cs", false, "", "", false];
        yield return ["pull_request", "docs/nested/guide.md", false, "src/AgentBridge.App/View.cs", "", false];
        yield return ["push", "tests/Example.Tests/Test.cs", false, "src/AgentBridge.App/View.cs", "", false];
        foreach (var path in new[] { "docs/guide.md", "tests/Example.Tests/Test.cs" })
            yield return ["push", path, false, "", "", true];
        foreach (var path in new[] { "docs/guide.md", ".github/workflows/merge-rule.yml" })
            foreach (var unreadable in new[] { "unknown-base", "unreadable-base" })
                yield return [unreadable, path, true, "", "", true];
        yield return ["workflow_dispatch", ".github/workflows/merge-rule.yml", true, "", "", false];
        foreach (var ring in new[] { "0", "1", "2", "3", "4", "fast" })
            yield return ["pull_request", "src/AgentBridge.App/View.cs", false, "", ring, false];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public Task Native_outputs_and_summary_match_frozen_legacy_fingerprints(
        string eventName, string changed, bool whole, string another, string ringOverride, bool earlier) =>
        Check(eventName, changed, whole, another, ringOverride, earlier);

    [Fact]
    public Task Multiple_whole_ring_reasons_preserve_the_legacy_summary_order() =>
        Check("pull_request", "quality/merge-rule.yml", false, "z/Directory.Build.props", "1", false);

    [Theory]
    [InlineData("arm-only")]
    [InlineData("lists")]
    [InlineData("append")]
    [InlineData("escaped")]
    [InlineData("rename")]
    [InlineData("fast")]
    public Task Edge_modes_preserve_platform_fallback_lists_append_escaping_rename_and_fast_ring(string variant) =>
        Check("pull_request", "docs/protocol/contract.md", variant == "rename", "", variant == "fast" ? "fast" : "", false, variant);

    [Theory]
    [InlineData("pull_request", "src/AgentBridge.App/View.cs", false, "fast")]
    // A merge-queue group (no draft flag) runs exactly a draft's fast ring: PlanParity.tsv gives it the draft row's fingerprint.
    [InlineData("merge_group", "src/AgentBridge.App/View.cs", false, "fast")]
    [InlineData("pull_request", "src/AgentBridge.App/View.cs", false, "")]
    [InlineData("pull_request", "docs/nested/guide.md", false, "")]
    [InlineData("pull_request", "quality/merge-rule.yml", true, "")]
    [InlineData("push", "tests/Example.Tests/Test.cs", false, "")]
    [InlineData("push", "quality/merge-rule.yml", true, "")]
    [InlineData("unknown-base", "quality/merge-rule.yml", true, "")]
    [InlineData("workflow_dispatch", "quality/merge-rule.yml", true, "")]
    public Task Every_native_workflow_branch_preserves_the_legacy_outputs_and_summary(
        string eventName, string changed, bool whole, string ringOverride) =>
        Check(eventName, changed, whole, "", ringOverride, false, workflow: true);

    [Fact]
    public Task A_failed_native_planner_fails_the_workflow_step_without_outputs() =>
        Check("push", "quality/merge-rule.yml", true, "", "", false, "failed-native", workflow: true);

    [Theory]
    [InlineData("src/AgentBridge.App/View.cs", true, true, "true")]
    [InlineData(".github/workflows/ci.yml", true, true, "true")]
    [InlineData("quality/merge-rule.yml", true, true, "false")]
    [InlineData("docs/guide.md", true, true, "false")]
    [InlineData("src/AgentBridge.App/View.cs", false, true, "true")]
    [InlineData(".github/workflows/ci.yml", false, true, "true")]
    [InlineData("quality/merge-rule.yml", false, true, "false")]
    [InlineData("docs/protocol/contract.md", false, true, "true")]
    [InlineData("docs/guide.md", false, false, "false")]
    public void Package_production_is_selected_with_its_consumers_but_not_for_unrelated_whole_ring_changes(string changed, bool mainPush, bool narrow, string selected)
    {
        var catalog = CatalogYaml.Replace("where: ci.yml app, tier:", "where: 'ci.yml app-pack, app', tier:", StringComparison.Ordinal);
        Commit("base", ("quality/catalog.yml", catalog), ("src/AgentBridge.App/App.csproj", "<Project />"),
            ("tests/Example.Tests/Tests.csproj", "<Project />"));
        Commit("change", (changed, "changed"));
        var output = Path.Combine(Repo, "output");
        Assert.Equal(0, Program.Run(["plan", "--repo", Repo, "--base", "HEAD^1", "--head", "HEAD",
            "--ring", "2", .. (mainPush ? new[] { "--main-push" } : ["--pull-request", "--exclude-platform", "win-arm64"]), "--jobs", "app-pack,app,app-installer",
            .. (narrow ? new[] { "--narrow", "app-pack,app,app-installer" } : []), "--github-output", output, "--summary", output + "-summary"], TextWriter.Null));
        var lines = File.ReadAllLines(output);
        foreach (var job in new[] { "app-pack", "app", "app-installer" })
            Assert.Contains($"{job}={selected}", lines);
    }

    // The packaging diff detects exact renames only (by object id), so it never reads an old file's contents, which a push's
    // blobless plan checkout (blob:none, no credentials after checkout) cannot fetch. A file moved and edited out of
    // install-trivy therefore still names its old path, and packaging runs.
    [Fact]
    public void A_file_moved_and_edited_out_of_install_trivy_still_selects_packaging()
    {
        var catalog = CatalogYaml.Replace("where: ci.yml app, tier:", "where: 'ci.yml app-pack, app', tier:", StringComparison.Ordinal);
        Commit("base", ("quality/catalog.yml", catalog), ("src/AgentBridge.App/App.csproj", "<Project />"),
            ("tests/Example.Tests/Tests.csproj", "<Project />"), (".github/actions/install-trivy/action.yml", "runs:\n  using: composite\n  steps: []\n"));
        Git("mv", ".github/actions/install-trivy/action.yml", "moved.yml");
        File.AppendAllText(Path.Combine(Repo, "moved.yml"), "# edited\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "move and edit");
        var output = Path.Combine(Repo, "output");
        Assert.Equal(0, Program.Run(["plan", "--repo", Repo, "--base", "HEAD^1", "--head", "HEAD", "--ring", "2", "--main-push",
            "--jobs", "app-pack,app,app-installer", "--narrow", "app-pack,app,app-installer", "--github-output", output, "--summary", output + "-summary"], TextWriter.Null));
        Assert.Contains("app-pack=true", File.ReadAllLines(output));
    }

    async Task Check(string eventName, string changed, bool whole, string another, string ringOverride, bool earlier, string variant = "", bool workflow = false)
    {
        var source = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var catalog = variant == "arm-only" ? CatalogYaml.Replace("platforms: [linux-x64, win-x64, win-arm64]", "platforms: [win-arm64]", StringComparison.Ordinal)
            : variant == "fast" ? CatalogYaml.Replace("ring: 1", "ring: 0", StringComparison.Ordinal)
            : variant == "escaped" ? CatalogYaml.Replace("id: checks", "id: 'checks|\"\\\u00e9'", StringComparison.Ordinal) : CatalogYaml;
        Commit("base", ("quality/catalog.yml", catalog), (".github/actions/install-trivy/action.yml", "rename me"),
            ("src/AgentBridge.App/App.csproj", """<Project><ItemGroup><EmbeddedResource Include="../../docs/protocol/examples/*.json" /><Compile Include="../../tests/Example.Tests/Shared.cs" /></ItemGroup></Project>"""),
            ("tests/Example.Tests/Tests.csproj", """<Project><ItemGroup><PackageReference Include="Microsoft.NET.Test.Sdk" /></ItemGroup></Project>"""));
        Git("tag", "base");
        if (earlier) Commit("earlier app", ("src/AgentBridge.App/Earlier.cs", "unpublished"));
        if (variant == "rename") { Git("mv", ".github/actions/install-trivy/action.yml", "moved.txt"); Git("commit", "-q", "-m", "rename"); }
        else Commit("change", (changed, changed.EndsWith(".props", StringComparison.Ordinal) ? "<Project />" : "changed"));
        if (another.Length > 0) Commit("code", (another, "code"));
        var tool = Path.Combine("tools", "AgentBridge.Quality", "bin", "Release", "net10.0");
        Directory.CreateDirectory(Path.Combine(Repo, tool));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(source, tool)))
            File.Copy(file, Path.Combine(Repo, tool, Path.GetFileName(file)));
        var baseRef = earlier && eventName == "push" ? "base" : another.Length > 0 ? "HEAD~2" : "HEAD^1";
        var ring = ringOverride == "fast" ? "0" : ringOverride.Length > 0 ? ringOverride : whole ? "2" : "1";
        var jobs = variant == "lists" ? "light, product\tapp app-installer,ha-integration product" : Jobs;
        var native = new List<string> { "plan", "--repo", Repo, "--base", baseRef, "--head", "HEAD", "--jobs", jobs };
        if (ringOverride == "fast") native.Add("--fast-ring");
        else native.AddRange(["--ring", ring]);
        if (eventName == "pull_request") native.Add("--pull-request");
        if (eventName == "push") native.Add("--main-push");
        if (ring is "2" or "3" or "4") native.Add("--compare-ring1");
        if (eventName is "pull_request" or "push" && ringOverride != "fast")
            native.AddRange(["--narrow", "app,app-installer", "--exclude-platform", "win-arm64"]);
        var actual = Path.Combine(Repo, "native-output");
        var actualSummary = Path.Combine(Repo, "native-summary");
        if (variant == "append")
            foreach (var file in new[] { actual, actualSummary }) File.WriteAllText(file, "existing\n");
        using var output = new StringWriter();
        if (workflow)
        {
            var yaml = new YamlStream();
            yaml.Load(new StringReader(File.ReadAllText(Path.Combine(source, ".github", "workflows", "ci.yml"))));
            var plan = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["jobs"])["plan"];
            var select = ((YamlSequenceNode)plan["steps"]).Children.Cast<YamlMappingNode>()
                .Single(step => step.Children.TryGetValue("id", out var id) && id.ToString() == "select");
            var run = select["run"].ToString();
            Assert.DoesNotContain("quality/plan.ps1", run, StringComparison.Ordinal);
            var child = new ProcessStartInfo("pwsh") { WorkingDirectory = Repo, RedirectStandardOutput = true, RedirectStandardError = true };
            var command = (variant == "failed-native" ? "function global:dotnet { $global:LASTEXITCODE = 7 }; " : "")
                + "& ([scriptblock]::Create($env:CI_PLAN_TEST_RUN))";
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", command })
                child.ArgumentList.Add(arg);
            child.Environment["CI_PLAN_TEST_RUN"] = run;
            // Freeze the legacy output set for its byte fingerprints; new producer selection is tested above.
            child.Environment["JOBS"] = jobs.Replace(',', ' ');
            child.Environment["EVENT"] = eventName == "unknown-base" ? "push" : eventName;
            child.Environment["DRAFT"] = eventName == "merge_group" ? "" : ringOverride == "fast" ? "true" : "false";
            child.Environment["WHOLE_RING"] = whole ? "true" : "false";
            child.Environment["BASE"] = baseRef;
            child.Environment["BASE_KNOWN"] = eventName == "unknown-base" ? "false" : "true";
            child.Environment["GITHUB_OUTPUT"] = actual;
            child.Environment["GITHUB_STEP_SUMMARY"] = actualSummary;
            using var running = Process.Start(child)!;
            var childOut = running.StandardOutput.ReadToEndAsync();
            var childError = running.StandardError.ReadToEndAsync();
            await running.WaitForExitAsync();
            var diagnostics = (await childError) + (await childOut);
            if (variant == "failed-native")
            {
                Assert.NotEqual(0, running.ExitCode);
                Assert.Contains("The native plan failed (exit 7)", diagnostics, StringComparison.Ordinal);
                Assert.False(File.Exists(actual));
                Assert.False(File.Exists(actualSummary));
                return;
            }
            Assert.True(running.ExitCode == 0, diagnostics);
        }
        else if (variant == "append")
        {
            var child = new ProcessStartInfo("dotnet") { WorkingDirectory = Repo, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { Path.Combine(Repo, tool, "agent-bridge-quality.dll") }.Concat(native)) child.ArgumentList.Add(arg);
            child.Environment["GITHUB_OUTPUT"] = actual;
            child.Environment["GITHUB_STEP_SUMMARY"] = actualSummary;
            using var running = Process.Start(child)!;
            var childOut = running.StandardOutput.ReadToEndAsync();
            var childError = running.StandardError.ReadToEndAsync();
            await running.WaitForExitAsync();
            Assert.True(running.ExitCode == 0, (await childError) + (await childOut));
        }
        else
        {
            native.AddRange(["--github-output", actual, "--summary", actualSummary]);
            Assert.Equal(0, Program.Run(native.ToArray(), output));
        }
        Assert.Empty(output.ToString());
        var mergeBase = Git("merge-base", baseRef, "HEAD").Trim()[..10];
        var summary = Encoding.UTF8.GetString(File.ReadAllBytes(actualSummary));
        Assert.Contains($"(merge base {mergeBase})", summary, StringComparison.Ordinal);
        // Frozen from the passing script oracle; only fixture commit identity and OS newlines vary.
        string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace($"(merge base {mergeBase})", "(merge base COMMIT)", StringComparison.Ordinal);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Normalize(Encoding.UTF8.GetString(File.ReadAllBytes(actual))) + "\0" + Normalize(summary))));
        var key = string.Join('|', eventName, changed, whole, another, ringOverride, earlier, variant);
        var expected = File.ReadLines(Path.Combine(source, "tests", "AgentBridge.Quality.Tests", "PlanParity.tsv"))
            .Select(line => line.Split('\t')).Single(row => row[0] == key)[1];
        Assert.Equal(expected, fingerprint);
    }

    [Theory]
    [InlineData("Unknown plan option", "--bogus")]
    [InlineData("not a ring", "--ring", "5")]
    [InlineData("not a ring", "--ring", "-1")]
    [InlineData("not --fast-ring", "--fast-ring", "--compare-ring1")]
    [InlineData("needs a ring-2", "--compare-ring1")]
    [InlineData("Duplicate option --base", "--base", "HEAD")]
    [InlineData("needs a value for --jobs", "--jobs")]
    [InlineData("needs a value for --jobs", "--jobs", "")]
    public void Invalid_options_refuse_before_writing_outputs(string refusal, params string[] args)
    {
        using var output = new StringWriter();
        var error = Assert.Throws<ArgumentException>(() => Program.Run(["plan", "--base", "HEAD", "--head", "HEAD", "--jobs", Jobs, .. args], output));
        Assert.Contains(refusal, error.Message, StringComparison.Ordinal);
        Assert.Empty(output.ToString());
    }

    [Theory]
    [InlineData("--base")]
    [InlineData("--head")]
    [InlineData("--jobs")]
    public void Required_options_cannot_be_omitted(string missing)
    {
        var args = new[] { ("--base", "HEAD"), ("--head", "HEAD"), ("--jobs", Jobs) }.Where(p => p.Item1 != missing).SelectMany(p => new[] { p.Item1, p.Item2 });
        Assert.Contains("plan needs " + missing, Assert.Throws<ArgumentException>(() => Program.Run(["plan", .. args], TextWriter.Null)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bad\nkey", "true")]
    [InlineData("product", "true\r\napp=false")]
    public void Output_line_injection_is_refused(string key, string value) =>
        Assert.Throws<ArgumentException>(() => PlanCommand.OutputLines(new() { [key] = value }));

    [Fact]
    public void Broken_catalogs_and_unknown_refs_refuse_without_creating_outputs()
    {
        Commit("invalid", ("quality/catalog.yml", "suites: [{id: invalid}]"));
        var path = Path.Combine(Repo, "output");
        using var output = new StringWriter();
        string[] args = ["plan", "--repo", Repo, "--base", "HEAD", "--head", "HEAD", "--jobs", Jobs, "--github-output", path, "--summary", path + "-summary"];
        Assert.Throws<FormatException>(() => Program.Run(args, output));
        File.WriteAllText(Path.Combine(Repo, "quality", "catalog.yml"),
            "suites: [{id: probe, kind: static, ring: 0, select: always, validation_plan: native, platforms: [linux-x64], runner: local, status: planned}]");
        args[6] = "missing-ref";
        Assert.Throws<InvalidOperationException>(() => Program.Run(args, output));
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + "-summary"));
    }
}
