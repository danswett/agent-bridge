using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class MergeRuleStaticCommandTests : GitRepoTestBase
{
    const string Head = "abababababababababababababababababababab";
    static readonly string RealConfig = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));

    static string WithException(int pr, string head) =>
        RealConfig.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("  exceptions:\n", $"  exceptions:\n    - {{ pr: {pr}, head: {head}, reason: \"synthetic test grant\" }}\n", StringComparison.Ordinal);

    string Base(string? config = null)
    {
        Commit("base", ("quality/merge-rule.yml", config ?? RealConfig), ("README.md", "start\n"));
        return Git("rev-parse", "HEAD").Trim();
    }

    (int Code, string Text) Run(string @base)
    {
        using var output = new StringWriter { NewLine = "\n" };
        var code = MergeRuleStaticCommand.Run(Repo, ["--base", @base, "--head", "HEAD", "--pr", "42", "--head-sha", Head], output);
        return (code, output.ToString());
    }

    [Theory]
    [InlineData("docs/notes.md", 10, 0, "OK: ")]
    [InlineData("docs/notes.md", 850, 0, "::notice title=merge rule (static)::size WHOLE=850 class=non-sensitive soft=800 hard=920 head=" + Head + ": over soft by 50")]
    [InlineData("docs/notes.md", 1000, 1, "::error title=merge rule (static)::Size WHOLE=1000 class=non-sensitive soft=800 hard=920 head=" + Head + "\n")]
    [InlineData("AGENTS.md", 500, 0, "::notice title=merge rule (static)::size WHOLE=500 class=sensitive soft=400 hard=600")]
    [InlineData("AGENTS.md", 700, 1, "::error title=merge rule (static)::Size WHOLE=700 class=sensitive soft=400 hard=600 head=" + Head + "\n")]
    public void Size_cap_bands_give_merge_rules_verdict(string path, int lines, int code, string text)
    {
        var @base = Base();
        Commit("change", (path, Lines("line", lines)));
        var (actual, output) = Run(@base);
        Assert.Equal(code, actual);
        Assert.Contains(text, output, StringComparison.Ordinal);
        Assert.Equal(code == 0, output.Contains("OK: ", StringComparison.Ordinal));
    }

    [Fact]
    public void An_exception_for_the_exact_pr_and_head_passes_with_a_notice_and_no_other()
    {
        var @base = Base(WithException(42, Head));
        Commit("change", ("docs/notes.md", Lines("line", 1000)));
        var (code, output) = Run(@base);
        Assert.Equal(0, code);
        Assert.Contains("over soft by 200; written exception: synthetic test grant", output, StringComparison.Ordinal);
        Assert.Equal(1, RunWith(@base, 42, new string('c', 40)));
        Assert.Equal(1, RunWith(@base, 43, Head));
    }

    int RunWith(string @base, int pr, string head)
    {
        using var output = new StringWriter();
        return MergeRuleStaticCommand.Run(Repo, ["--base", @base, "--head", "HEAD", "--pr", pr.ToString(), "--head-sha", head], output);
    }

    [Fact]
    public void A_pr_that_adds_its_own_exception_is_judged_by_the_bases_config()
    {
        var @base = Base();
        Commit("change", ("quality/merge-rule.yml", WithException(42, Head)), ("docs/notes.md", Lines("line", 1000)));
        var (code, output) = Run(@base);
        Assert.Equal(1, code);
        Assert.Contains("::error title=merge rule (static)::Size WHOLE=1001 class=sensitive", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Outcome_guard_warns_without_failing_and_a_typed_delivery_test_silences_it()
    {
        var @base = Base();
        Commit("guarded", ("src/AgentBridge.Host.Delivery/SubmitGuard.cs", "// changed\n"));
        var (code, output) = Run(@base);
        Assert.Equal(0, code);
        Assert.Contains("::warning title=merge rule (static)::It touches src/AgentBridge.Host.Delivery/SubmitGuard.cs with no typed-delivery test change", output, StringComparison.Ordinal);
        Commit("test", ("tests/AgentBridge.Host.Tests/TypedDelivery/Probe.cs", "// paired\n"));
        Assert.DoesNotContain("::warning", Run(@base).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Whole_counts_as_githubs_compare_does_renames_binaries_and_mode_changes()
    {
        Commit("base", ("old/name.txt", Lines("kept", 50)), ("tool.sh", "echo\n"));
        var @base = Git("rev-parse", "HEAD").Trim();
        Directory.CreateDirectory(Path.Combine(Repo, "new"));
        Git("mv", "old/name.txt", "new/name.txt");
        File.WriteAllBytes(Path.Combine(Repo, "image.bin"), [0, 1, 2, 0, 255, 0]);
        Git("add", "-A");
        Git("update-index", "--chmod=+x", "tool.sh");
        Git("commit", "-q", "-m", "rename, binary, mode");
        var facts = MergeRuleStaticCommand.Facts(Repo, @base, "HEAD", 42, Head, "main");
        Assert.Equal(0, facts.Whole);
        Assert.True(facts.FilesComplete);
        Assert.Equal(["image.bin", "new/name.txt", "old/name.txt", "tool.sh"], facts.Files.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("docs/notes.md", 10)]
    [InlineData("docs/notes.md", 850)]
    [InlineData("AGENTS.md", 700)]
    [InlineData("src/AgentBridge.Host.Delivery/SubmitGuard.cs", 5)]
    public void The_static_verdict_is_merge_rules_on_the_same_facts(string path, int lines)
    {
        var @base = Base();
        Commit("change", (path, Lines("line", lines)));
        var config = MergeRuleConfig.Parse(RealConfig);
        var facts = MergeRuleStaticCommand.Facts(Repo, @base, "HEAD", 42, Head, config.Base);
        Assert.Equal(lines, facts.Whole);
        var verdict = MergeRule.Evaluate(config, new MainFact("success", ""), facts)!;
        var (failures, notes, warnings) = MergeRuleStaticCommand.Judge(config, facts);
        var size = config.SizeCap!.Evaluate(facts, MergeRule.SensitiveFiles(config, facts.Files).Count > 0);
        Assert.Equal(size.Failure is null ? [] : [verdict.Description], failures);
        Assert.All(notes, note => Assert.Contains(note, verdict.Reasons));
        Assert.Equal(size.Note is null ? 0 : 1, notes.Count);
        var outcome = verdict.Reasons.Where(r => r.Contains("typed-delivery", StringComparison.Ordinal)).ToList();
        Assert.Equal(outcome.Select(o => MergeRule.Capitalize(o) + " (merge-rule reads the description; this step can't)"), warnings);
    }
}
