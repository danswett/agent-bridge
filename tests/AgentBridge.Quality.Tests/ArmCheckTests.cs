using System.Text.Json.Nodes;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class ArmCheckTests : IDisposable
{
    const string Head = "1111111111111111111111111111111111111111";
    static readonly string Root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    readonly string directory = Directory.CreateTempSubdirectory("arm-check-").FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    (int Exit, string Output) Run(Action<JsonNode> change)
    {
        var pr = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "tests", "AgentBridge.Quality.Tests", "Fixtures", "arm-check-clear.json")))!;
        change(pr);
        var path = Path.Combine(directory, "pr.json");
        File.WriteAllText(path, pr.ToJsonString());
        using var output = new StringWriter();
        return (Program.Run(["arm-check", "--pr-json", path, "--repo", Root], output), output.ToString());
    }

    static JsonNode Status(JsonNode pr, string context) =>
        pr["commits"]!["nodes"]![0]!["commit"]!["status"]!["contexts"]!.AsArray().First(s => (string?)s!["context"] == context)!;

    static void SetFile(JsonNode pr, string path, int additions, int deletions = 0, string change = "MODIFIED", string? previous = null) =>
        pr["files"]!["nodes"]![0] = new JsonObject { ["path"] = path, ["additions"] = additions, ["deletions"] = deletions, ["changeType"] = change, ["previousPath"] = previous };

    static void No(string reason, (int Exit, string Output) result)
    {
        Assert.Equal(1, result.Exit);
        Assert.Contains($"arm: no reason={reason}", result.Output, StringComparison.Ordinal);
    }

    // Part 1 of 2 refuses every pull request (guards 1, 2, 4 and 7 aren't enforced yet), so passing every guard it
    // enforces shows as that refusal alone, naming the exact head (guard 6).
    static void Clear((int Exit, string Output) result) => Assert.Equal(
        (1, $"arm: no reason=incomplete-guards head={Head}: guards 1, 2, 4 and 7 are not yet enforced"), (result.Exit, result.Output.Trim()));

    [Fact]
    public void A_clear_pull_request_passes_every_guard_naming_its_exact_head() => Clear(Run(_ => { }));

    [Theory]
    [InlineData("state", "not-open")]
    [InlineData("draft", "draft")]
    [InlineData("fork", "fork")]
    [InlineData("base", "base")]
    [InlineData("merge-rule-red", "merge-rule")]
    [InlineData("merge-rule-poster", "merge-rule")]
    [InlineData("quality-gate-red", "required-check")]
    [InlineData("quality-gate-missing", "required-check")]
    [InlineData("head-moved", "merge-rule")]
    [InlineData("quality-gate-other-app", "required-check")]
    [InlineData("quality-gate-classic-status", "required-check")]
    public void Guard0_only_an_open_ready_same_repo_main_PR_with_green_required_statuses_on_the_head_arms(string change, string reason) =>
        No(reason, Run(pr =>
        {
            var suite = pr["commits"]!["nodes"]![0]!["commit"]!["checkSuites"]!["nodes"]![0]!;
            switch (change)
            {
                case "state": pr["state"] = "CLOSED"; break;
                case "draft": pr["isDraft"] = true; break;
                case "fork": pr["isCrossRepository"] = true; break;
                case "base": pr["baseRefName"] = "release"; break;
                case "merge-rule-red": Status(pr, "merge-rule")["state"] = "FAILURE"; break;
                case "merge-rule-poster": Status(pr, "merge-rule")["creator"]!["login"] = "danswett"; break;
                case "quality-gate-red": suite["checkRuns"]!["nodes"]![0]!["conclusion"] = "FAILURE"; break;
                case "quality-gate-missing": suite["checkRuns"]!["nodes"]![0]!["name"] = "other"; break;
                case "head-moved": pr["headRefOid"] = new string('2', 40); break;
                case "quality-gate-other-app": suite["app"]!["databaseId"] = 999; break;
                default:
                    suite["checkRuns"]!["nodes"]![0]!["name"] = "other";
                    Status(pr, "merge-rule").Parent!.AsArray().Add(JsonNode.Parse(
                        """{"context":"quality-gate","state":"SUCCESS","description":"","createdAt":"2026-12-11T10:00:00Z","creator":{"login":"danswett"}}"""));
                    break;
            }
        }));

    [Theory]
    [InlineData("ADDED", 10, 0, 1)]
    [InlineData("MODIFIED", 3, 5, 1)]
    [InlineData("MODIFIED", 0, 40, 0)]
    [InlineData("RENAMED", 0, 0, 1, "tools/Fleet/Thing.txt")]
    [InlineData("RENAMED", 0, 0, 0, "tools/Fleet/Old.ps1")]
    public void Guard3_a_new_ps1_file_or_added_ps1_lines_refuse_but_deletion_only_edits_arm(string change, int additions, int deletions, int exit, string? previous = null)
    {
        var result = Run(pr => SetFile(pr, "tools/Fleet/Thing.PS1", additions, deletions, change, previous));
        if (exit == 1) No("ps1", result);
        else Clear(result);
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("DO-NOT-MERGE")]
    public void Guard5_a_hold_label_from_merge_rule_refuses(string label) =>
        No("hold", Run(pr => pr["labels"] = JsonNode.Parse($$"""{"totalCount":1,"nodes":[{"name":"{{label}}"}]}""")));

    [Theory]
    [InlineData("files")]
    [InlineData("closingIssuesReferences")]
    [InlineData("isCrossRepository")]
    [InlineData("reviewThreads")]
    public void Missing_data_fails_closed(string field) =>
        No("incomplete", Run(pr => pr.AsObject().Remove(field)));

    [Theory]
    [InlineData("files")]
    [InlineData("labels")]
    [InlineData("reviewThreads")]
    [InlineData("closingIssuesReferences")]
    [InlineData("checkSuites")]
    [InlineData("checkRuns")]
    [InlineData("first-comment")]
    [InlineData("rename-previous")]
    public void Completeness_a_collection_without_its_full_totalCount_or_a_thread_without_its_first_comment_refuses(string what) =>
        No("incomplete", Run(pr =>
        {
            var suites = pr["commits"]!["nodes"]![0]!["commit"]!["checkSuites"]!;
            switch (what)
            {
                case "checkSuites": suites.AsObject().Remove("totalCount"); break;
                case "checkRuns": suites["nodes"]![0]!["checkRuns"]!["totalCount"] = 2; break;
                case "first-comment": pr["reviewThreads"] = JsonNode.Parse("""{"totalCount":1,"nodes":[{"isResolved":false,"comments":{"totalCount":1,"nodes":[]}}]}"""); break;
                case "rename-previous": SetFile(pr, "src/AgentBridge.Fleet/Moved.cs", 0, 0, "RENAMED"); break;
                default: pr[what]!.AsObject().Remove("totalCount"); break;
            }
        }));

    [Fact]
    public void Missing_options_are_a_usage_error()
    {
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["arm-check", "--repo", Root], output));
    }
}
