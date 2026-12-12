using YamlDotNet.RepresentationModel;
using Xunit;

namespace AgentBridge.Quality.Tests;

// app-full.yml rebuilds its public installed self-test evidence with the native Quality command it builds first.
public sealed class AppFullDiagnosticsPinTests
{
    [Fact]
    public void AppFull_installer_rebuilds_public_self_test_evidence_with_the_built_native_command()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "app-full.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode).Children[new YamlScalarNode("jobs")];
        var steps = ((YamlSequenceNode)((YamlMappingNode)jobs.Children[new YamlScalarNode("app-installer")]).Children[new YamlScalarNode("steps")])
            .Children.Cast<YamlMappingNode>().ToList();
        static string Field(YamlMappingNode node, string key) => node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value.ToString() : "";
        var build = steps.FindIndex(s => Field(s, "run") == "dotnet build tools/AgentBridge.Quality -c Release");
        var staging = steps.FindIndex(s => Field(s, "id") == "installed-selftest-text");
        Assert.True(build >= 0 && staging > build);
        Assert.Equal("dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll stage-ci-diagnostics --kind selftest"
            + " --results \"$env:RUNNER_TEMP/selftest/installed\" --out \"$env:RUNNER_TEMP/public-installed-selftest\"", Field(steps[staging], "run"));
    }
}
