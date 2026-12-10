using System.Xml.Linq;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

/// <summary>
/// stale-pwa.yml (#4369 Fix 3, Part of #4104): the scheduled check that turns a PWA site left behind main into a RED run. It must be what it says: read-only (two GETs,
/// no secrets, no write token), scheduled and by hand only, run the native stale-pwa command on what it read, and never swallow a build or decision failure.
/// </summary>
public class StalePwaWorkflowTests
{
    const string File = ".github/workflows/stale-pwa.yml";

    static string Raw => System.IO.File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), File));

    static YamlMappingNode Workflow()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(Raw));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    static string Scalar(YamlNode node, string key) => ((YamlScalarNode)((YamlMappingNode)node)[key]).Value!;

    static List<YamlMappingNode> Steps() => ((YamlSequenceNode)((YamlMappingNode)((YamlMappingNode)Workflow()["jobs"])["check"])["steps"]).Children.OfType<YamlMappingNode>().ToList();

    [Fact]
    public void It_runs_on_a_schedule_and_by_hand_only_with_read_only_permissions_and_one_job()
    {
        var workflow = Workflow();

        Assert.Equal(["schedule", "workflow_dispatch"], ((YamlMappingNode)workflow["on"]).Children.Keys.Select(k => k.ToString()).Order(StringComparer.Ordinal));
        Assert.Equal(["contents"], ((YamlMappingNode)workflow["permissions"]).Children.Keys.Select(k => k.ToString()));
        Assert.Equal("read", Scalar(workflow["permissions"], "contents"));
        Assert.Equal(["check"], ((YamlMappingNode)workflow["jobs"]).Children.Keys.Select(k => k.ToString()));
        // a day is the limit, so a check at least every six hours notices within a quarter of it; and it is not so often that it floods the API
        var cron = Scalar(((YamlSequenceNode)((YamlMappingNode)workflow["on"])["schedule"]).Children[0], "cron");
        Assert.Matches(@"^\d+ \*/([1-6]) \* \* \*$", cron);
    }

    [Fact]
    public void Its_two_reads_are_GETs_with_no_secret_and_a_failed_read_leaves_no_file_for_the_script_to_fail_closed_on()
    {
        var read = Steps().Single(s => s.Children.ContainsKey("run") && Scalar(s, "run").Contains("curl", StringComparison.Ordinal));
        var script = Scalar(read, "run");

        Assert.Contains("https://app.slipgates.com/config.js", script, StringComparison.Ordinal);
        Assert.Contains("commits?sha=main&path=pwa&per_page=1", script, StringComparison.Ordinal);
        var commands = script.Split('\n').Where(l => l.StartsWith("curl ", StringComparison.Ordinal) || l.StartsWith("gh api ", StringComparison.Ordinal)).Select(l => l.Split("||")[0]).ToList();
        Assert.Equal(2, commands.Count);
        foreach (var write in new[] { " -X ", "--request", "--data", " -d ", " -F ", " -f ", "--method", "--input", "--form" })
            Assert.All(commands, c => Assert.DoesNotContain(write, c, StringComparison.Ordinal));
        Assert.DoesNotContain("secrets.", Raw, StringComparison.Ordinal);
        Assert.Equal(2, script.Split("|| rm -f", StringSplitOptions.None).Length - 1);
        Assert.Equal("${{ github.token }}", Scalar(read["env"], "GH_TOKEN"));
        Assert.False(read.Children.ContainsKey("continue-on-error"));
    }

    [Fact]
    public void It_runs_the_decision_on_what_it_read_and_nothing_can_swallow_its_failure()
    {
        var steps = Steps();
        var decide = steps[^1];

        Assert.Equal("dotnet run --no-build --project tools/AgentBridge.Quality -c Release -- stale-pwa --config-path \"$env:RUNNER_TEMP/config.js\" --newest-path \"$env:RUNNER_TEMP/newest.json\"", Scalar(decide, "run"));
        var build = steps.Single(s => s.Children.ContainsKey("name") && Scalar(s, "name") == "Build native quality tool");
        Assert.Equal("bash", Scalar(build, "shell"));
        Assert.Equal("git sparse-checkout add tools/AgentBridge.Quality\ndotnet build tools/AgentBridge.Quality -c Release\n", Scalar(build, "run"));
        Assert.True(steps.IndexOf(build) < steps.IndexOf(decide));
        Assert.False(build.Children.ContainsKey("if"));
        Assert.All(steps, s => Assert.False(s.Children.ContainsKey("continue-on-error")));
        Assert.DoesNotContain("|| true", Raw, StringComparison.Ordinal);
        var checkout = steps.Single(s => s.Children.ContainsKey("uses") && Scalar(s, "uses").StartsWith("actions/checkout@", StringComparison.Ordinal));
        Assert.Equal("false", Scalar(checkout["with"], "persist-credentials"));
        Assert.False(((YamlMappingNode)checkout["with"]).Children.ContainsKey("ref"));
    }

    // The csproj compiles src/AgentBridge.Transport/ProfileFolders.cs, which the first sparse checkout left out, so every scheduled run failed to build before it read
    // anything (#5128 review). Any file the project pulls in from outside its own folder must sit under a checked-out cone.
    [Fact]
    [Trait("Category", "Process")]
    public void Its_sparse_checkout_holds_every_file_the_quality_tool_project_builds_from()
    {
        var steps = Steps();
        var checkout = steps.Single(s => s.Children.ContainsKey("uses") && Scalar(s, "uses").StartsWith("actions/checkout@", StringComparison.Ordinal));
        var build = steps.Single(s => s.Children.ContainsKey("name") && Scalar(s, "name") == "Build native quality tool");
        var cones = Scalar(checkout["with"], "sparse-checkout").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(Scalar(build, "run").Split('\n').Where(l => l.StartsWith("git sparse-checkout add ", StringComparison.Ordinal))
                .SelectMany(l => l["git sparse-checkout add ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .Select(c => c.TrimEnd('/') + "/")
            .ToList();

        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var project = Path.Combine(root, "tools", "AgentBridge.Quality");
        AssertProjectInputsAreCheckedOut(XDocument.Load(Path.Combine(project, "AgentBridge.Quality.csproj")), root, project, cones);
    }

    [Theory]
    [InlineData("Include")]
    [InlineData("Update")]
    public void It_rejects_an_external_project_item_missing_from_the_sparse_checkout(string attribute)
    {
        var root = Path.GetFullPath("sparse-checkout-root");
        var project = Path.Combine(root, "tools", "AgentBridge.Quality");
        var document = XDocument.Parse($"""<Project><ItemGroup><Compile {attribute}="..\..\src\Outside.cs" /></ItemGroup></Project>""");

        AssertProjectInputsAreCheckedOut(document, root, project, ["tools/AgentBridge.Quality/", "src/"]);
        var error = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            AssertProjectInputsAreCheckedOut(document, root, project, ["tools/AgentBridge.Quality/"]));
        Assert.Contains("src/Outside.cs is outside the sparse checkout", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void It_rejects_a_project_without_any_cross_folder_input()
    {
        var root = Path.GetFullPath("sparse-checkout-root");
        var project = Path.Combine(root, "tools", "AgentBridge.Quality");
        var document = XDocument.Parse("""<Project><ItemGroup><Compile Include="Local.cs" /></ItemGroup></Project>""");

        var error = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            AssertProjectInputsAreCheckedOut(document, root, project, ["tools/AgentBridge.Quality/"]));
        Assert.Contains("no item outside the project", error.Message, StringComparison.Ordinal);
    }

    static void AssertProjectInputsAreCheckedOut(XDocument document, string root, string project, IReadOnlyList<string> cones)
    {
        var projectPrefix = Path.GetRelativePath(root, project).Replace('\\', '/') + "/";
        var files = document.Descendants()
            .Where(e => e.Name.LocalName is "Compile" or "EmbeddedResource" or "Content" or "None" or "ProjectReference")
            .Select(e => (string?)e.Attribute("Include") ?? (string?)e.Attribute("Update")).OfType<string>()
            .Select(i => Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(project, i.Replace('\\', Path.DirectorySeparatorChar)))).Replace('\\', '/'))
            .Append(projectPrefix + "AgentBridge.Quality.csproj")
            .ToList();

        Assert.True(files.Any(f => !f.StartsWith(projectPrefix, StringComparison.Ordinal)), "the csproj read found no item outside the project itself");
        Assert.All(files, f => Assert.True(cones.Any(c => f.StartsWith(c, StringComparison.Ordinal)), $"{f} is outside the sparse checkout ({string.Join(", ", cones)})"));
    }
}
