using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class MergeRuleSweepTimeoutTests
{
    // Run 51076699086: a hosted sweep over ~564 open pull requests hit evaluate's flat 10-minute bound and
    // was cancelled part-way. A scoped judge keeps the short bound (it holds a head's lock); a sweep gets 30.
    [Fact]
    public void Sweeps_get_a_longer_bound_than_scoped_judges_by_the_same_test_that_names_them()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(
            ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode).Children["jobs"];
        var evaluate = (YamlMappingNode)jobs.Children["evaluate"];
        var name = Normalize(evaluate.Children["name"].ToString());
        var timeout = Normalize(evaluate.Children["timeout-minutes"].ToString());

        const string scopedName = "&& 'merge-rule-scoped-v1' || 'merge-rule-sweep-v1' }}";
        Assert.EndsWith(scopedName, name);
        var predicate = name[..^scopedName.Length];
        Assert.Equal(predicate + "&& 10 || 30 }}", timeout);
    }

    private static string Normalize(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
