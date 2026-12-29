using YamlDotNet.RepresentationModel;
using Xunit;

namespace AgentBridge.Quality.Tests;

// ci.yml's `app` job on win-arm64 (owner rule: ARM64 never gates, but both packages are required, so an Arm64 leg may be red
// and never unpackaged). A self-test that fails twice must not skip the package, installer input or SBOM uploads: publish-gate
// and app-installer need them. The failure is recorded as a step of its own after them, so the job still ends red.
public sealed class CiAppJobTests
{
    [Theory]
    [InlineData("test-app-ci-checks.ps1")]
    [InlineData("test-app-full.ps1")]
    [InlineData("test-app-full-release.ps1")]
    [Trait("Category", "Process")]
    public async Task Extracted_app_checks_preserve_arguments_evidence_and_failures_without_running_the_app_or_scanner(string fixture)
    {
        var script = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "build", fixture);
        var start = new System.Diagnostics.ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-File", script])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await output + await error);
    }

    static List<YamlMappingNode> AppSteps() => JobSteps("app");

    static List<YamlMappingNode> JobSteps(string name)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode).Children[new YamlScalarNode("jobs")];
        var app = (YamlMappingNode)jobs.Children[new YamlScalarNode(name)];
        return ((YamlSequenceNode)app.Children[new YamlScalarNode("steps")]).Children.Cast<YamlMappingNode>().ToList();
    }

    static string? Field(YamlMappingNode step, string key) => step.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value.ToString() : null;

    [Fact]
    public void CI_installs_the_pinned_stable_SDK_while_local_builds_allow_newer_majors_and_keeps_the_signing_runtime()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        using var pin = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "global.json")));
        var sdk = pin.RootElement.GetProperty("sdk");
        var pinnedVersion = sdk.GetProperty("version").GetString();
        Assert.Equal("10.0.404", pinnedVersion);
        Assert.Equal("latestMajor", sdk.GetProperty("rollForward").GetString());
        Assert.False(sdk.GetProperty("allowPrerelease").GetBoolean());
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode).Children[new YamlScalarNode("jobs")];
        var setups = jobs.Children.Values.Cast<YamlMappingNode>()
            .SelectMany(job => ((YamlSequenceNode)job.Children[new YamlScalarNode("steps")]).Children.Cast<YamlMappingNode>())
            .Where(step => Field(step, "uses")?.StartsWith("actions/setup-dotnet@", StringComparison.Ordinal) == true)
            .Select(step => (YamlMappingNode)step.Children[new YamlScalarNode("with")]).ToList();
        Assert.Contains(setups, setup => Field(setup, "dotnet-version") == pinnedVersion);
        foreach (var setup in setups)
        {
            if (Field(setup, "dotnet-version") == "8.0.x")
                continue;
            Assert.Equal(pinnedVersion, Field(setup, "dotnet-version"));
            Assert.Null(Field(setup, "global-json-file"));
        }
        Assert.Single(setups, setup => Field(setup, "dotnet-version") == "8.0.x");
    }

    [Theory]
    [InlineData("product")]
    [InlineData("app-pack")]
    [InlineData("app")]
    [InlineData("app-installer")]
    [InlineData("sign")]
    [InlineData("publish")]
    public void App_build_and_release_jobs_log_the_SDK_and_image_without_gating(string job)
    {
        var steps = JobSteps(job);
        var setup = steps.FindIndex(step => Field(step, "uses")?.StartsWith("actions/setup-dotnet@", StringComparison.Ordinal) == true
            && Field((YamlMappingNode)step.Children[new YamlScalarNode("with")], "dotnet-version") != "8.0.x");
        Assert.True(setup >= 0);
        var preceding = setup;
        if (job is "product" or "app-pack" or "app")
        {
            preceding = steps.FindIndex(step => Field(step, "run")?.Contains("nuget-mirror-config --mode ab-ci", StringComparison.Ordinal) == true);
            Assert.True(preceding > setup);
        }
        var diagnostics = steps[preceding + 1];
        Assert.Equal("SDK and runner image", Field(diagnostics, "name"));
        Assert.Equal("true", Field(diagnostics, "continue-on-error"));
        Assert.Equal(Field(steps[setup], "if"), Field(diagnostics, "if"));
        Assert.Equal("bash", Field(diagnostics, "shell"));
        var run = Field(diagnostics, "run")!;
        Assert.Contains("dotnet --info", run);
        Assert.Contains("ImageOS", run);
        Assert.Contains("ImageVersion", run);
    }

    [Fact]
    public void App_builds_the_native_identity_reader_before_checking_either_host()
    {
        var steps = JobSteps("app-pack");
        var build = steps.FindIndex(s => Field(s, "run") == "dotnet build tools/AgentBridge.Quality -c Release");
        var identity = steps.FindIndex(s => Field(s, "name") == "Only the publish path builds a release host");
        Assert.True(build >= 0 && identity > build);
        Assert.Null(Field(steps[build], "if"));
        Assert.Null(Field(steps[build], "continue-on-error"));
    }

    [Theory]
    [InlineData("app-pack")]
    [InlineData("app")]
    public void Only_the_listed_steps_may_fail_without_failing_the_job(string job)
    {
        var steps = JobSteps(job);
        var cleanup = Assert.Single(steps, s => Field(s, "name") == "Stop this job's build servers");
        Assert.Equal("dotnet build-server shutdown", Field(cleanup, "run"));
        Assert.Equal("always()", Field(cleanup, "if"));
        // Every step that may fail without failing the job, keyed by id, else name, else condition. Packaging, the
        // x64 self-test and the recorded second win-arm64 failure are not here, so none of them can be forgiven.
        var expected = new Dictionary<string, string> { ["SDK and runner image"] = "true", ["Stop this job's build servers"] = "true" };
        if (job == "app")
        {
            expected["selftest"] = "${{ matrix.runtime == 'win-arm64' }}";
            expected["selftest-retry"] = "true";
            expected["stage-whole"] = "true";
            expected["steps.stage-whole.outcome == 'success'"] = "true";
            expected["selftest-text"] = "true";
        }
        var forgiven = steps.Where(s => Field(s, "continue-on-error") is not null)
            .ToDictionary(s => Field(s, "id") ?? Field(s, "name") ?? Field(s, "if")!, s => Field(s, "continue-on-error")!);
        Assert.Equal(expected.OrderBy(p => p.Key, StringComparer.Ordinal), forgiven.OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void App_checks_both_host_flavors_natively_with_the_same_paths_and_fail_closed_comparisons()
    {
        var run = Field(JobSteps("app-pack").Single(s => Field(s, "name") == "Only the publish path builds a release host"), "run")!;
        const string reader = "dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll host-build-identity --path ";
        Assert.Contains("$packed = " + reader + "\"${{ matrix.out }}/publish/agent-bridge-host.dll\"; if ($LASTEXITCODE) { exit $LASTEXITCODE }", run);
        Assert.Contains("$release = " + reader + "\"$env:RUNNER_TEMP/release-host/agent-bridge-host.dll\"; if ($LASTEXITCODE) { exit $LASTEXITCODE }", run);
        Assert.Contains("$wanted = if ($env:APP_RELEASE -eq 'true') { 'release' } else { 'dev' }", run);
        Assert.Contains("if ($packed -ne $wanted) { Write-Error \"the packed host is a $packed build; this run wants a $wanted build\"; exit 1 }", run);
        Assert.Contains("if ($release -ne 'release') { Write-Error \"-p:AgentBridgeRelease=true built a $release host\"; exit 1 }", run);
        Assert.DoesNotContain("host-identity.ps1", run);
    }

    [Fact]
    public void Signing_builds_only_the_native_reader_before_Azure_sign_in_and_pack_only()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode).Children[new YamlScalarNode("jobs")];
        var signing = (YamlMappingNode)jobs.Children[new YamlScalarNode("sign")];
        var steps = ((YamlSequenceNode)signing.Children[new YamlScalarNode("steps")]).Children.Cast<YamlMappingNode>().ToList();
        Assert.Single(steps, s => Field(s, "run") == "dotnet build tools/AgentBridge.Quality -c Release");
        var build = steps.FindIndex(s => Field(s, "run") == "dotnet build tools/AgentBridge.Quality -c Release");
        var login = steps.FindIndex(s => Field(s, "uses")?.StartsWith("azure/login@", StringComparison.Ordinal) == true);
        var pack = steps.FindIndex(s => Field(s, "run")?.Contains(" -PackOnly ", StringComparison.Ordinal) == true);
        Assert.True(build >= 0 && login > build && pack > login);
        Assert.Equal("env.APP_SIGNING == 'true'", Field(steps[build], "if"));
        Assert.Null(Field(steps[build], "continue-on-error"));
        Assert.DoesNotContain(steps, s => Field(s, "run")?.Contains("dotnet publish", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void Installer_builds_the_native_evidence_judge_before_using_it_even_after_a_failed_self_test()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode).Children[new YamlScalarNode("jobs")];
        var installer = (YamlMappingNode)jobs.Children[new YamlScalarNode("app-installer")];
        var steps = ((YamlSequenceNode)installer.Children[new YamlScalarNode("steps")]).Children.Cast<YamlMappingNode>().ToList();
        var build = steps.FindIndex(s => Field(s, "run") == "dotnet build tools/AgentBridge.Quality -c Release");
        var judge = steps.FindIndex(s => Field(s, "run")?.Contains(" app-self-test-cause --evidence ", StringComparison.Ordinal) == true);
        Assert.True(build >= 0 && judge > build);
        Assert.Equal("${{ !cancelled() }}", Field(steps[judge], "if"));
        Assert.Contains("$env:RUNNER_TEMP/selftest/installed/app-exit-cause.json", Field(steps[judge], "run"));
        Assert.DoesNotContain("test-app-self-test-cause.ps1", Field(steps[judge], "run"));
    }

    // #2026 on the installer: Arm64 retries only the installed self-test, once, in the job; the install is never retried,
    // and the retry runs on fresh evidence so the first attempt's result file cannot stand in for it.
    [Fact]
    public void Only_the_win_arm64_installed_self_test_is_retried_once_on_fresh_evidence()
    {
        var steps = JobSteps("app-installer");
        var install = steps.Single(s => Field(s, "name") == "The installer installs per user, into its own channel and architecture");
        var first = steps.Single(s => Field(s, "id") == "installed-selftest");
        var retry = steps.Single(s => Field(s, "id") == "installed-selftest-retry");
        Assert.Null(Field(install, "continue-on-error"));
        Assert.DoesNotContain("app-self-test.ps1", Field(install, "run"));
        Assert.Equal("${{ matrix.runtime == 'win-arm64' }}", Field(first, "continue-on-error"));
        Assert.Equal("steps.installed-selftest.outcome == 'failure' && matrix.runtime == 'win-arm64'", Field(retry, "if"));
        Assert.Null(Field(retry, "continue-on-error"));
        var run = Field(retry, "run")!;
        Assert.True(run.IndexOf("Move-Item $logs $first", StringComparison.Ordinal) < run.IndexOf("app-self-test.ps1", StringComparison.Ordinal));
        Assert.True(steps.IndexOf(install) < steps.IndexOf(first) && steps.IndexOf(first) < steps.IndexOf(retry));
    }

    [Fact]
    public void App_calls_the_shared_checks_with_the_same_publish_folder_and_separate_retry_evidence()
    {
        var steps = AppSteps();
        var first = Field(steps.Single(s => Field(s, "id") == "selftest"), "run");
        var retry = Field(steps.Single(s => Field(s, "id") == "selftest-retry"), "run");
        Assert.Equal("./build/app-ci-self-test.ps1 -Publish ${{ matrix.out }}/publish -Result \"$env:RUNNER_TEMP/selftest/result.json\"", first);
        Assert.Equal("./build/app-ci-self-test.ps1 -Publish ${{ matrix.out }}/publish -Result \"$env:RUNNER_TEMP/selftest-retry/result.json\" -Arm64Retry", retry?.TrimEnd());
        var sbom = Field(JobSteps("app-pack").Single(s => Field(s, "name") == "SBOM of the published app (CycloneDX)"), "run");
        Assert.Equal("dotnet run --project tools/AgentBridge.Quality -c Release -- app-ci-sbom --publish '${{ matrix.out }}/publish' --version $env:APP_VERSION --runtime '${{ matrix.runtime }}' --out \"$env:RUNNER_TEMP/sbom\"", sbom?.TrimEnd());
    }

    [Fact]
    public void A_win_arm64_self_test_that_fails_twice_is_recorded_after_the_package_and_the_sbom_are_uploaded()
    {
        var steps = AppSteps();
        var retry = steps.Single(s => Field(s, "id") == "selftest-retry");
        var packSteps = JobSteps("app-pack");
        var sbomUpload = packSteps.FindLastIndex(s => Field(s, "name") is null && Field(s, "uses")?.StartsWith("actions/upload-artifact", StringComparison.Ordinal) == true
            && (s.Children[new YamlScalarNode("with")] as YamlMappingNode)?.Children[new YamlScalarNode("name")].ToString().StartsWith("sbom-", StringComparison.Ordinal) == true);
        var packageUpload = packSteps.FindIndex(s => s.Children.TryGetValue("with", out var options) && options is YamlMappingNode with
            && Field(with, "name") == "${{ matrix.artifact }}-${{ env.APP_VERSION }}");
        var recorded = steps.FindIndex(s => Field(s, "if") == "steps.selftest-retry.outcome == 'failure'");

        Assert.Equal("true", Field(retry, "continue-on-error"));
        Assert.True(packageUpload >= 0 && sbomUpload > packageUpload, "the producer uploads the package then SBOM before its dependent self-test runs");
        Assert.Null(Field(packSteps[sbomUpload], "if"));
        Assert.Null(Field(packSteps[sbomUpload], "continue-on-error"));
        Assert.True(recorded > steps.IndexOf(retry), "the second failure is explicitly recorded, not swallowed");
        Assert.Contains("exit 1", Field(steps[recorded], "run"), StringComparison.Ordinal);
        // The flake notice means the retry PASSED: with continue-on-error, success() is true even when it failed.
        Assert.Contains("steps.selftest-retry.outcome == 'success'", Field(steps.Single(s => Field(s, "name")?.StartsWith("The win-arm64 self-test passed on retry", StringComparison.Ordinal) == true), "if"), StringComparison.Ordinal);
    }
}
