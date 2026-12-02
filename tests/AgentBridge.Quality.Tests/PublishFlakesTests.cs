using System.Text.Json;

namespace AgentBridge.Quality.Tests;

[CollectionDefinition("Publish flakes environment", DisableParallelization = true)]
public sealed class PublishFlakesEnvironmentCollection;

[Collection("Publish flakes environment")]
public sealed class PublishFlakesTests : IDisposable
{
    const string Marker = "<!-- flake-hunt: flaky P T -->";
    readonly string root = Directory.CreateTempSubdirectory("publish-flakes-test-").FullName;
    public void Dispose() => Directory.Delete(root, recursive: true);
    static Dictionary<string, object> Action(string kind = "create", string[]? labels = null) => new()
    {
        ["action"] = kind, ["key"] = Marker, ["title"] = "Flaky: T; $(not a shell)",
        ["body"] = "untrusted `body`\n$(not a shell)", ["issue"] = 42, ["labels"] = labels ?? ["flaky", "area:testing"]
    };
    sealed class Fake
    {
        public readonly List<string[]> Calls = [];
        public readonly List<(string Path, string Body)> Bodies = [];
        public bool LabelExists = true;
        public string Issues = "[]";
        public int FailAt;
        public string Failure = "failure";
        public (int Exit, string Out, string Err) Run(IReadOnlyList<string> args)
        {
            Calls.Add([.. args]);
            var file = args.ToList().IndexOf("--body-file");
            if (file >= 0) Bodies.Add((args[file + 1], File.ReadAllText(args[file + 1])));
            if (Calls.Count == FailAt) return (9, "", Failure);
            return (0, (args[0], args[1]) switch
            {
                ("label", "list") => LabelExists ? """[{"name":"flaky"}]""" : "[]",
                ("issue", "list") => Issues,
                _ => "https://example.test/issue/1\n"
            }, "");
        }
    }
    (int Code, string Output) Run(object[] actions, Fake fake, bool dryRun = false)
    {
        var path = Path.Combine(root, "plan.json");
        File.WriteAllText(path, JsonSerializer.Serialize(actions));
        using var output = new StringWriter();
        string[] args = ["--plan", path, "--repository", "owner/repo"];
        var code = PublishFlakesCommand.Run(dryRun ? [.. args, "--dry-run"] : args, output, fake.Run);
        return (code, output.ToString());
    }
    [Fact]
    public void Empty_plan_does_not_call_github()
    {
        var fake = new Fake();
        Assert.Equal((0, "Nothing to file." + Environment.NewLine), Run([], fake));
        Assert.Empty(fake.Calls);
        Assert.Equal(0, Program.Run(["publish-flakes", "--plan", Path.Combine(root, "plan.json"), "--repository", "owner/repo"], new StringWriter()));
    }
    [Fact]
    public void Missing_label_is_created_and_body_and_title_are_data_not_shell_code()
    {
        var fake = new Fake { LabelExists = false };
        var result = Run([Action()], fake);
        Assert.Equal(0, result.Code);
        Assert.Equal(new[] { "label", "list", "--repo", "owner/repo", "--limit", "500", "--json", "name" }, fake.Calls[0]);
        Assert.Equal(new[] { "label", "create", "flaky", "--repo", "owner/repo", "--color", "fbca04", "--description",
            "Passed and failed on the same code; the flake record (quality/README.md \u00a75)" }, fake.Calls[1]);
        Assert.Equal(new[] { "issue", "list", "--repo", "owner/repo", "--state", "open", "--limit", "1000", "--json", "number,body,author" }, fake.Calls[2]);
        var body = Assert.Single(fake.Bodies);
        Assert.Equal(new[] { "issue", "create", "--repo", "owner/repo", "--title", "Flaky: T; $(not a shell)",
            "--body-file", body.Path, "--label", "flaky", "--label", "area:testing" }, fake.Calls[3]);
        Assert.Equal("untrusted `body`\n$(not a shell)" + Environment.NewLine, body.Body);
        Assert.False(File.Exists(body.Path));
        Assert.Equal("Created the flaky label.\nOpened https://example.test/issue/1\n".Replace("\n", Environment.NewLine), result.Output);
    }
    [Theory]
    [InlineData("app/github-actions", true)]
    [InlineData("github-actions[bot]", true)]
    [InlineData("someone-else", false)]
    public void Only_the_hunts_own_open_marker_prevents_a_duplicate(string author, bool duplicate)
    {
        var fake = new Fake { Issues = JsonSerializer.Serialize(new[] { new { number = 7, body = Marker, author = new { login = author } } }) };
        var result = Run([Action()], fake);
        Assert.Equal(0, result.Code);
        Assert.Equal(duplicate ? 2 : 3, fake.Calls.Count);
        Assert.Contains(duplicate ? "Already open as #7, so not opened again: Flaky: T; $(not a shell)" : "Opened https://example.test/issue/1", result.Output);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Comments_add_only_requested_labels(bool addLabels)
    {
        var fake = new Fake();
        var result = Run([Action("comment", addLabels ? ["bug", "area:testing"] : [])], fake);
        Assert.Equal(0, result.Code);
        Assert.Equal(new[] { "issue", "comment", "42", "--repo", "owner/repo", "--body-file", Assert.Single(fake.Bodies).Path }, fake.Calls[2]);
        if (addLabels) Assert.Equal(new[] { "issue", "edit", "42", "--repo", "owner/repo", "--add-label", "bug,area:testing" }, fake.Calls[3]);
        Assert.Equal(addLabels ? 4 : 3, fake.Calls.Count);
        Assert.Equal($"Commented on #42{(addLabels ? ", adding bug, area:testing" : "")}.{Environment.NewLine}", result.Output);
    }
    [Theory]
    [InlineData("labels", "Flaky", "which the hunt never uses")]
    [InlineData("title", "", "has no usable title")]
    [InlineData("title", "long", "has no usable title")]
    [InlineData("key", "<!-- Flake-hunt: T -->", "has no marker")]
    [InlineData("issue", "--help", "not a number")]
    [InlineData("issue", "42\n", "not a number")]
    [InlineData("action", "execute", "has action 'execute'")]
    public void Invalid_plan_fields_refuse_before_an_issue_write(string field, string value, string error)
    {
        var action = Action(field == "issue" ? "comment" : "create");
        action[field] = field == "labels" ? new[] { value } : value == "long" ? new string('x', 201) : value;
        var fake = new Fake();
        var result = Run([action], fake);
        Assert.Equal(2, result.Code);
        Assert.Contains(error, result.Output);
        Assert.Equal(2, fake.Calls.Count);
    }
    [Theory]
    [InlineData("create", 1, "HTTP 403: Resource not accessible by integration")]
    [InlineData("create", 2, "HTTP 403: API rate limit exceeded")]
    [InlineData("create", 3, "GraphQL: API rate limit exceeded")]
    [InlineData("create", 4, "could not add label: 'area:testing' not found")]
    [InlineData("comment", 4, "HTTP 403: Resource not accessible by integration")]
    [InlineData("comment", 5, "could not add label: 'bug' not found")]
    public void Every_gh_failure_stops_without_retrying_or_attempting_later_items(string action, int failAt, string diagnostic)
    {
        var fake = new Fake { LabelExists = false, FailAt = failAt, Failure = diagnostic };
        var result = Run([Action(action), Action()], fake);
        Assert.Equal(2, result.Code);
        Assert.Equal(failAt, fake.Calls.Count);
        Assert.Contains("failed", result.Output);
        Assert.Contains(diagnostic, result.Output);
        Assert.All(fake.Bodies, body => Assert.False(File.Exists(body.Path)));
    }
    [Theory]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    public void Empty_stderr_keeps_the_operation_failure(string diagnostic)
    {
        var result = Run([Action()], new Fake { FailAt = 3, Failure = diagnostic });
        Assert.Equal(2, result.Code);
        Assert.Equal($"publish-flakes: gh issue create failed (9){Environment.NewLine}", result.Output);
    }
    [Theory]
    [InlineData("ghp_")]
    [InlineData("gho_")]
    [InlineData("ghu_")]
    [InlineData("ghs_")]
    [InlineData("ghr_")]
    [InlineData("github_pat_")]
    public void GitHub_tokens_are_redacted_without_discarding_the_diagnostic(string prefix)
    {
        var token = prefix + new string('a', 40);
        var result = Run([Action()], new Fake { FailAt = 1, Failure = $"HTTP 403: permission denied; credential {token}" });
        Assert.Equal(2, result.Code);
        Assert.Contains("HTTP 403: permission denied", result.Output);
        Assert.Contains("[redacted]", result.Output);
        Assert.DoesNotContain(token, result.Output);
    }
    [Theory]
    [InlineData("GH_TOKEN")]
    [InlineData("GITHUB_TOKEN")]
    [InlineData("GH_ENTERPRISE_TOKEN")]
    [InlineData("GITHUB_ENTERPRISE_TOKEN")]
    public void Active_token_values_are_redacted_even_without_a_known_prefix(string name)
    {
        var previous = Environment.GetEnvironmentVariable(name);
        var token = "canned-opaque-credential";
        try
        {
            Environment.SetEnvironmentVariable(name, token);
            var result = Run([Action()], new Fake { FailAt = 1, Failure = $"HTTP 403: permission denied; credential {token}" });
            Assert.Equal(2, result.Code);
            Assert.Contains("HTTP 403: permission denied", result.Output);
            Assert.Contains("[redacted]", result.Output);
            Assert.DoesNotContain(token, result.Output);
        }
        finally { Environment.SetEnvironmentVariable(name, previous); }
    }
    [Theory]
    [InlineData("Authorization: Bearer")]
    [InlineData("authorization: token")]
    [InlineData("Bearer")]
    public void Authorization_credentials_are_redacted(string header)
    {
        var result = Run([Action()], new Fake { FailAt = 1, Failure = $"HTTP 403: permission denied\n{header} canned-opaque-credential" });
        Assert.Equal(2, result.Code);
        Assert.Contains("HTTP 403: permission denied", result.Output);
        Assert.Contains("[redacted]", result.Output);
        Assert.DoesNotContain("canned-opaque-credential", result.Output);
    }
    [Fact]
    public void Long_stderr_is_bounded_after_redaction_so_a_cutoff_cannot_leak_a_token_prefix()
    {
        var fake = new Fake { FailAt = 1, Failure = "permission denied " + new string('.', 2010) + "ghp_" + new string('a', 40) + " " + new string('x', 4096) };
        var result = Run([Action()], fake);
        Assert.Equal(2, result.Code);
        Assert.StartsWith("publish-flakes: gh label list failed: permission denied ", result.Output);
        Assert.DoesNotContain("ghp_", result.Output);
        Assert.EndsWith("... [truncated]" + Environment.NewLine, result.Output);
        Assert.True(result.Output.Length <= "publish-flakes: gh label list failed: ".Length + 2048 + Environment.NewLine.Length);
        Assert.Single(fake.Calls);
    }
    [Fact]
    public void Maximum_title_and_numeric_string_issue_are_accepted()
    {
        var create = Action();
        create["title"] = new string('x', 200);
        var comment = Action("comment", []);
        comment["issue"] = "0042";
        var fake = new Fake();
        Assert.Equal(0, Run([create, comment], fake).Code);
        Assert.Equal(new string('x', 200), fake.Calls[2][5]);
        Assert.Equal("0042", fake.Calls[3][2]);
    }
    [Fact]
    public void Dry_run_reads_but_prints_all_writes_and_intended_effects()
    {
        var fake = new Fake { LabelExists = false };
        var result = Run([Action(), Action("comment")], fake, dryRun: true);
        Assert.Equal(0, result.Code);
        Assert.Equal(2, fake.Calls.Count);
        Assert.Empty(fake.Bodies);
        Assert.Contains("would run: gh label create flaky --repo owner/repo --color fbca04 --description Passed and failed", result.Output);
        Assert.Contains("Would create the flaky label.", result.Output);
        Assert.Contains("would run: gh issue create --repo owner/repo --title Flaky: T; $(not a shell) --body-file ", result.Output);
        Assert.Contains("Would open: Flaky: T; $(not a shell)", result.Output);
        Assert.Contains("would run: gh issue comment 42 --repo owner/repo --body-file ", result.Output);
        Assert.Contains("would run: gh issue edit 42 --repo owner/repo --add-label flaky,area:testing", result.Output);
        Assert.Contains("Would comment on #42, adding flaky, area:testing.", result.Output);
    }
}
