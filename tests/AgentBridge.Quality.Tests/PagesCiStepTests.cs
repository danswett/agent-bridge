using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

// quality/test-pages-workflow.ps1 runs ci.yml's Pages step offline by cutting its script out up to the next step (#6331 R6). As the
// last step of its job, the cut would run into the next job and its ${{ }} expressions, and the script would not parse.
public sealed class PagesCiStepTests
{
    const string Name = "The Pages deploy waits for green main CI and checks the live site";

    [Fact]
    public void The_Pages_step_the_offline_suite_extracts_is_followed_by_another_step_of_its_own_job()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var ci = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));
        var script = File.ReadAllText(Path.Combine(root, "quality", "test-pages-workflow.ps1"));
        var pattern = Assert.Single(Regex.Matches(script, @"\[regex\]::Match\(\$ci, '([^']+)'\)").Select(m => m.Groups[1].Value));

        var block = Regex.Match(ci, pattern);
        Assert.True(block.Success);
        Assert.Equal(["pwsh -NoProfile -File quality/test-pages-workflow.ps1", "if ($LASTEXITCODE -ne 0) { exit 1 }"],
            block.Groups[1].Value.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));

        var stream = new YamlStream();
        stream.Load(new StringReader(ci));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
        var (job, steps) = Assert.Single(jobs.Children
            .Where(j => ((YamlMappingNode)j.Value).Children.ContainsKey(new YamlScalarNode("steps")))
            .Select(j => (Id: j.Key.ToString(),
                Steps: ((YamlSequenceNode)((YamlMappingNode)j.Value)["steps"]).Children.Select(s => ((YamlMappingNode)s).Children
                    .TryGetValue(new YamlScalarNode("name"), out var n) ? n.ToString() : "").ToList())),
            j => j.Steps.Contains(Name));
        Assert.Equal("light-dotnet", job);
        Assert.True(steps.IndexOf(Name) < steps.Count - 1, "the Pages step must not be the last step of its job");
    }
}
