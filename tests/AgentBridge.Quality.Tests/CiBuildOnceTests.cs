using System.Diagnostics;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// One solution build per run and system (quality/README.md, AB_CI_BUILD_ONCE): hosted x64 shards of one pull-request run may take
// the build an earlier shard of that run shared, if it is their own commit's and system's, byte for byte; otherwise they build,
// as always. No job is added and nothing waits. The build is pull-request code, so nothing but those shards may touch it.
public sealed class CiBuildOnceTests
{
    static string Yaml() => File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml")).Replace("\r\n", "\n", StringComparison.Ordinal);

    static YamlMappingNode Product()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(Yaml()));
        return (YamlMappingNode)yaml.Documents[0].RootNode["jobs"]["product"];
    }

    static YamlMappingNode Step(string id) => Assert.Single(((YamlSequenceNode)Product()["steps"]).Children.Cast<YamlMappingNode>(), s => s.Children.TryGetValue("id", out var i) && i.ToString() == id);

    // What a leg's steps do, from the workflow's own expressions: (looks and may take, builds, shares its build).
    static (bool Looks, bool Builds, bool Shares) Leg(string? enabled, string eventName, string os, string shard, string runner, string found, bool valid)
    {
        var context = new Dictionary<string, string?> { ["vars.AB_CI_BUILD_ONCE"] = enabled, ["github.event_name"] = eventName, ["matrix.os"] = os, ["matrix.shard"] = shard, ["runner.environment"] = runner };
        var product = Product();
        context["env.BUILD_ONCE"] = MergeRuleTests.IfExpression.Value(product["env"]["BUILD_ONCE"].ToString().Replace("${{", "", StringComparison.Ordinal).Replace("}}", "", StringComparison.Ordinal), context) as string;
        bool Runs(string id) => MergeRuleTests.IfExpression.Evaluate(Step(id)["if"].ToString(), context);
        // Every one of the six continues on error, so a step that fails leaves only its outcome behind.
        foreach (var id in new[] { "look-build", "shared-build", "take-build", "clean-build", "stage-build", "share-build" })
            Assert.Equal("true", Step(id)["continue-on-error"].ToString());
        var looks = Runs("look-build");
        (context["steps.look-build.outcome"], context["steps.look-build.outputs.found"]) = (looks ? "success" : "skipped", looks ? found : null);
        context["steps.shared-build.outcome"] = Runs("shared-build") ? found == "0" ? "failure" : "success" : "skipped";
        context["steps.take-build.outputs.taken"] = Runs("take-build") && valid ? "true" : null;
        var build = Assert.Single(((YamlSequenceNode)product["steps"]).Children.Cast<YamlMappingNode>(), s => s.Children.TryGetValue("run", out var run) && run.ToString().Trim() == "dotnet build AgentBridge.slnx -c Release --nologo");
        Assert.False(build.Children.ContainsKey("continue-on-error"));
        var shares = Runs("stage-build");
        context["steps.stage-build.outcome"] = shares ? "success" : "skipped";
        Assert.Equal(shares, Runs("share-build"));
        return (looks, MergeRuleTests.IfExpression.Evaluate(build["if"].ToString(), context), shares);
    }

    // The switch unset, or anything but a pull request's hosted x64 leg: no step looks, takes or shares, and the shard builds.
    [Theory]
    [InlineData(null, "pull_request", "windows-latest", "2", "github-hosted")]
    [InlineData("", "pull_request", "ubuntu-latest", "1", "github-hosted")]
    [InlineData("false", "pull_request", "windows-latest", "5", "github-hosted")]
    [InlineData("1", "pull_request", "windows-latest", "2", "github-hosted")]
    [InlineData("true", "push", "windows-latest", "2", "github-hosted")]
    [InlineData("true", "push", "ubuntu-latest", "1", "self-hosted")]
    [InlineData("true", "workflow_dispatch", "ubuntu-latest", "1", "github-hosted")]
    [InlineData("true", "schedule", "windows-latest", "2", "github-hosted")]
    [InlineData("true", "schedule", "windows-11-arm", "1", "github-hosted")]
    [InlineData("true", "pull_request", "windows-11-arm", "1", "github-hosted")]
    [InlineData("true", "pull_request", "windows-latest", "2", "self-hosted")]
    [InlineData("true", "pull_request", "windows-latest", "9", "self-hosted")]
    [InlineData("true", "pull_request", "ubuntu-latest", "1", "self-hosted")]
    public void Without_the_switch_or_off_a_pull_requests_hosted_x64_leg_a_shard_only_builds_as_before(string? enabled, string eventName, string os, string shard, string runner)
    {
        foreach (var found in new[] { "0", "1", "unknown" })
            Assert.Equal((false, true, false), Leg(enabled, eventName, os, shard, runner, found, valid: true));
        // No job was added and product waits on nothing new: with the switch off a run looks as it did.
        var yaml = new YamlStream();
        yaml.Load(new StringReader(Yaml()));
        Assert.DoesNotContain(((YamlMappingNode)yaml.Documents[0].RootNode["jobs"]).Children.Keys, k => k.ToString().Contains("build", StringComparison.Ordinal));
        Assert.Equal("[ plan, runner-pool ]", Product()["needs"].ToString());
    }

    [Theory]
    // Nothing shared yet: the shard builds, and only the one sharer of its system shares.
    [InlineData("windows-latest", "2", "0", true, true, true)]
    [InlineData("ubuntu-latest", "1", "0", true, true, true)]
    [InlineData("windows-latest", "1", "0", true, true, false)]
    [InlineData("windows-latest", "9", "0", true, true, false)]
    [InlineData("ubuntu-latest", "2", "0", true, true, false)]
    // A valid build is there: no build, and a taker never shares, the sharer included (a re-run's attempt).
    [InlineData("windows-latest", "7", "1", true, false, false)]
    [InlineData("ubuntu-latest", "4", "1", true, false, false)]
    [InlineData("windows-latest", "2", "1", true, false, false)]
    [InlineData("windows-latest", "7", "unknown", true, false, false)]
    // One is there but is refused (another commit or system, or altered): the shard builds.
    [InlineData("windows-latest", "7", "1", false, true, false)]
    [InlineData("ubuntu-latest", "1", "unknown", false, true, true)]
    public void A_hosted_pull_request_shard_takes_a_valid_shared_build_and_otherwise_builds_and_one_shard_per_system_shares(
        string os, string shard, string found, bool valid, bool builds, bool shares)
        => Assert.Equal((true, builds, shares), Leg("true", "pull_request", os, shard, "github-hosted", found, valid));

    [Fact]
    public void The_shared_build_is_one_literal_name_per_system_kept_a_day_and_never_overwritten()
    {
        var (download, upload) = ((YamlMappingNode)Step("shared-build")["with"], (YamlMappingNode)Step("share-build")["with"]);
        Assert.Equal("product-build-${{ matrix.os }}", download["name"].ToString());
        Assert.Equal("product-build-${{ matrix.os }}", upload["name"].ToString());
        Assert.Equal("1", upload["retention-days"].ToString());
        Assert.False(upload.Children.ContainsKey("overwrite"));
        Assert.StartsWith("actions/download-artifact@", Step("shared-build")["uses"].ToString(), StringComparison.Ordinal);
        Assert.StartsWith("actions/upload-artifact@", Step("share-build")["uses"].ToString(), StringComparison.Ordinal);
    }

    // The two scripts as ci.yml has them, run for real. A second attempt of a run has the same commit, so it takes the first's build.
    [Theory]
    [InlineData("same commit and system", true)]
    [InlineData("altered tar", false)]
    [InlineData("another commit", false)]
    [InlineData("another system", false)]
    [InlineData("no manifest", false)]
    [InlineData("no digest in the manifest", false)]
    // The unpack was killed part way (its timeout, a cancel): the marker is there, some of the tar's files are, cut short.
    [InlineData("killed part way", false)]
    // The recorded bytes, but tar stops in the middle of them: the unpack itself leaves the marker.
    [InlineData("a tar that ends early", false)]
    public void A_shared_build_is_unpacked_only_for_its_own_commit_and_system_with_the_recorded_bytes_and_a_refusal_fails_nothing(string what, bool taken)
    {
        var root = Directory.CreateTempSubdirectory("build-once-").FullName;
        try
        {
            var (work, temp, output) = (Directory.CreateDirectory(Path.Combine(root, "work")).FullName, Directory.CreateDirectory(Path.Combine(root, "temp")).FullName, Path.Combine(root, "output.txt"));
            File.WriteAllText(Path.Combine(work, "tracked.cs"), "class Tracked;");
            foreach (var git in new string[][] { ["init", "--quiet"], ["add", "tracked.cs"], ["-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "one"] })
                Assert.Equal(0, Start("git", work, temp, output, "windows-latest", git).Exit);
            var built = Path.Combine(work, "src", "A", "bin", "Release", "net10.0", "a.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(built)!);
            File.WriteAllBytes(built, [1, 2, 3]);
            // The compiler's copy, which the build copied to bin with its time; tar has bin's first.
            var compiled = Path.Combine(work, "src", "A", "obj", "Release", "net10.0", "a.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(compiled)!);
            File.WriteAllBytes(compiled, [1, 2, 3]);
            // Built before the taker's checkout, as every shared build is.
            foreach (var file in new[] { built, compiled }) File.SetLastWriteTimeUtc(file, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            Assert.Equal(0, Script("stage-build", work, temp, output, "windows-latest").Exit);
            var (tar, manifest) = (Path.Combine(temp, "product-build", "build.tar"), Path.Combine(temp, "product-build", "manifest.json"));
            Assert.Contains(Start("git", work, temp, output, "", "rev-parse", "HEAD").Output.Trim(), File.ReadAllText(manifest), StringComparison.Ordinal);
            Directory.Delete(Path.Combine(work, "src"), recursive: true);
            if (what == "altered tar") { var bytes = File.ReadAllBytes(tar); bytes[^1] ^= 1; File.WriteAllBytes(tar, bytes); }
            if (what == "another commit")
                Assert.Equal(0, Start("git", work, temp, output, "", "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty", "-m", "two").Exit);
            if (what == "no manifest") File.Delete(manifest);
            if (what == "a tar that ends early")
            {
                File.WriteAllBytes(tar, File.ReadAllBytes(tar)[..513]);
                File.WriteAllText(manifest, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(manifest), "[0-9a-f]{64}", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(tar))).ToLowerInvariant()));
            }
            if (what == "no digest in the manifest") File.WriteAllText(manifest, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(manifest), "\"sha256\":\\s*\"[0-9a-f]+\"", "\"sha256\": \"\""));

            // Something an earlier step left, which no cleanup may touch.
            var earlier = Path.Combine(work, "src", "earlier.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(built)!);
            File.WriteAllText(earlier, "kept");
            var take = what == "killed part way" ? (Exit: 0, Output: "::warning title=product-build::the shared build was not taken") : Script("take-build", work, temp, output, what == "another system" ? "ubuntu-latest" : "windows-latest");
            if (what == "killed part way") { File.WriteAllBytes(built, [1]); File.WriteAllText(Path.Combine(temp, "product-build", "unpacking"), ""); }
            Assert.Equal(0, take.Exit);
            Assert.Equal(taken, !Directory.Exists(Path.Combine(temp, "product-build")));
            Assert.Equal(what is "killed part way" or "a tar that ends early", File.Exists(Path.Combine(temp, "product-build", "unpacking")));
            // The step between the unpack and the build, whenever nothing was taken: no part of the tar's build is left.
            if (!taken && Script("clean-build", work, temp, output, "windows-latest") is var clean) Assert.True(clean.Exit == 0 && !clean.Output.Contains("::warning", StringComparison.Ordinal), clean.Output);
            Assert.Equal("kept", File.ReadAllText(earlier));
            Assert.Equal(taken, File.Exists(output) && File.ReadAllText(output).Contains("taken=true", StringComparison.Ordinal));
            Assert.Equal(taken, File.Exists(built));
            Assert.True(!taken || File.ReadAllBytes(built).SequenceEqual(new byte[] { 1, 2, 3 }));
            // Older than the checkout's sources, a taken build is stale to MSBuild: a later dotnet run or build in the shard
            // rebuilds it over the assemblies its test host holds open (MSB3026).
            Assert.True(!taken || File.GetLastWriteTimeUtc(built) >= File.GetLastWriteTimeUtc(Path.Combine(work, "tracked.cs")), $"{File.GetLastWriteTimeUtc(built):O}");
            // And bin's copy the same time as obj's, or the build's output copy (same size, other time) overwrites it all the same.
            Assert.True(!taken || File.GetLastWriteTimeUtc(built) == File.GetLastWriteTimeUtc(compiled), $"bin {File.GetLastWriteTimeUtc(built):O}, obj {File.GetLastWriteTimeUtc(compiled):O}");
            Assert.Equal(!taken, take.Output.Contains("::warning title=product-build::the shared build was not taken", StringComparison.Ordinal));
            Assert.False(Directory.Exists(Path.Combine(temp, "product-build")));
        }
        finally
        {
            // git's object files are read-only, which stops a delete on Windows.
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }

    // As the runner starts a pwsh step: the script from a file, stopping at the first error.
    static (int Exit, string Output) Script(string id, string work, string temp, string output, string os)
    {
        Assert.Equal("pwsh", Step(id)["shell"].ToString());
        var file = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(file, "$ErrorActionPreference = 'stop'\n" + Step(id)["run"] + "\nif ((Test-Path -LiteralPath variable:\\LASTEXITCODE)) { exit $LASTEXITCODE }\n");
        return Start("pwsh", work, temp, output, os, "-NoProfile", "-NonInteractive", "-File", file);
    }

    static (int Exit, string Output) Start(string program, string work, string temp, string output, string os, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { WorkingDirectory = work, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        (start.Environment["RUNNER_TEMP"], start.Environment["GITHUB_OUTPUT"], start.Environment["PRODUCT_OS"]) = (temp, output, os);
        using var process = Process.Start(start)!;
        var (stdout, stderr) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        Assert.True(process.WaitForExit(120_000), $"{program} did not finish");
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    // The rule reads ci.yml alone; these composite actions are all another job may call, so none may touch an artifact.
    [Fact]
    public void Every_local_action_another_job_may_call_touches_no_artifact()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        Assert.NotEmpty(CiPlan.BuildOnceSafeActions);
        foreach (var action in CiPlan.BuildOnceSafeActions)
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, action[2..].Replace('/', Path.DirectorySeparatorChar)), "*", SearchOption.AllDirectories))
                Assert.DoesNotMatch(@"(?i)artifact|gh\s+run|actions/runs", File.ReadAllText(file));
    }
    [Theory]
    // Another job touches the build: one that signs, self-tests the package or attests, by name, by pattern or by taking every artifact.
    [InlineData("          name: ${{ matrix.artifact }}-publish-${{ env.APP_VERSION }}\n", "          name: product-build-windows-latest\n")]
    [InlineData("          pattern: sbom-*-${{ env.APP_VERSION }}\n", "          pattern: product-*-latest\n")]
    // By a pattern that reaches only the Linux build, by ? or a set, by a name that is all expression, or by the CLI.
    [InlineData("          pattern: product-result-*\n", "          pattern: product-*-ubuntu-latest\n")]
    [InlineData("          pattern: product-result-*\n", "          pattern: product-?uild-[u-w]*\n")]
    [InlineData("          pattern: product-result-*\n", "          pattern: product-{result,build}-*\n")]
    // A glob inside an expression's string, a negated pattern, an escaped character, or a step the rule cannot see into.
    [InlineData("          pattern: product-result-*\n", "          pattern: ${{ 'product-*-ubuntu-latest' }}\n")]
    [InlineData("          pattern: product-result-*\n", "          pattern: ${{ 'product-?uild-*' }}\n")]
    [InlineData("          pattern: product-result-*\n", "          pattern: '!product-result-*'\n")]
    [InlineData("          pattern: product-result-*\n", "          pattern: product\\-build-*\n")]
    [InlineData("      - run: echo \"::notice::main's CI passed", "      - run: curl -sL \"$API/repos/$REPO/actions/artifacts/$ID/zip\" -o b.zip\n      - run: echo \"::notice::main's CI passed")]
    [InlineData("      - uses: ./.github/actions/arm64-foreground\n", "      - uses: ./.github/actions/quality-tool\n")]
    [InlineData("    needs: [quality-gate, app-gate]\n", "    needs: [quality-gate, app-gate]\n    uses: ./.github/workflows/lab-release-verify.yml\n")]
    // look-build cannot list the run's artifacts, or a taker no longer restores, may skip a failed restore, or restores after the build.
    [InlineData("    permissions:\n      actions: read\n      contents: read\n    env:\n      SUITES:", "    env:\n      SUITES:")]
    [InlineData("    permissions:\n      actions: read\n      contents: read\n    env:\n      SUITES:", "    permissions:\n      actions: read\n      contents: write\n    env:\n      SUITES:")]
    [InlineData("      - run: dotnet restore AgentBridge.slnx --nologo\n        if: steps.take-build.outputs.taken == 'true'\n        timeout-minutes: 5\n", "")]
    [InlineData("        if: steps.take-build.outputs.taken == 'true'\n        timeout-minutes: 5\n", "        if: steps.take-build.outputs.taken == 'true'\n        continue-on-error: true\n        timeout-minutes: 5\n")]
    [InlineData("        if: steps.take-build.outputs.taken == 'true'\n        timeout-minutes: 5\n", "        if: steps.take-build.outputs.taken != 'true'\n        timeout-minutes: 5\n")]
    [InlineData("          name: relay-image-sarif\n          path: ${{ runner.temp }}/sarif\n", "          name: ${{ matrix.artifact }}\n          path: ${{ runner.temp }}/sarif\n")]
    [InlineData("          name: ${{ env.APP_SIGNING == 'true' && 'agent-bridge-windows-signed' || 'agent-bridge-windows' }}-${{ env.APP_VERSION }}\n", "          name: ${{ env.APP_SIGNING == 'true' && 'agent-bridge-windows-signed' || 'product-b' }}uild-${{ env.APP_VERSION }}\n")]
    [InlineData("      - run: echo \"::notice::main's CI passed", "      - run: gh run download \"$RUN_ID\"\n      - run: echo \"::notice::main's CI passed")]
    [InlineData("          pattern: sbom-*-${{ env.APP_VERSION }}\n          path: ${{ runner.temp }}/sbom\n", "          path: ${{ runner.temp }}/sbom\n")]
    [InlineData("          name: relay-image-sarif\n          path: ${{ runner.temp }}/sarif\n", "          name: product-build-ubuntu-latest\n          path: ${{ runner.temp }}/sarif\n")]
    // A self-hosted shard, a main push, a dispatch or the daily ring looks for one, or the switch is ignored.
    [InlineData("        if: env.BUILD_ONCE == 'true' && runner.environment == 'github-hosted'\n        continue-on-error: true\n        timeout-minutes: 2", "        if: env.BUILD_ONCE == 'true'\n        continue-on-error: true\n        timeout-minutes: 2")]
    [InlineData("if: env.BUILD_ONCE == 'true' && runner.environment == 'github-hosted' && steps.take-build", "if: env.BUILD_ONCE == 'true' && steps.take-build")]
    [InlineData("BUILD_ONCE: ${{ vars.AB_CI_BUILD_ONCE == 'true' && github.event_name == 'pull_request' && ", "BUILD_ONCE: ${{ vars.AB_CI_BUILD_ONCE == 'true' && ")]
    [InlineData("BUILD_ONCE: ${{ vars.AB_CI_BUILD_ONCE == 'true' && github.event_name == 'pull_request' && ", "BUILD_ONCE: ${{ github.event_name == 'pull_request' && ")]
    [InlineData("BUILD_ONCE: ${{ vars.AB_CI_BUILD_ONCE == 'true' && ", "BUILD_ONCE: ${{ vars.AB_CI_BUILD_ONCE != 'false' && ")]
    // The fallback is gone, no longer follows from having taken nothing, or may fail quietly.
    [InlineData("      - run: dotnet build AgentBridge.slnx -c Release --nologo\n        if: steps.take-build.outputs.taken != 'true'\n        timeout-minutes: 10\n", "")]
    [InlineData("        if: steps.take-build.outputs.taken != 'true'\n        timeout-minutes: 10", "        if: steps.shared-build.outcome != 'success'\n        timeout-minutes: 10")]
    [InlineData("        if: steps.take-build.outputs.taken != 'true'\n        timeout-minutes: 10", "        if: steps.take-build.outputs.taken != 'true'\n        continue-on-error: true\n        timeout-minutes: 10")]
    // A build that was not taken whole is left under the build, the cleanup may fail the shard, or it removes more than the tar holds.
    [InlineData("        if: steps.shared-build.outcome == 'success' && steps.take-build.outputs.taken != 'true'\n        continue-on-error: true\n", "        if: steps.shared-build.outcome == 'success' && steps.take-build.outputs.taken != 'true'\n")]
    [InlineData("        if: steps.shared-build.outcome == 'success' && steps.take-build.outputs.taken != 'true'\n", "        if: steps.take-build.outcome == 'failure'\n")]
    [InlineData("        id: clean-build\n", "        id: tidy\n")]
    [InlineData(" | Where-Object { $held.Contains($_) }", "")]
    // A build of another commit or system, or with other bytes, is accepted; or the manifest no longer says which it is.
    [InlineData("$made.commit -cne $head -or ", "")]
    [InlineData("$made.os -cne $env:PRODUCT_OS -or ", "")]
    [InlineData(" -or $made.sha256 -cne $got", "")]
    [InlineData("@{ commit = \"$(git rev-parse HEAD)\"; os", "@{ commit = $env:GITHUB_SHA; os")]
    // A failed look, download, unpack, stage or upload fails the shard; or the artifact is renamed, kept longer or replaced.
    [InlineData("        if: steps.stage-build.outcome == 'success'\n        continue-on-error: true\n", "        if: steps.stage-build.outcome == 'success'\n")]
    [InlineData("        if: steps.shared-build.outcome == 'success'\n        continue-on-error: true\n", "        if: steps.shared-build.outcome == 'success'\n")]
    [InlineData("        if: steps.look-build.outcome == 'success' && steps.look-build.outputs.found != '0'\n        continue-on-error: true\n", "        if: steps.look-build.outcome == 'success' && steps.look-build.outputs.found != '0'\n")]
    [InlineData("          if-no-files-found: error\n          retention-days: 1\n      # S4", "          if-no-files-found: error\n          retention-days: 30\n      # S4")]
    [InlineData("          if-no-files-found: error\n          retention-days: 1\n      # S4", "          if-no-files-found: error\n          retention-days: 1\n          overwrite: true\n      # S4")]
    [InlineData("          name: product-build-${{ matrix.os }}\n          path: ${{ runner.temp }}/product-build/\n", "          name: product-build-${{ github.head_ref }}\n          path: ${{ runner.temp }}/product-build/\n")]
    [InlineData("matrix.shard == '2' || matrix.os == 'ubuntu-latest' && matrix.shard == '1')\n", "matrix.shard != '0' || matrix.os == 'ubuntu-latest')\n")]
    public void Another_job_or_event_at_the_build_a_weaker_manifest_check_a_missing_fallback_or_a_fatal_sharing_step_fails_the_plan_check(string from, string to)
    {
        var catalog = Catalog.Load(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "catalog.yml"));
        var yaml = Yaml();
        Assert.Empty(CiPlan.Check(catalog, yaml));
        Assert.Contains(from, yaml, StringComparison.Ordinal);
        Assert.NotEmpty(CiPlan.Check(catalog, yaml.Replace(from, to, StringComparison.Ordinal)));
    }
}
