using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class ReleaseNotesWorkflowTests
{
    [Fact]
    public void Package_notes_no_longer_depend_on_a_legacy_script_or_its_regression_callers()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        Assert.False(File.Exists(Path.Combine(root, "build", "release-notes.ps1")));
        Assert.DoesNotContain("release-notes.ps1",
            File.ReadAllText(Path.Combine(root, "build", "test-publish-prerelease.ps1")));
    }

    [Theory]
    [InlineData("app-full.yml", "app")]
    [InlineData("app-full.yml", "sign")]
    [InlineData("ci.yml", "app-pack")]
    [InlineData("ci.yml", "sign")]
    public void Packaging_gathers_and_renders_the_same_pinned_snapshot_before_using_notes(string workflow, string job)
    {
        var steps = Steps(workflow, job);
        var notes = Assert.Single(steps, s => Field(s, "run")?.Contains("release-notes gather", StringComparison.Ordinal) == true);
        var run = Field(notes, "run")!;
        const string tool = "dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll release-notes ";
        const string guard = "; if ($LASTEXITCODE) { exit $LASTEXITCODE }";
        var gather = tool + "gather --repository $env:REPOSITORY --commit $env:TESTED --snapshot out/app/notes.snapshot.json" + guard;
        var render = tool + "render --snapshot out/app/notes.snapshot.json --commit $env:TESTED --out out/app/notes.md" + guard;
        Assert.Contains(gather + "\n" + render, run);
        Assert.DoesNotContain("release-notes.ps1", string.Join("\n", steps.Select(s => Field(s, "run"))));
        Assert.Equal("pwsh", Field(notes, "shell"));
        Assert.Null(Field(notes, "continue-on-error"));
        var env = (YamlMappingNode)notes.Children[new YamlScalarNode("env")];
        Assert.Equal("${{ github.token }}", Field(env, "GH_TOKEN"));
        Assert.Equal("${{ github.repository }}", Field(env, "REPOSITORY"));
        Assert.Equal(workflow == "app-full.yml" ? "${{ needs.verify.outputs.tested }}" : "${{ inputs.release == 'train' && inputs.commit || github.sha }}", Field(env, "TESTED"));
        var pack = steps.FindIndex(s => Field(s, "run")?.Contains(" -ReleaseNotes out/app/notes.md", StringComparison.Ordinal) == true);
        Assert.True(pack >= steps.IndexOf(notes));
        if (pack == steps.IndexOf(notes))
            Assert.True(run.IndexOf(render, StringComparison.Ordinal) < run.IndexOf("./build/pack-app.ps1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("app-full.yml", "app")]
    [InlineData("app-full.yml", "sign")]
    [InlineData("ci.yml", "app-pack")]
    [InlineData("ci.yml", "sign")]
    public void The_native_tool_is_built_before_notes_with_the_same_signing_admission(string workflow, string job)
    {
        var steps = Steps(workflow, job);
        var build = steps.FindIndex(s => Field(s, "run")?.TrimEnd() == "dotnet build tools/AgentBridge.Quality -c Release");
        var notes = steps.FindIndex(s => Field(s, "run")?.Contains("release-notes gather", StringComparison.Ordinal) == true);
        Assert.True(build >= 0 && notes > build);
        Assert.Equal(workflow == "ci.yml" && job == "sign" ? "env.APP_SIGNING == 'true'" : null, Field(steps[build], "if"));
        Assert.Equal(Field(steps[build], "if"), Field(steps[notes], "if"));
        Assert.Null(Field(steps[build], "continue-on-error"));
        if (job == "sign")
            Assert.True(notes < steps.FindIndex(s => Field(s, "uses")?.StartsWith("azure/login@", StringComparison.Ordinal) == true));
    }

    [Fact]
    public void Every_train_publishes_with_main_heads_halts_even_without_a_commit()
    {
        var publish = Assert.Single(Steps("ci.yml", "publish"), s => Field(s, "run")?.Contains("publish-prerelease.ps1", StringComparison.Ordinal) == true);
        var env = (YamlMappingNode)publish.Children[new YamlScalarNode("env")];
        Assert.Equal("${{ inputs.release == 'train' }}", Field(env, "RELEASE_TRAIN"));
        Assert.Contains("if ($env:RELEASE_TRAIN -eq 'true') { Copy-Item main-head/ops/halts.json ops/halts.json -Force }", Field(publish, "run"));
    }

    // #9009: the attestation API rejects provenance naming a commit other than the run's own sha, so a train behind
    // main's head is attested by attest-train.yml dispatched on its release tag (whose sha is the train commit).
    [Fact]
    public void A_train_behind_head_dispatches_its_provenance_on_the_release_tag_and_its_SBOMs_still_attest()
    {
        var steps = Steps("ci.yml", "attest");
        Assert.DoesNotContain(steps, s => Field(s, "with")?.Contains("predicate-type", StringComparison.Ordinal) == true
            || Field(s, "run")?.Contains("provenance.json", StringComparison.Ordinal) == true);
        const string behind = "inputs.release == 'train' && inputs.commit && inputs.commit != github.sha";
        var provenance = Assert.Single(steps, s => Field(s, "name")?.Contains("provenance", StringComparison.Ordinal) == true && Field(s, "uses") is not null);
        Assert.Equal("${{ !(" + behind + ") }}", Field(provenance, "if"));
        var dispatch = Assert.Single(steps, s => Field(s, "run")?.Contains("gh workflow run attest-train.yml", StringComparison.Ordinal) == true);
        Assert.Equal("${{ !cancelled() && " + behind + " }}", Field(dispatch, "if"));
        Assert.Contains("--ref \"v$APP_VERSION\"", Field(dispatch, "run"));
        Assert.Contains("-f run-id=\"$GITHUB_RUN_ID\" -f commit=\"$COMMIT\" -f digests=\"$digests\"", Field(dispatch, "run"));
        Assert.Contains("digests=$(cd \"$RUNNER_TEMP/release\" && sha256sum -- */*)", Field(dispatch, "run"));
        // #9012: the dispatched run is found and waited on, so a tag run that fails or never starts reddens this job.
        Assert.Contains("gh run list -R \"$REPO\" -w attest-train.yml -e workflow_dispatch", Field(dispatch, "run"));
        // #9041: the run is the one this run dispatched, named by attest-train.yml's run-name; a tag older than that
        // run-name keeps the default title and falls back to the commit and time.
        Assert.Contains(".displayTitle == \\\"Attest train $COMMIT for run $GITHUB_RUN_ID\\\"", Field(dispatch, "run"));
        Assert.Contains(".displayTitle == \\\"Attest train provenance\\\" and .headSha == \\\"$COMMIT\\\"", Field(dispatch, "run"));
        var attestTrain = new YamlStream();
        attestTrain.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "attest-train.yml"))));
        Assert.Equal("Attest train ${{ inputs.commit }} for run ${{ inputs.run-id }}", Field((YamlMappingNode)attestTrain.Documents[0].RootNode, "run-name"));
        Assert.Contains("gh run watch \"$run\" -R \"$REPO\" --exit-status", Field(dispatch, "run"));
        Assert.NotNull(Field(dispatch, "timeout-minutes"));
        // Arm64's also skips when it was left out (#8412; Arm64PublishWorkflowTests), never when a step before failed.
        foreach (var sbom in steps.Where(s => Field(s, "name")?.Contains("SBOM", StringComparison.Ordinal) == true))
            Assert.StartsWith("${{ !cancelled() ", Field(sbom, "if"));
        Assert.Equal(2, steps.Count(s => Field(s, "name")?.Contains("SBOM", StringComparison.Ordinal) == true));
        var jobs = Jobs("ci.yml");
        var permissions = (YamlMappingNode)((YamlMappingNode)jobs.Children[new YamlScalarNode("attest")]).Children[new YamlScalarNode("permissions")];
        Assert.Equal("write", Field(permissions, "actions"));
    }

    // The tag's run holds only what attesting needs (no environment, no contents: write, so it cannot publish, upload or
    // re-tag), attests nothing unless every asset matches the train run's digests, and names that run and its commit.
    [Fact]
    public void The_train_attestation_checks_the_train_runs_digests_and_names_its_run_and_commit_with_nothing_but_attest_rights()
    {
        var job = (YamlMappingNode)Jobs("attest-train.yml").Children[new YamlScalarNode("attest")];
        Assert.False(job.Children.ContainsKey(new YamlScalarNode("environment")));
        var permissions = (YamlMappingNode)job.Children[new YamlScalarNode("permissions")];
        Assert.Equal(["contents:read", "actions:read", "id-token:write", "attestations:write"], permissions.Children.Select(p => $"{p.Key}:{p.Value}"));
        var text = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "attest-train.yml"));
        foreach (var write in new[] { "gh release upload", "gh release create", "gh release edit", "gh release delete", "git push", "git tag", "gh api -X", "--method" })
            Assert.DoesNotContain(write, text, StringComparison.Ordinal);
        var steps = Steps("attest-train.yml", "attest");
        var check = Field(steps[0], "run")!;
        Assert.Contains("[[ \"$COMMIT\" == \"$GITHUB_SHA\" ]]", check);
        Assert.Contains("[[ \"$GITHUB_REF\" =~ ^refs/tags/v([0-9]+\\.[0-9]+\\.[0-9]+)$ ]]", check);
        // #9012 item 2: the named run is CI's release of this commit. A train run's head is main's, not the commit, so its
        // run-name (ci.yml's `Release train <commit>`) is what names the commit.
        var named = Field(steps[1], "run")!;
        Assert.Contains("gh api \"repos/$REPO/actions/runs/$RUN_ID\"", named);
        Assert.Contains("\"$path\" == .github/workflows/ci.yml && \"$event\" == workflow_dispatch && \"$branch\" == main", named);
        Assert.Contains("\"$title\" == \"Release train $COMMIT\" || \"$title\" == \"Release critical $COMMIT\"", named);
        // #9041: another dispatch of the commit has the same name; only the run whose number made the tag's version built it.
        Assert.Contains("[[ \"0.1.$number\" == \"$VERSION\" ]]", named);
        Assert.Equal("${{ steps.check.outputs.version }}", Field((YamlMappingNode)steps[1].Children[new YamlScalarNode("env")], "VERSION"));
        var digests = steps.FindIndex(s => Field(s, "run")?.Contains("sha256sum --check --strict", StringComparison.Ordinal) == true);
        var download = steps.FindIndex(s => Field(s, "run")?.Contains("gh release download", StringComparison.Ordinal) == true);
        var digestRun = Field(steps[digests], "run")!;
        Assert.Contains("diff <(cut -c67- \"$sums\" | sort) <(printf '%s\\n' */* | sort)", digestRun);
        Assert.Equal("${{ inputs.digests }}", Field((YamlMappingNode)steps[digests].Children[new YamlScalarNode("env")], "DIGESTS"));
        var attests = steps.Select((s, i) => (s, i)).Where(p => Field(p.s, "uses")?.StartsWith("actions/attest@", StringComparison.Ordinal) == true).ToList();
        Assert.Equal(2, attests.Count);
        Assert.True(download < digests && attests.All(a => a.i > digests));
        Assert.Equal(["subject-path"], ((YamlMappingNode)attests[0].s.Children[new YamlScalarNode("with")]).Children.Keys.Select(k => k.ToString()));
        var train = (YamlMappingNode)attests[1].s.Children[new YamlScalarNode("with")];
        Assert.Equal("https://github.com/danswett/agent-bridge/attestations/train/v1", Field(train, "predicate-type"));
        var predicate = Field(Assert.Single(steps, s => Field(s, "run")?.Contains("train.json", StringComparison.Ordinal) == true), "run")!;
        Assert.Contains("train: {repository: \"\\($server)/\\($repo)\", commit: $commit, run: {id: $run,", predicate);
        Assert.DoesNotContain("${{", string.Join('\n', steps.Select(s => Field(s, "run") ?? "")));
    }

    static YamlMappingNode Jobs(string workflow)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", workflow))));
        return (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode).Children[new YamlScalarNode("jobs")];
    }

    static List<YamlMappingNode> Steps(string workflow, string job)
    {
        var selected = (YamlMappingNode)Jobs(workflow).Children[new YamlScalarNode(job)];
        return ((YamlSequenceNode)selected.Children[new YamlScalarNode("steps")]).Children.Cast<YamlMappingNode>().ToList();
    }

    static string? Field(YamlMappingNode node, string name) =>
        node.Children.TryGetValue(new YamlScalarNode(name), out var value) ? value.ToString() : null;
}
