using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public class PlaywrightBrowserCacheTests
{
    static string Root => ChangedFiles.RepoRoot(AppContext.BaseDirectory);

    static YamlMappingNode Load(string file)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(Root, ".github", "workflows", file))));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    static YamlMappingNode Job(string file, string job) => (YamlMappingNode)((YamlMappingNode)Load(file)["jobs"])[job];
    static List<YamlMappingNode> Steps(string file, string job) => ((YamlSequenceNode)Job(file, job)["steps"]).Children.OfType<YamlMappingNode>().ToList();
    static string Value(YamlMappingNode node, string key) => ((YamlScalarNode)node[key]).Value!;
    static string Expression(YamlMappingNode step) => Value(step, "if").Replace("${{", "", StringComparison.Ordinal).Replace("}}", "", StringComparison.Ordinal).Trim();
    static YamlMappingNode Restore(string file, string job) => Steps(file, job).Single(s => s.Children.ContainsKey("id") && Value(s, "id") == "browsers");

    [Fact]
    public void Only_main_pushes_seed_the_exact_bundle_every_FULL_consumer_restores()
    {
        const string file = "playwright-browser-cache.yml";
        var workflow = Load(file);
        var on = (YamlMappingNode)workflow["on"];
        Assert.Equal(["push"], on.Children.Keys.Select(k => k.ToString()));
        var push = (YamlMappingNode)on["push"];
        Assert.Equal(["main"], ((YamlSequenceNode)push["branches"]).Children.Select(b => b.ToString()));
        var key = Value((YamlMappingNode)Restore(file, "browsers")["with"], "key");
        Assert.Contains("${{ runner.os }}", key, StringComparison.Ordinal);
        Assert.Contains("${{ runner.arch }}", key, StringComparison.Ordinal);
        foreach (var consumer in new[] { "pwa", "spikes/s2-noise-interop", "spikes/s4-relay" })
        {
            Assert.Contains($"'{consumer}/package-lock.json'", key, StringComparison.Ordinal);
            Assert.Contains($"{consumer}/package-lock.json", ((YamlSequenceNode)push["paths"]).Children.Select(p => p.ToString()));
            var install = Steps(file, "browsers").Single(s => s.Children.ContainsKey("run"));
            Assert.Contains($"npm ci --prefix {consumer}", Value(install, "run"), StringComparison.Ordinal);
            Assert.Contains($"(cd {consumer} && npx playwright install chromium webkit)", Value(install, "run"), StringComparison.Ordinal);
        }
        foreach (var restore in new[] { Restore(file, "browsers") }.Concat(new[] { "spikes-linux", "pwa-e2e", "pwa-ui" }.Select(j => Restore("full.yml", j))))
        {
            var with = (YamlMappingNode)restore["with"];
            Assert.Equal(key, Value(with, "key"));
            Assert.Equal("~/.cache/ms-playwright", Value(with, "path"));
            Assert.False(with.Children.ContainsKey("restore-keys"));
            Assert.StartsWith("actions/cache/restore@", Value(restore, "uses"), StringComparison.Ordinal);
        }
        var save = Steps(file, "browsers").Single(s => s.Children.ContainsKey("uses") && Value(s, "uses").StartsWith("actions/cache/save@", StringComparison.Ordinal));
        Assert.Equal("${{ steps.browsers.outputs.cache-primary-key }}", Value((YamlMappingNode)save["with"], "key"));
        Assert.Equal("~/.cache/ms-playwright", Value((YamlMappingNode)save["with"], "path"));
        Assert.Empty(CachePolicy.Violations(File.ReadAllText(Path.Combine(Root, ".github", "workflows", file))));
    }

    [Theory]
    [InlineData("push", "refs/heads/main", "false", true)]
    [InlineData("push", "refs/heads/main", "", true)]
    [InlineData("push", "refs/heads/main", "true", false)]
    [InlineData("push", "refs/heads/topic", "false", false)]
    [InlineData("pull_request", "refs/heads/main", "false", false)]
    [InlineData("workflow_dispatch", "refs/heads/main", "false", false)]
    [InlineData("workflow_run", "refs/heads/main", "false", false)]
    public void A_cache_save_requires_a_main_push_and_a_miss(string eventName, string branch, string hit, bool saves)
    {
        var save = Steps("playwright-browser-cache.yml", "browsers").Single(s => s.Children.ContainsKey("uses") && Value(s, "uses").StartsWith("actions/cache/save@", StringComparison.Ordinal));
        Assert.Equal(saves, MergeRuleTests.IfExpression.Value(Expression(save), new Dictionary<string, string?>
        {
            ["github.event_name"] = eventName,
            ["github.ref"] = branch,
            ["steps.browsers.outputs.cache-hit"] = hit,
        }));
    }

    [Theory]
    [InlineData("true", false)]
    [InlineData("false", true)]
    [InlineData("", true)]
    public void Exact_hits_skip_browser_downloads_but_misses_install_and_system_packages_always_run(string hit, bool installs)
    {
        foreach (var (file, job) in new[] { ("playwright-browser-cache.yml", "browsers"), ("full.yml", "spikes-linux"), ("full.yml", "pwa-e2e"), ("full.yml", "pwa-ui") })
        {
            var steps = Steps(file, job);
            var install = steps.Single(s => s.Children.ContainsKey("run") && Value(s, "run").Contains("npx playwright install", StringComparison.Ordinal));
            Assert.Equal(installs, MergeRuleTests.IfExpression.Value(Expression(install), new Dictionary<string, string?>
            {
                ["steps.browsers.outputs.cache-hit"] = hit,
            }));
            if (file == "full.yml")
            {
                var packages = steps.Where(s => s.Children.ContainsKey("uses") && Value(s, "uses") == "./.github/actions/playwright-system-packages").ToList();
                Assert.NotEmpty(packages);
                Assert.All(packages, s => Assert.False(s.Children.ContainsKey("if")));
                Assert.True(steps.IndexOf(install) > packages.Max(s => steps.IndexOf(s)));
            }
        }
    }
}
