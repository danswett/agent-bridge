using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class ActionlintFindingsTests : IDisposable
{
    const string QueueError = "unexpected key \"queue\" for \"concurrency\" section. expected one of \"cancel-in-progress\", \"group\"";
    static readonly string[] Ci =
    [
        "name: CI", "concurrency:", "  group: ci", "  queue: max", "jobs:",
        "  build:", "    concurrency:", "      group: build", "      queue: max",
        "  publish:", "    concurrency:", "      queue: max", "      group: publish-prerelease",
        "      cancel-in-progress: false", "    runs-on: windows-latest"
    ];
    readonly string root = Directory.CreateTempSubdirectory("actionlint-findings-").FullName;

    static object Finding(string message = QueueError, string file = ".github/workflows/ci.yml",
        long line = 12, long column = 7, string kind = "syntax-check") =>
        new { message, filepath = file, line, column, kind, snippet = "", end_column = column };

    (int Code, string Text) Run(object? findings, int exit = 1, string[]? ci = null,
        string allowed = QueueError, string? additionalFile = null, string[]? additionalLines = null, bool missingCi = false)
    {
        var workflows = Directory.CreateDirectory(Path.Combine(root, ".github", "workflows")).FullName;
        var ciPath = Path.Combine(workflows, "ci.yml");
        if (missingCi) File.Delete(ciPath);
        else File.WriteAllLines(ciPath, ci ?? Ci);
        if (additionalFile is not null) File.WriteAllLines(Path.Combine(workflows, additionalFile), additionalLines!);
        var path = Path.Combine(root, "findings.json");
        if (findings is null) File.Delete(path);
        else File.WriteAllText(path, findings is string json ? json : JsonSerializer.Serialize(findings));
        var output = new StringWriter();
        var code = Program.Run(["actionlint-findings", "--repo", root, "--findings", path,
            "--exit-code", exit.ToString(System.Globalization.CultureInfo.InvariantCulture), "--allowed", allowed], output);
        return (code, output.ToString());
    }

    static void Pass((int Code, string Text) result)
    {
        Assert.Equal(0, result.Code);
        Assert.DoesNotContain("::error", result.Text);
    }
    static void Fail((int Code, string Text) result, string text)
    {
        Assert.Equal(1, result.Code);
        Assert.Contains("::error", result.Text);
        Assert.Contains(text, result.Text);
    }

    [Theory]
    [InlineData(new[] { "--findings" }, "--findings needs a value.")]
    [InlineData(new[] { "--allowed", "--repo", "dir" }, "--allowed needs a value.")]
    [InlineData(new[] { "--unknown", "value" }, "Unexpected argument '--unknown'.")]
    public void The_command_rejects_unknown_options_and_missing_values(string[] args, string message)
    {
        using var output = new StringWriter();
        var error = Assert.Throws<ArgumentException>(() => Program.Run(["actionlint-findings", .. args], output));
        Assert.Equal(message, error.Message);
    }

    [Fact]
    public void The_workflow_exception_is_exactly_the_pinned_actionlint_error()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, ".github", "workflows", "workflow-lint.yml")))
            repo = repo.Parent;
        Assert.NotNull(repo);
        Assert.Contains($"ACTIONLINT_QUEUE_EXCEPTION: '{QueueError}'",
            File.ReadAllText(Path.Combine(repo.FullName, ".github", "workflows", "workflow-lint.yml")));
    }

    [Fact]
    public void The_exact_publish_queue_error_passes_as_a_notice()
    {
        var result = Run(new[] { Finding() });
        Pass(result);
        Assert.Equal($"::notice file=.github/workflows/ci.yml,line=12,col=7,title=actionlint exception (#951)::{QueueError}{Environment.NewLine}", result.Text);
    }

    [Theory]
    [InlineData("merge-rule.yml", "evaluate")]
    [InlineData("merge-rule.yml", "carry")]
    [InlineData("full-red.yml", "report")]
    [InlineData("relay.yml", "staging")]
    [InlineData("infra-deploy.yml", "staging")]
    public void Only_the_named_job_in_each_additional_workflow_is_allowed(string file, string job)
    {
        var lines = Ci.Select(l => l == "  publish:" ? $"  {job}:" : l).ToArray();
        var finding = Finding(file: $".github/workflows/{file}");
        var result = Run(new[] { Finding(), finding }, additionalFile: file, additionalLines: lines);
        Pass(result);
        Assert.Contains($"::notice file=.github/workflows/{file},line=12,col=7,title=actionlint exception (#951)::{QueueError}{Environment.NewLine}", result.Text);
        foreach (var bad in new[] { Finding(file: $".github/workflows/{file}", line: 9), Finding(file: $".github/workflows/{file}", kind: "expression"), finding })
            Fail(Run(new[] { Finding(), finding, bad }), "title=actionlint");
        Fail(Run(new[] { Finding(), finding }, additionalFile: file, additionalLines: Ci), "title=actionlint syntax-check::");
        Fail(Run(new[] { Finding(), finding }, additionalFile: file,
            additionalLines: lines.Select(l => l == "      queue: max" ? "      other: max" : l).ToArray()), "title=actionlint syntax-check::");
        Fail(Run(new[] { Finding() }, additionalFile: file, additionalLines: lines), "remove the exception (#951)");
    }

    [Fact]
    public void Only_full_yml_s_workflow_level_queue_is_allowed_at_column_3()
    {
        string[] full = ["name: Full", "on:", "  push:", "concurrency:", "  group: full-push", "  queue: max", "  cancel-in-progress: false", "jobs:", "  trigger:", "    runs-on: ubuntu-latest"];
        var finding = Finding(file: ".github/workflows/full.yml", line: 6, column: 3);
        var result = Run(new[] { Finding(), finding }, additionalFile: "full.yml", additionalLines: full);
        Pass(result);
        Assert.Contains($"::notice file=.github/workflows/full.yml,line=6,col=3,title=actionlint exception (#951)::{QueueError}", result.Text);
        Fail(Run(new[] { Finding(), Finding(file: ".github/workflows/full.yml", line: 6, column: 7) }), "title=actionlint syntax-check::");
        Fail(Run(new[] { Finding(), finding }, additionalFile: "full.yml",
            additionalLines: full.Select(l => l == "  queue: max" ? "    queue: max" : l).ToArray()), "title=actionlint syntax-check::");
        Fail(Run(new[] { Finding() }, additionalFile: "full.yml", additionalLines: full), "full.yml's workflow sets queue: max");
    }

    [Fact]
    public void No_findings_without_a_target_queue_passes_and_an_empty_exception_disables_the_allowance()
    {
        Pass(Run("[]", exit: 0, ci: Ci.Where(l => !l.Contains("queue", StringComparison.Ordinal)).ToArray()));
        Pass(Run("[]", exit: 0, allowed: ""));
        Fail(Run(new[] { Finding() }, allowed: ""), $"title=actionlint syntax-check::{QueueError}");
    }

    [Theory]
    [InlineData(".github/workflows/ci.yml", 9, 7)]
    [InlineData(".github/workflows/ci.yml", 4, 3)]
    [InlineData(".github/workflows/relay.yml", 12, 7)]
    [InlineData(".github/workflows/full-red.yml", 4, 3)]
    [InlineData(".github/workflows/CI.yml", 12, 7)]
    [InlineData(".github/workflows/ci.yml", 12, 8)]
    public void The_same_error_at_any_other_location_fails(string file, int line, int column) =>
        Fail(Run(new[] { Finding(), Finding(file: file, line: line, column: column) }),
            $"file={file},line={line},col={column},title=actionlint syntax-check::");

    [Fact]
    public void Other_messages_kinds_findings_and_duplicate_exceptions_fail()
    {
        Fail(Run(new[] { Finding(message: "unexpected key \"queue\" for \"concurrency\" section") }), "title=actionlint syntax-check::");
        Fail(Run(new[] { Finding(message: QueueError.ToUpperInvariant()) }), "title=actionlint syntax-check::");
        Fail(Run(new[] { Finding(kind: "expression") }), "title=actionlint expression::");
        Fail(Run(new[] { Finding(), Finding(message: "label \"x\" is unknown", line: 15, column: 14, kind: "runner-label") }),
            "line=15,col=14,title=actionlint runner-label::label \"x\" is unknown");
        Fail(Run(new[] { Finding(), Finding() }), "title=actionlint syntax-check::");
    }

    [Theory]
    [InlineData("      queue:  max")]
    [InlineData("      queue: MAX")]
    [InlineData("      Queue: max")]
    [InlineData("        queue: max")]
    [InlineData("      queue: max # comment")]
    public void Without_exactly_queue_max_in_the_named_concurrency_nothing_is_allowed(string replacement) =>
        Fail(Run(new[] { Finding() }, ci: Ci.Select(l => l == "      queue: max" ? replacement : l).ToArray()), QueueError);

    [Fact]
    public void Missing_moved_or_ambiguous_blocks_cannot_allow_a_finding()
    {
        Fail(Run(new[] { Finding() }, missingCi: true), QueueError);
        Fail(Run(new[] { Finding() }, ci: Ci.Select(l => l == "  publish:" ? "  publish-later:" : l).ToArray()), QueueError);
        foreach (var duplicate in new[] { "jobs:", "  publish:", "    concurrency:", "      queue: max" })
            Fail(Run(new[] { Finding() }, ci: Ci.SelectMany(l => l == duplicate ? new[] { l, l } : new[] { l }).ToArray()), QueueError);
    }

    [Fact]
    public void Once_actionlint_knows_queue_the_stale_exception_fails_to_be_removed() =>
        Fail(Run("[]", exit: 0), "remove the exception (#951)");

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"message\":\"x\"}")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[\"x\"]")]
    [InlineData("[{\"message\":\"x\",\"filepath\":\"a\",\"kind\":\"k\",\"line\":\"1\",\"column\":1}]")]
    [InlineData("[{\"message\":\"x\",\"filepath\":\"a\",\"kind\":\"k\",\"line\":1.0,\"column\":1}]")]
    [InlineData("[{\"message\":\"x\",\"filepath\":\"a\",\"kind\":\"k\",\"line\":1,\"column\":true}]")]
    public void Unreadable_or_malformed_findings_fail(string json) => Fail(Run(json), "title=actionlint::");

    [Fact]
    public void Missing_output_invalid_exit_codes_and_contradictory_findings_fail()
    {
        Fail(Run(null), "wrote no findings");
        Fail(Run(new[] { Finding() }, exit: 2), "couldn't lint the workflows (exit 2)");
        Fail(Run("[]", exit: 3), "couldn't lint the workflows (exit 3)");
        Fail(Run("[]", exit: 1), "exited 1 with 0 findings");
        Fail(Run(new[] { Finding() }, exit: 0), "exited 0 with 1 findings");
        foreach (var name in new[] { "message", "filepath", "kind", "line", "column" })
        {
            var item = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(Finding()))!;
            item.Remove(name);
            Fail(Run(new[] { item }), $"an actionlint finding has no {name}");
        }
    }

    [Fact]
    public void Annotations_escape_properties_and_messages_without_creating_workflow_commands()
    {
        var result = Run(new[] { Finding(message: "bad%\r\n::notice::injected", file: "a%:\r\n,b", kind: "k:,%\r\n") }, allowed: "");
        Fail(result, "file=a%25%3A%0D%0A%2Cb,line=12,col=7,title=actionlint k%3A%2C%25%0D%0A::bad%25%0D%0A::notice::injected");
        Assert.Single(result.Text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
