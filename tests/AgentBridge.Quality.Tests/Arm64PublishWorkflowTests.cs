using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// #8412: a failed Arm64 installed self-test keeps Arm64 out of the release, never x64.
public sealed class Arm64PublishWorkflowTests
{
    const string Ok = "needs.publish-gate.outputs.arm64 == 'ok'";

    [Fact]
    public void Publish_gate_reads_Arm64s_installer_verdict_by_its_job_name()
    {
        var gate = Job("publish-gate");
        var outputs = (YamlMappingNode)gate.Children[new YamlScalarNode("outputs")];
        Assert.Equal("${{ steps.arm64.outputs.arm64 }}", Field(outputs, "arm64"));
        Assert.Equal("${{ steps.arm64.outputs.reason }}", Field(outputs, "arm64-reason"));
        var step = Assert.Single(Steps(gate), s => Field(s, "id") == "arm64");
        Assert.Null(Field(step, "continue-on-error"));
        var run = Field(step, "run")!;
        var matrix = Field(Job("app-installer"), "name")!.Replace("${{ matrix.runtime }}", "win-arm64", StringComparison.Ordinal);
        Assert.Contains($"select(.name == \"{matrix}\")", run);
        Assert.Contains("success|skipped) echo \"arm64=ok\"", run);
        Assert.Contains("echo \"arm64=failed\"; echo \"reason=$reason\"", run);
        Assert.DoesNotContain("${{", run);
    }

    [Fact]
    public void Publish_leaves_Arm64_out_through_the_environment_and_keeps_it_with_signing()
    {
        var steps = Steps(Job("publish"));
        var download = Assert.Single(steps, s => Field(s, "uses")?.StartsWith("actions/download-artifact@", StringComparison.Ordinal) == true
            && Field((YamlMappingNode)s.Children[new YamlScalarNode("with")], "path") == "out/app-arm64/releases");
        Assert.Equal(Ok, Field(download, "if"));
        var publish = Assert.Single(steps, s => Field(s, "id") == "publish");
        var env = (YamlMappingNode)publish.Children[new YamlScalarNode("env")];
        Assert.Equal("${{ needs.publish-gate.outputs.arm64-reason }}", Field(env, "ARM64_REASON"));
        var run = Field(publish, "run")!;
        var omit = run.IndexOf("$sign.Omit = 'win-arm64'; $sign.OmitReason = $env:ARM64_REASON", StringComparison.Ordinal);
        Assert.True(omit > run.IndexOf("$sign = @{ RequireSignature", StringComparison.Ordinal));
        Assert.Contains("-ReleasesDir $dirs ", run);
    }

    [Fact]
    public void Attest_skips_Arm64_when_it_was_left_out()
    {
        var attest = Job("attest");
        Assert.Contains("publish-gate", ((YamlSequenceNode)attest.Children[new YamlScalarNode("needs")]).Children.Select(n => n.ToString()));
        var steps = Steps(attest);
        // !cancelled(): the SBOMs still attest when the train's provenance dispatch fails (#9009).
        Assert.Equal("${{ !cancelled() && " + Ok + " }}", Field(Assert.Single(steps, s => Field(s, "name") == "Attest the Arm64 packages' SBOM"), "if"));
        var download = Field(Assert.Single(steps, s => Field(s, "name") == "Download the packages publish uploaded"), "run")!;
        Assert.True(download.IndexOf("if [ \"$ARM64\" = ok ]", StringComparison.Ordinal) < download.IndexOf("release/win-arm64", StringComparison.Ordinal));
    }

    static YamlMappingNode Job(string job)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode).Children[new YamlScalarNode("jobs")];
        return (YamlMappingNode)jobs.Children[new YamlScalarNode(job)];
    }

    static List<YamlMappingNode> Steps(YamlMappingNode job) =>
        ((YamlSequenceNode)job.Children[new YamlScalarNode("steps")]).Children.Cast<YamlMappingNode>().ToList();

    static string? Field(YamlMappingNode node, string name) =>
        node.Children.TryGetValue(new YamlScalarNode(name), out var value) ? value.ToString() : null;
}
