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

    static List<YamlMappingNode> Steps(string workflow, string job)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", workflow))));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode).Children[new YamlScalarNode("jobs")];
        var selected = (YamlMappingNode)jobs.Children[new YamlScalarNode(job)];
        return ((YamlSequenceNode)selected.Children[new YamlScalarNode("steps")]).Children.Cast<YamlMappingNode>().ToList();
    }

    static string? Field(YamlMappingNode node, string name) =>
        node.Children.TryGetValue(new YamlScalarNode(name), out var value) ? value.ToString() : null;
}
