using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class MergeGroupCommandTests : IDisposable
{
    const string Slug = "o/r";
    static readonly string Base = new('b', 40), Group = new('c', 40);
    readonly string config = Path.Combine(Path.GetTempPath(), $"merge-group-{Guid.NewGuid():N}.yml");

    public MergeGroupCommandTests() => File.WriteAllText(config, File.ReadAllText(
        Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml")));

    public void Dispose() => File.Delete(config);

    sealed class Fake(Dictionary<string, string> answers) : IGitHub
    {
        public List<(string Sha, string State, string Description)> Posts { get; } = [];
        public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables) => Rest($"entry/{variables["number"]}");
        public JsonDocument Rest(string path) => answers.TryGetValue(path, out var json)
            ? JsonDocument.Parse(json) : throw new InvalidOperationException($"gh api {path} failed (1): 404");
        public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl)
        {
            Assert.Equal(MergeRule.StatusContext, context);
            Posts.Add((sha, state, description));
        }
    }

    static string Head(int pr) => new((char)('0' + pr % 10), 40);

    // Two pull requests, #11 then #12, each queued at 12:00:00.5 and squashed by GitHub at 12:00:00; the group's quality-gate passed.
    static Dictionary<string, string> Green() => new()
    {
        [$"repos/{Slug}/compare/{Base}...{Group}"] = """{"ahead_by":2,"behind_by":0,"commits":[""" + Commit("1111111111", "First (#11)\\n\\nbody") + ","
            + Commit("2222222222", "Second (#12)") + "]}",
        [$"repos/{Slug}/pulls/11"] = Pull(11),
        [$"repos/{Slug}/pulls/12"] = Pull(12),
        ["entry/11"] = Entry(11),
        ["entry/12"] = Entry(12),
        [$"repos/{Slug}/commits/{Group}/check-runs?check_name=quality-gate&filter=latest&per_page=100"] =
            """{"check_runs":[{"status":"completed","conclusion":"success","app":{"slug":"github-actions"}}]}""",
    };

    static string Pull(int pr, bool draft = false, string label = "ok") =>
        "{\"state\":\"open\",\"draft\":" + (draft ? "true" : "false") + ",\"base\":{\"ref\":\"main\"},\"head\":{\"sha\":\"" + Head(pr)
        + "\"},\"labels\":[{\"name\":\"" + label + "\"}]}";

    static string Commit(string sha, string message, string committer = "web-flow", bool verified = true) =>
        "{\"sha\":\"" + sha + "\",\"committer\":{\"login\":\"" + committer + "\"},\"commit\":{\"message\":\"" + message
        + "\",\"committer\":{\"date\":\"2026-01-01T12:00:00Z\"},\"verification\":{\"verified\":" + (verified ? "true" : "false") + "}}}";

    static string Entry(int pr, string? head = null, string enqueued = "2026-01-01T12:00:00.5Z") =>
        "{\"data\":{\"repository\":{\"pullRequest\":{\"headRefOid\":\"" + (head ?? Head(pr)) + "\",\"mergeQueueEntry\":"
        + (enqueued.Length == 0 ? "null" : "{\"enqueuedAt\":\"" + enqueued + "\"}") + "}}}}";

    // merge-rule's verdict judged now, per pull request: success on its head unless the test says otherwise.
    static Dictionary<int, (string Head, string State, string Description)> Now(params (int Pr, string State)[] overrides)
    {
        var now = new Dictionary<int, (string, string, string)> { [11] = (Head(11), "success", "ok"), [12] = (Head(12), "success", "ok") };
        foreach (var (pr, state) in overrides) now[pr] = (Head(pr), state, $"#{pr} {state} now");
        return now;
    }

    (int Code, string Text, Fake GitHub) Judge(Dictionary<string, string> answers, string? queueRef = null,
        IReadOnlyDictionary<int, (string Head, string State, string Description)>? now = null)
    {
        var github = new Fake(answers);
        using var output = new StringWriter();
        var code = MergeGroupCommand.Run(["--sha", Group, "--ref", queueRef ?? $"gh-readonly-queue/main/pr-12-{Base}",
            "--slug", Slug, "--config", config, "--post"], output, github, (_, _, _, _, numbers, _) =>
            {
                Assert.Equal([11, 12], numbers);
                return now ?? Now();
            });
        return (code, output.ToString(), github);
    }

    [Fact]
    public void A_group_whose_every_pull_request_passed_merge_rule_and_whose_quality_gate_passed_is_green()
    {
        var (code, _, github) = Judge(Green());
        Assert.Equal(0, code);
        Assert.Equal((Group, "success"), (github.Posts.Single().Sha, github.Posts.Single().State));
    }

    public static TheoryData<string, string, string> Failures() => new()
    {
        { $"repos/{Slug}/pulls/11", Pull(11, draft: true), "#11 is a draft" },
        { $"repos/{Slug}/pulls/12", Pull(12, label: "Hold"), "#12 is held (Hold)" },
        // #12 was pushed (H2) and queued again after this group was built from H1: H2 being green doesn't make H1's group so.
        { "entry/12", Entry(12, enqueued: "2026-01-01T12:00:01Z"), "#12 was queued again after this group was built" },
        { "entry/12", Entry(12, enqueued: ""), "#12 isn't in the merge queue now" },
        { "entry/11", Entry(11, head: new string('f', 40)), "#11's head moved while the group was read" },
        { $"repos/{Slug}/compare/{Base}...{Group}", """{"ahead_by":1,"behind_by":0,"commits":[""" + Commit("1111111111", "Forged (#12)", committer: "mallory") + "]}",
            "wasn't made and signed by GitHub" },
        { $"repos/{Slug}/compare/{Base}...{Group}", """{"ahead_by":1,"behind_by":0,"commits":[""" + Commit("1111111111", "Unsigned (#12)", verified: false) + "]}",
            "wasn't made and signed by GitHub" },
        { $"repos/{Slug}/commits/{Group}/check-runs?check_name=quality-gate&filter=latest&per_page=100",
            """{"check_runs":[{"status":"completed","conclusion":"failure","app":{"slug":"github-actions"}}]}""", "quality-gate hasn't passed" },
        { $"repos/{Slug}/compare/{Base}...{Group}", """{"ahead_by":1,"behind_by":0,"commits":[{"sha":"1111111111","commit":{"message":"No number"}}]}""",
            "names no single pull request" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void A_group_fails_naming_the_first_pull_request_or_check_that_fails_the_gate(string path, string answer, string reason)
    {
        var answers = Green();
        answers[path] = answer;
        var (code, _, github) = Judge(answers);
        Assert.Equal(0, code);
        var post = github.Posts.Single();
        Assert.Equal("failure", post.State);
        Assert.Contains(reason, post.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pull_request_that_fails_merge_rule_now_fails_the_group_whatever_it_was_given_before()
    {
        // A receipt failed, a check went red or main went red since the App last posted success on the head.
        var (code, _, github) = Judge(Green(), now: Now((11, "failure")));
        Assert.Equal(0, code);
        Assert.Equal(("failure", "#11 fails merge-rule now: #11 failure now"), (github.Posts.Single().State, github.Posts.Single().Description));
        Assert.Equal("failure", Judge(Green(), now: Now((12, "pending"))).GitHub.Posts.Single().State);
        var moved = Now();
        moved[12] = (new string('e', 40), "success", "ok");
        Assert.Contains("#12's head moved while the group was judged", Judge(Green(), now: moved).GitHub.Posts.Single().Description, StringComparison.Ordinal);
    }

    [Fact]
    public void A_queue_branch_naming_another_last_pull_request_fails()
    {
        var (_, _, github) = Judge(Green(), $"gh-readonly-queue/main/pr-13-{Base}");
        Assert.Contains("names #13", github.Posts.Single().Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("true", "Judging merge group")]
    [InlineData("false", "--all")]
    public void Only_the_fast_path_judges_a_group_and_a_kill_switched_run_still_sweeps(string fast, string expected)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "merge-rule.yml"))));
        var job = (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["jobs"])["evaluate"];
        var script = ((YamlSequenceNode)job["steps"]).Cast<YamlMappingNode>()
            .Single(s => s.Children.TryGetValue("name", out var n) && n.ToString() == "Judge and post merge-rule")["run"].ToString();
        var start = new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe") : "bash") { RedirectStandardOutput = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(script[..script.IndexOf("echo \"Judging:", StringComparison.Ordinal)] + "printf '%s\\n' \"${scope[@]}\"");
        foreach (var (key, value) in new Dictionary<string, string> { ["FAST"] = fast, ["EVENT"] = "workflow_run", ["RUN_SHA"] = Group,
            ["RUN_BRANCH"] = $"gh-readonly-queue/main/pr-12-{Base}", ["RUN_REPOSITORY"] = Slug, ["GITHUB_REPOSITORY"] = Slug, ["RUNNER_TEMP"] = Path.GetTempPath() })
            start.Environment[key] = value;
        using var process = System.Diagnostics.Process.Start(start)!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.StartsWith(expected, text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unreadable_group_posts_nothing_and_a_bad_ref_is_usage()
    {
        var answers = Green();
        answers.Remove($"repos/{Slug}/pulls/12");
        var (code, _, github) = Judge(answers);
        Assert.Equal(1, code);
        Assert.Empty(github.Posts);
        Assert.Equal(2, Judge(Green(), "feature/x").Code);
        Assert.Equal(2, Judge(Green(), $"gh-readonly-queue/release/pr-12-{Base}").Code);
    }
}
