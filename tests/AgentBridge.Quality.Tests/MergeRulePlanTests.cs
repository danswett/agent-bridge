using System.Text.Json;

namespace AgentBridge.Quality.Tests;

// The publication barrier's plan slice: verdicts for (head, main generation), and nothing written to GitHub.
public partial class MergeRuleTests
{
    [Fact]
    public void A_plan_judges_every_open_head_against_its_generation_and_writes_nothing()
    {
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, number: 7, labels: ["hold"]);
        var github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b });
        var config = WriteConfig();
        var plan = Path.Combine(Path.GetTempPath(), $"plan-{Guid.NewGuid():N}.json");
        try
        {
            var output = new StringWriter();
            // No checkpoint for this generation yet, so no manifest: the plan says why, and still posts nothing.
            Assert.Equal(1, MergeRuleCommand.Run(["--all", "--plan", plan, "--config", config], output, github, OnMain,
                variable: name => name switch { "GITHUB_RUN_ID" => "4242", "GITHUB_RUN_ATTEMPT" => "1", _ => null }));
            Assert.Empty(github.Posted);
            Assert.Empty(github.Checkpoints);
            using var doc = JsonDocument.Parse(File.ReadAllText(plan));
            var root = doc.RootElement;
            var generation = root.GetProperty("Generation").GetString()!;
            Assert.Equal(64, generation.Length);
            var verdicts = root.GetProperty("Verdicts").EnumerateArray().ToDictionary(v => v.GetProperty("Head").GetString()!);
            Assert.Equal("success", verdicts[Head].GetProperty("State").GetString());
            Assert.Equal("failure", verdicts[Older].GetProperty("State").GetString());
            Assert.All(verdicts.Values, v => Assert.Equal(generation, v.GetProperty("Generation").GetString()));
            Assert.Equal(JsonValueKind.Null, root.GetProperty("Manifest").ValueKind);
            Assert.Contains("checkpoint", root.GetProperty("NotPlannable").GetString(), StringComparison.Ordinal);
            Assert.Contains("nothing posted", output.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(config); File.Delete(plan); }
    }

    // Once the generation's authorized checkpoint exists, the plan carries the manifest the publishers join on: this
    // generation, this checkpoint's durable status ID, the complete membership and every head, and this run's identity.
    [Fact]
    public void A_plan_carries_the_manifest_once_its_generations_checkpoint_is_identifiable()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head));
        var config = WriteConfig();
        var plan = Path.Combine(Path.GetTempPath(), $"plan-{Guid.NewGuid():N}.json");
        try
        {
            Assert.Equal(0, MergeRuleCommand.Run(["--all", "--coalesce", "--force-sweep", "--post", "--config", config], new StringWriter(), github, OnMain));
            var posted = github.Posted.Count;
            var checkpoints = github.Checkpoints.Count;
            Assert.Equal(0, MergeRuleCommand.Run(["--all", "--plan", plan, "--config", config], new StringWriter(), github, OnMain,
                variable: name => name switch { "GITHUB_RUN_ID" => "4242", "GITHUB_RUN_ATTEMPT" => "2", _ => null }));
            Assert.Equal(posted, github.Posted.Count);
            Assert.Equal(checkpoints, github.Checkpoints.Count);
            using var doc = JsonDocument.Parse(File.ReadAllText(plan));
            var manifest = doc.RootElement.GetProperty("Manifest");
            Assert.Equal(doc.RootElement.GetProperty("Generation").GetString(), manifest.GetProperty("Source").GetProperty("Generation").GetString());
            Assert.Equal(MainCommit, manifest.GetProperty("Source").GetProperty("MainCommit").GetString());
            Assert.Equal(4242, manifest.GetProperty("Source").GetProperty("RunId").GetInt64());
            Assert.True(manifest.GetProperty("Checkpoint").GetProperty("Id").GetInt64() >= 1000);
            Assert.Equal([Head], manifest.GetProperty("Heads").EnumerateArray().Select(h => h.GetString()));
        }
        finally { File.Delete(config); File.Delete(plan); }
    }

    // A list that holds fewer pull requests than GitHub says are open proves nothing: no manifest, and a failing exit.
    [Fact]
    public void A_plan_with_fewer_listed_than_open_pull_requests_has_no_manifest()
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head)) { OpenTotal = 2 };
        var config = WriteConfig();
        var plan = Path.Combine(Path.GetTempPath(), $"plan-{Guid.NewGuid():N}.json");
        try
        {
            // The generation's checkpoint, so only the short list stands between this plan and a manifest.
            MergeRuleCommand.Run(["--all", "--coalesce", "--force-sweep", "--post", "--config", config], new StringWriter(), github, OnMain);
            Assert.Equal(1, MergeRuleCommand.Run(["--all", "--plan", plan, "--config", config], new StringWriter(), github, OnMain,
                variable: name => name switch { "GITHUB_RUN_ID" => "4242", "GITHUB_RUN_ATTEMPT" => "1", _ => null }));
            using var doc = JsonDocument.Parse(File.ReadAllText(plan));
            Assert.False(doc.RootElement.GetProperty("Complete").GetBoolean());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("Manifest").ValueKind);
        }
        finally { File.Delete(config); File.Delete(plan); }
    }

    [Theory]
    [InlineData("--sha")]
    [InlineData("--post")]
    public void A_plan_is_for_every_open_head_and_never_posts(string flag)
    {
        var config = WriteConfig();
        try
        {
            string[] args = flag == "--sha" ? ["--sha", Head, "--plan", "p.json", "--config", config] : ["--all", "--post", "--plan", "p.json", "--config", config];
            Assert.Contains("--plan judges every open head", Assert.Throws<ArgumentException>(() =>
                MergeRuleCommand.Run(args, new StringWriter(), new FakeGitHub(GraphQLPullRequest(Head)), OnMain)).Message, StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }
}
