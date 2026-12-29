using System.Text;
using System.Text.Json;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class MergeRuleStaticCommandTests : GitRepoTestBase
{
    const string Head = "abababababababababababababababababababab";
    const string Slug = "example/repo";
    static readonly string RealConfig = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"))
        .Replace("\r\n", "\n", StringComparison.Ordinal);

    static string WithException(int pr, string head) => RealConfig.Replace("  exceptions:\n",
        $"  exceptions:\n    - {{ pr: {pr}, head: {head}, reason: \"synthetic test grant\" }}\n", StringComparison.Ordinal);

    /// <summary>GitHub as merge-rule-static reads it: main's config file and the compare of main...head.</summary>
    sealed class FakeGitHub : IGitHub
    {
        public string MainConfig { get; set; } = RealConfig;
        public string Compare { get; set; } = Files();
        /// <summary>The compare of a layer's base branch...head; null fails that read.</summary>
        public string? Layer { get; set; }
        public List<string> Reads { get; } = [];
        public bool Fail { get; init; }
        public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables) => throw new InvalidOperationException("no GraphQL read");
        public JsonDocument Rest(string path)
        {
            Reads.Add(path);
            return Fail ? throw new InvalidOperationException($"gh api {path} failed (1): HTTP 502")
                : path == $"repos/{Slug}/contents/quality/merge-rule.yml?ref=main"
                    ? JsonDocument.Parse(JsonSerializer.Serialize(new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(MainConfig)) }))
                : path.StartsWith($"repos/{Slug}/compare/main...", StringComparison.Ordinal) ? JsonDocument.Parse(Compare)
                : path == $"repos/{Slug}/compare/{Uri.EscapeDataString(LayerBase)}...{Head}" && Layer is { } layer ? JsonDocument.Parse(layer)
                : throw new InvalidOperationException($"unexpected read {path}");
        }
        public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl) => throw new InvalidOperationException("never posts");
    }

    static string Files(params (string Name, int Added, string? Previous)[] files) => JsonSerializer.Serialize(new
    {
        files = files.Select(f => f.Previous is null ? (object)new { filename = f.Name, additions = f.Added, deletions = 0 }
            : new { filename = f.Name, additions = f.Added, deletions = 0, previous_filename = f.Previous }),
    });

    const string LayerBase = "inbox/lower-layer";

    static (int Code, string Text) Run(FakeGitHub github, int pr = 42, string head = Head, string? baseRef = null)
    {
        using var output = new StringWriter { NewLine = "\n" };
        string[] into = baseRef is null ? [] : ["--base-ref", baseRef];
        var code = MergeRuleStaticCommand.Run(["--repository", Slug, "--pr", pr.ToString(), "--head-sha", head, .. into], output, github);
        return (code, output.ToString());
    }

    // Dec 18: the plan job sized a stack layer on main...head, the whole stack under it (#8204: 294 lines read as WHOLE=714), failed,
    // and no shard of any layer ran. A layer is sized on its base branch...head; a pull request into main exactly as before.
    [Fact]
    public void A_stack_layer_is_sized_on_its_base_branch_and_a_pull_request_into_main_as_before()
    {
        var github = new FakeGitHub { Compare = Files(("AGENTS.md", 714, null)), Layer = Files(("AGENTS.md", 294, null)) };
        var (code, text) = Run(github, baseRef: LayerBase);
        Assert.Equal(0, code);
        Assert.Contains($"size WHOLE=294, 1 paths, measured as a stack layer on {LayerBase}...head", text, StringComparison.Ordinal);
        Assert.Contains($"::notice title=merge rule (static)::This pull request is into {LayerBase}, not main", text, StringComparison.Ordinal);
        Assert.DoesNotContain(github.Reads, r => r.Contains("compare/main...", StringComparison.Ordinal));

        // Each layer still obeys the caps, on its own change.
        github.Layer = Files(("AGENTS.md", 700, null));
        var over = Run(github, baseRef: LayerBase);
        Assert.Equal(1, over.Code);
        Assert.Contains("::error title=merge rule (static)::Size WHOLE=700 class=sensitive soft=400 hard=520", over.Text, StringComparison.Ordinal);

        // Into main: the same reads and the same words with the base named, empty, or left out.
        var plain = Run(new FakeGitHub { Compare = Files(("AGENTS.md", 714, null)) });
        foreach (var named in new[] { "main", "" })
            Assert.Equal(plain, Run(new FakeGitHub { Compare = Files(("AGENTS.md", 714, null)) }, baseRef: named));
        Assert.Equal(1, plain.Code);
        Assert.DoesNotContain("stack layer", plain.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_layer_whose_base_cannot_be_read_fails_where_a_pull_request_into_main_only_warns()
    {
        // Nothing judges a layer's size after the plan job (merge-rule posts on no layer), so an unreadable compare can't pass it.
        var layer = Run(new FakeGitHub { Layer = null }, baseRef: LayerBase);
        Assert.Equal(1, layer.Code);
        Assert.Contains($"::error title=merge rule (static)::Couldn't read main's merge rule or the compare of {LayerBase}...head", layer.Text, StringComparison.Ordinal);
        Assert.Equal(1, Run(new FakeGitHub { Fail = true }, baseRef: LayerBase).Code);
        var main = Run(new FakeGitHub { Fail = true }, baseRef: "main");
        Assert.Equal(0, main.Code);
        Assert.Contains("::warning title=merge rule (static)::Couldn't read", main.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a..b")]
    [InlineData("-x")]
    [InlineData("a b")]
    [InlineData("a?per_page=1")]
    [InlineData("a%2F..")]
    [InlineData("a...b")]
    public void A_base_that_is_not_a_plain_branch_name_is_refused_before_any_read(string baseRef)
    {
        var github = new FakeGitHub();
        Assert.Throws<ArgumentException>(() => Run(github, baseRef: baseRef));
        Assert.Empty(github.Reads);
    }

    [Fact]
    public void The_plan_job_hands_the_pull_requests_base_branch_to_the_size_check()
    {
        var workflow = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml")).ReplaceLineEndings("\n");
        var step = workflow[workflow.IndexOf("- name: Merge rule's static rules (size cap, paired test)", StringComparison.Ordinal)..];
        step = step[..step.IndexOf("\n      - name:", StringComparison.Ordinal)];
        // Through the environment, never written into the script; and from the event, which the pull request's own tree can't set.
        Assert.Contains("          BASE_REF: ${{ github.event.pull_request.base.ref }}\n", step, StringComparison.Ordinal);
        Assert.Contains(" --head-sha \"$env:HEAD_SHA\" --base-ref \"$env:BASE_REF\"\n", step, StringComparison.Ordinal);
        Assert.DoesNotContain("${{", step[step.IndexOf("        run:", StringComparison.Ordinal)..], StringComparison.Ordinal);
    }

    [Fact]
    public void An_over_cap_pull_request_still_gets_its_product_selection_and_fails_quality_gate_in_a_size_cap_step()
    {
        var workflow = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml")).ReplaceLineEndings("\n");
        var step = workflow[workflow.IndexOf("- name: Merge rule's static rules (size cap, paired test)", StringComparison.Ordinal)..];
        step = step[..step.IndexOf("\n      - name:", StringComparison.Ordinal)];
        // #10412: a failed size cap stopped plan, so no product test ran on an over-cap head.
        Assert.Contains("        id: static-rules\n", step, StringComparison.Ordinal);
        Assert.Contains("        continue-on-error: true\n", step, StringComparison.Ordinal);
        Assert.Contains("      static-rules: ${{ steps.static-rules.outcome }}\n", workflow, StringComparison.Ordinal);
        var gate = workflow[workflow.IndexOf("      - name: Within the size cap\n", StringComparison.Ordinal)..];
        gate = gate[..gate.IndexOf("\n      - name:", 1, StringComparison.Ordinal)];
        Assert.Contains("          STATIC_RULES: ${{ needs.plan.outputs.static-rules }}\n", gate, StringComparison.Ordinal);
        Assert.Contains("if ($env:GITHUB_JOB -cne 'quality-gate' -or $env:STATIC_RULES -cne 'failure') { exit 0 }", gate, StringComparison.Ordinal);
        Assert.Contains("exit 1", gate, StringComparison.Ordinal);
    }

    // #10412 condition: quality-gate stays required, so an over-cap head stays red until main carries its exception row,
    // and then the rerun's static rules pass (outcome success) and the size cap step turns green. Gate starts real pwsh processes.
    [Fact, Trait("Category", "Process")]
    public void An_exception_row_on_main_turns_quality_gates_size_cap_step_green_and_without_one_it_stays_red()
    {
        var github = new FakeGitHub { Compare = Files(("docs/notes.md", 1000, null)) };
        Assert.Equal(1, Run(github).Code);
        github.MainConfig = WithException(42, Head);
        Assert.Equal(0, Run(github).Code);

        var workflow = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml")).ReplaceLineEndings("\n");
        var gate = workflow[workflow.IndexOf("      - name: Within the size cap\n", StringComparison.Ordinal)..];
        gate = gate[..gate.IndexOf("\n      - name:", 1, StringComparison.Ordinal)];
        var script = string.Join("\n", gate[(gate.IndexOf("        run: |\n", StringComparison.Ordinal) + "        run: |\n".Length)..]
            .Split('\n').TakeWhile(line => line.StartsWith("          ", StringComparison.Ordinal)).Select(line => line[10..]));
        Assert.Equal(1, Gate("quality-gate", "failure"));
        Assert.Equal(0, Gate("quality-gate", "success"));
        Assert.Equal(0, Gate("quality-gate", "skipped"));
        Assert.Equal(0, Gate("app-gate", "failure"));

        int Gate(string job, string outcome)
        {
            var start = new System.Diagnostics.ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-Command", script])
                { RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["GITHUB_JOB"] = job;
            start.Environment["STATIC_RULES"] = outcome;
            using var process = System.Diagnostics.Process.Start(start)!;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode;
        }
    }

    [Theory]
    [InlineData("docs/notes.md", 10, 0, "OK: ")]
    [InlineData("docs/notes.md", 850, 0, "::notice title=merge rule (static)::size WHOLE=850 class=non-sensitive soft=800 hard=920 head=" + Head + ": over soft by 50")]
    [InlineData("docs/notes.md", 1000, 1, "::error title=merge rule (static)::Size WHOLE=1000 class=non-sensitive soft=800 hard=920 head=" + Head + "\n")]
    [InlineData("AGENTS.md", 500, 0, "::notice title=merge rule (static)::size WHOLE=500 class=sensitive soft=400 hard=520")]
    [InlineData("AGENTS.md", 700, 1, "::error title=merge rule (static)::Size WHOLE=700 class=sensitive soft=400 hard=520 head=" + Head + "\n")]
    public void Size_cap_bands_give_merge_rules_verdict(string path, int lines, int code, string text)
    {
        var (actual, output) = Run(new FakeGitHub { Compare = Files((path, lines, null)) });
        Assert.Equal(code, actual);
        Assert.Contains(text, output, StringComparison.Ordinal);
        Assert.Equal(code == 0, output.Contains("OK: ", StringComparison.Ordinal));
    }

    [Fact]
    public void Mains_current_policy_counts_never_the_prs_and_a_grant_landing_on_main_counts_on_rerun()
    {
        // The pull request grants itself an exception in its own tree: the compare lists the file, and nothing reads it.
        var github = new FakeGitHub { Compare = Files(("quality/merge-rule.yml", 1, null), ("docs/notes.md", 999, null)) };
        Assert.Contains("::error title=merge rule (static)::Size WHOLE=1000 class=sensitive", Run(github).Text, StringComparison.Ordinal);
        github.MainConfig = WithException(42, Head);
        var (code, output) = Run(github);
        Assert.Equal(0, code);
        Assert.Contains("over soft by 600; written exception: synthetic test grant", output, StringComparison.Ordinal);
        Assert.Equal(1, Run(github, head: new string('c', 40)).Code);
        Assert.Equal(1, Run(github, pr: 43).Code);
    }

    [Fact]
    public void Behind_main_the_compare_judges_not_the_merge_commits_diff()
    {
        // Main renamed docs/guide.md to AGENTS.md (sensitive) after the branch left it; the branch grew guide.md by 700 lines.
        Commit("base", ("docs/guide.md", "start\n"));
        Git("checkout", "-q", "-b", "pr");
        Commit("pr", ("docs/guide.md", "start\n" + Lines("line", 700)));
        Git("checkout", "-q", "main");
        Git("mv", "docs/guide.md", "AGENTS.md");
        Git("commit", "-q", "-m", "main renames");
        Git("merge", "-q", "--no-ff", "-m", "merge", "pr");
        Assert.Contains("AGENTS.md", Git("diff", "--name-only", "HEAD^1", "HEAD"), StringComparison.Ordinal);
        var (code, output) = Run(new FakeGitHub { Compare = Files(("docs/guide.md", 700, null)) });
        Assert.Equal(0, code);
        Assert.Contains("OK: ", output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_compare_is_read_as_merge_rule_reads_it_renames_and_300_files()
    {
        var renamed = MergeRuleCommand.CompareFiles(JsonDocument.Parse(Files(("new.md", 0, "old.md"))).RootElement);
        Assert.Equal(["new.md", "old.md"], renamed.Files);
        Assert.Equal((true, 0L), (renamed.Complete, renamed.Whole));
        var many = Files([.. Enumerable.Range(0, 300).Select(i => ($"docs/{i}.md", 1, (string?)null))]);
        var (code, output) = Run(new FakeGitHub { Compare = many });
        Assert.Equal(1, code);
        Assert.Contains("::error title=merge rule (static)::Size WHOLE=unknown class=non-sensitive", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Outcome_guard_warns_without_failing_and_a_read_failure_only_warns()
    {
        var (code, output) = Run(new FakeGitHub { Compare = Files(("src/AgentBridge.Host.Delivery/SubmitGuard.cs", 1, null)) });
        Assert.Equal(0, code);
        Assert.Contains("::warning title=merge rule (static)::It touches src/AgentBridge.Host.Delivery/SubmitGuard.cs with no typed-delivery test change", output, StringComparison.Ordinal);
        Assert.DoesNotContain("::warning", Run(new FakeGitHub { Compare = Files(("src/AgentBridge.Host.Delivery/SubmitGuard.cs", 1, null),
            ("tests/AgentBridge.Host.Tests/TypedDelivery/Probe.cs", 1, null)) }).Text, StringComparison.Ordinal);
        (code, output) = Run(new FakeGitHub { Fail = true });
        Assert.Equal(0, code);
        Assert.StartsWith("::warning title=merge rule (static)::Couldn't read main's merge rule or the compare", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("docs/notes.md", 10)]
    [InlineData("docs/notes.md", 850)]
    [InlineData("AGENTS.md", 700)]
    [InlineData("src/AgentBridge.Host.Delivery/SubmitGuard.cs", 5)]
    public void The_static_verdict_is_merge_rules_on_the_same_facts(string path, int lines)
    {
        var config = MergeRuleConfig.Parse(RealConfig);
        var (files, complete, whole) = MergeRuleCommand.CompareFiles(JsonDocument.Parse(Files((path, lines, null))).RootElement);
        var facts = new PullRequestFacts(42, "OPEN", false, "main", Head, [], files, complete, [], [], null, null) { Whole = whole };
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