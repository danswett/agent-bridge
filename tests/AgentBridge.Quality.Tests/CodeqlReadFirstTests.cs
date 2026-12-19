using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// A pull request's CodeQL waits for the head's first read (codeql.yml, codeql-after-read.yml): the
// deferral and its re-run must name the same receipts merge-rule reads, or a read never re-runs it.
public class CodeqlReadFirstTests
{
    static readonly string Root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);

    static YamlMappingNode Workflow(string file)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(Root, ".github", "workflows", file))));
        return (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    static string[] ReceiptContexts()
    {
        var config = MergeRuleConfig.Load(Path.Combine(Root, "quality", "merge-rule.yml"));
        return [config.IndependentReview.Context, config.CopilotWaiver.SecondReview];
    }

    [Fact]
    public void Only_a_success_receipt_starts_the_re_run()
    {
        var rerun = (YamlMappingNode)((YamlMappingNode)Workflow("codeql-after-read.yml")["jobs"])["rerun"];
        var condition = rerun["if"].ToString();
        bool Runs(string context, string state) => MergeRuleTests.IfExpression.Evaluate(condition,
            new Dictionary<string, string?> { ["github.event.context"] = context, ["github.event.state"] = state });

        foreach (var context in ReceiptContexts())
        {
            Assert.True(Runs(context, "success"), context);
            Assert.False(Runs(context, "failure"), context);
            Assert.False(Runs(context, "pending"), context);
        }
        Assert.False(Runs("merge-rule", "success"));
        Assert.False(Runs("quality-gate", "success"));
    }

    [Fact]
    public void The_deferral_looks_for_the_same_receipts_and_never_passes_a_deferred_head()
    {
        var languages = (YamlMappingNode)((YamlMappingNode)Workflow("codeql.yml")["jobs"])["languages"];
        var script = ((YamlMappingNode)((YamlSequenceNode)languages["steps"])[0])["run"].ToString();
        foreach (var context in ReceiptContexts())
            Assert.Contains($".context == \"{context}\"", script, StringComparison.Ordinal);

        // Deferred means cancelled (or, failing that, failed): never an empty language list, which would
        // skip analyze and leave CodeQL green on a head nothing analysed.
        var deferral = script[script.IndexOf("if [ \"$reads\" -eq 0 ]", StringComparison.Ordinal)..];
        deferral = deferral[..deferral.IndexOf("\n  fi", StringComparison.Ordinal)];
        Assert.Contains("gh run cancel \"$GITHUB_RUN_ID\"", deferral, StringComparison.Ordinal);
        Assert.Contains("exit 1", deferral, StringComparison.Ordinal);
        Assert.DoesNotContain("GITHUB_OUTPUT", deferral, StringComparison.Ordinal);
        Assert.Equal("write", ((YamlMappingNode)languages["permissions"])["actions"].ToString());
    }
}
