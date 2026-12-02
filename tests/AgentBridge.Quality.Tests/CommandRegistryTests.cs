namespace AgentBridge.Quality.Tests;

public sealed class CommandRegistryTests : GitRepoTestBase
{
    const string FullUsage = """
        agent-bridge-quality: test selection from quality/catalog.yml (quality/README.md §4).

          select [--ring N] [--base REF] [--head REF] [--files a,b] [--suite a,b]
                 [--platform this|any|<platform>] [--explain] [--repo DIR]
              The suites a change reaches, as JSON, or as a table with --explain. Without
              --files, the change is the diff from the merge base with --base (origin/main),
              plus uncommitted and untracked files unless --head is given.
          check [--repo DIR]
              Fails when a test project, workflow job or pwa test folder is missing from the
              catalog, a catalog project doesn't exist, a tracked file is claimed by no rule, or
              ci.yml's wiring to the plan (gated jobs, the plan's JOBS, quality-gate's and
              publish-gate's needs, the suite ids steps test for) has drifted.
          logcap-alerts [--repo DIR]
              Checks the A-LOGCAP queries, Bicep alert wiring and Built alert inventory offline.
          silent-revert --base REF [--head REF] [--pr N] [--repo DIR] [--summary FILE] [--max-seconds N] [--max-lines N]
              The silent-revert guard (#4465): for every line this change deletes against its merge base,
              names the merged pull request that last changed it (git blame, the "(#N)" of the squash
              subject) and the deleted test methods. A warning only: it exits 0 once its arguments parse (what it could not do is a note; a bad option exits 2). --pr leaves out its own.
              Bounded: a hard time box (--max-seconds, 90) and line budget (--max-lines, 20000), and lines older
              than a shallow clone are reported as not checked, not blamed on its boundary commit.
          flakes --results DIR [--issues FILE] [--owner LOGIN] [--run-url URL] [--commit SHA]
                 [--plan FILE] [--summary FILE] [--dry-run]
              The flake hunt's reporter: classifies each test in DIR/<os>/run-<i>/*.trx (a TRX
              per test project, and the run's exit code in exit) as flaky, failing every run or
              passing, and plans the issues to open or comment on, given the open issues (gh
              issue list --json number,title,body,labels,author); only the hunt's own and
              --owner's count. Exits 1 when a test failed every run on some OS, or a run broke
              outside any test.
          host-shards --shard N [--of M] [--weights FILE] [--repo DIR]
              The legacy host-class weights split (M defaults to 3): one filter line, empty
              for M=1. Unlisted classes run in the last shard; suffix collisions stay together.
              FILE defaults to quality/baselines/host-test-class-seconds.json in the repository.
          shard-plan --results DIR --shards N --out FILE [--whole-under SECONDS]
              Generates a shard plan (quality/test-shards.json) offline from CI's TRX files (the
              coverage-<os> artifact): per-class seconds, balanced; the last shard is the remainder.
          shard-verify --plan FILE --dll TESTS.dll [--dll ...] [--max-seconds N]
              The verify-only CI gate for the shards: reads each built test assembly's methods from
              metadata alone (no test code runs) and fails unless every one runs in exactly one shard
              under VSTest's containment rule; also fails on an unreadable plan or assembly, an assembly
              with no tests, or none given. Names the offending methods.
          shard-filter --plan FILE [--of M] (--check | --project NAME --shard N)
              What test shard N of a plan (quality/test-shards.json) runs of a project: prints none,
              all, or the dotnet test --filter to use. Shard N of N is the remainder: it runs what
              no other shard lists. --check only reads the plan, and fails if it is malformed,
              ambiguous (a class in two shards) or over the filter size budget.
          merge-rule (--pr N | --sha SHA | --all) [--slug OWNER/REPO] [--config FILE]
                     [--post] [--target-url URL] [--summary FILE] [--allow-non-main]
              Judges open pull requests into main against quality/merge-rule.yml: those on the
              numbered one's head, those whose head is SHA, or all of them. Main's CI comes
              first: while the newest product evidence isn't green, or a newer finished run without it
              holds something, every pull request fails but one with an exempt label (main_green). Prints each verdict;
              with --post, also sets each head's merge-rule status to the worst verdict on it
              (unless the workflow already posted the same), and with --summary, appends a
              Markdown table to FILE. A dry run (no --post) changes nothing.
              The evaluator and its rules are this checkout's, so it refuses unless HEAD is
              origin/main's commit with no local changes to them: run it from a freshly
              fetched origin/main checkout, never a pull request's worktree, which would judge
              itself. --allow-non-main judges anyway, with a warning.
          report [--slug OWNER/REPO] [--days N] [--base BRANCH] [--max-logs N] [--out FILE]
                 [--run-url URL]
              The weekly quality report, as Markdown: flaky issues, main's red runs and the tests
              that failed most; pull requests opened, merged and stuck, and their stacks; and
              CI's wall time. Reads GitHub through gh and changes nothing; weekly-report.yml
              posts it on the quality epic. --max-logs (default 30) caps the failed CI test jobs
              whose logs are read for the tests that failed.
          ab-ci-capacity --runners FILE --jobs DIR [--max-queued N] [--max-wait SECONDS] [--min-online N] [--now ISO-8601]
          ab-ci-capacity --live [--repository OWNER/REPO] [--runs N] [--max-queued N] [--max-wait SECONDS] [--min-online N]
              The ab-ci pool's capacity check: --live reads GitHub through gh (administration read required);
              repository defaults to danswett/agent-bridge, runs to 30 per status (1..100). Otherwise FILE is the repository's
              runners (GET actions/runners), DIR holds one jobs JSON per queued or in-progress run. Exits 1 when fewer
              than --min-online (1) ab-ci runners are online, more than --max-queued (0) ab-ci jobs are queued, or one
              has waited longer than --max-wait (60) seconds; set AB_CI_SELF_HOSTED to true only while it exits 0.
              Exit 2 means unreadable input; --live refuses more than 100 runners or jobs in a run. It changes no settings.
          trivy-db [--cache-dir DIR] [--fallback-dir DIR] [--trivy EXE] [--output FILE]
              Download the vulnerability database, falling back to a saved database under 48 hours old.
          release-spacing --releases FILE --now TIMESTAMP
              Reads a complete JSON releases array and an explicit ISO-8601 clock, offline.
              Reports the newest non-draft publication of any version/kind and its age.
              Exits 0 when spacing is clear (or no published release exists), 1 for an age
              under 15 minutes, 2 for invalid/unreadable input. This spacing-only query
              never grants publish permission and never fetches or publishes anything.
          host-build-identity --path FILE
              Prints release or dev from assembly metadata in a DLL or the exact
              lib/app/agent-bridge-host.dll entry of a nupkg. Never loads or executes
              the assembly; does not verify signing or publisher identity.
          nuget-mirror-config --out FILE [--mode generic|ab-ci] [--source-file FILE]
              Offline XML generation only: source text comes verbatim from stdin or a fixture
              file, never an argument. Requires an owned, new output file; applies no settings.
              Default generic mirrors packages AND audit. ab-ci also requires the pinned HTTPS
              host and nuget.org signatures, and clears fallback folders. Existing callers stay unchanged.
          pages-rollback --history FILE
              Evaluate a local GitHub-shaped {total_count, workflow_runs} snapshot; optional
              unreadable:true refuses it. No GitHub reads, deployment or catalog loading.
              JSON: held, fence, reason, loud. Exit 0 is a decision (possibly held);
              exit 2 is a loud input/history refusal. --help shows this help.

        """;

    [Theory]
    [InlineData(null, 2)]
    [InlineData("-h", 0)]
    [InlineData("--help", 0)]
    public void Full_help_and_its_exit_codes_are_unchanged(string? flag, int expected)
    {
        using var output = new StringWriter();
        Assert.Equal(expected, Program.Run(flag is null ? [] : [flag], output));
        Assert.Equal(FullUsage.ReplaceLineEndings("\n") + "\n", output.ToString().ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("select", 0, "\"suites\": []")]
    [InlineData("check", 0, "The catalog is complete.")]
    [InlineData("logcap-alerts", 1, "FAIL: ")]
    [InlineData("silent-revert", 0, "silent-revert needs --base.")]
    [InlineData("flakes", null, "flakes needs --results DIR.")]
    [InlineData("host-shards", null, "host-shards needs --shard.")]
    [InlineData("shard-plan", null, "shard-plan needs --results.")]
    [InlineData("shard-verify", null, "shard-verify needs --plan.")]
    [InlineData("shard-filter", null, "shard-filter needs --plan.")]
    [InlineData("merge-rule", null, "merge-rule needs exactly one of --pr N, --sha SHA or --all.")]
    [InlineData("report", null, "--days 0 is not a count.")]
    [InlineData("ab-ci-capacity", null, "ab-ci-capacity needs --runners FILE.")]
    [InlineData("trivy-db", null, "trivy-db needs --cache-dir or TRIVY_CACHE_DIR.")]
    [InlineData("release-spacing", 2, "spacing undetermined")]
    [InlineData("host-build-identity", 2, "host-build-identity: error:")]
    [InlineData("nuget-mirror-config", 2, "nuget-mirror-config: invalid options/source or unreadable input/unwritable new output.")]
    [InlineData("pages-rollback", 2, "rollback-history-unavailable")]
    public void Every_existing_verb_dispatches_to_its_original_handler(string verb, int? expectedCode, string expectedText)
    {
        Directory.CreateDirectory(Path.Combine(Repo, "quality"));
        File.WriteAllText(Path.Combine(Repo, "quality", "catalog.yml"),
            "no_test_paths: ['docs/**']\nsuites: [{id: probe, kind: static, ring: 0, select: affected, validation_plan: native, " +
            "platforms: [linux-x64], runner: local, status: planned, triggers: ['other/**']}]");
        string[] args = verb switch
        {
            "select" => ["--repo", Repo, "--files", "docs/probe.md"],
            "check" or "logcap-alerts" or "silent-revert" => ["--repo", Repo],
            "report" => ["--slug", "owner/repo", "--days", "0"],
            "trivy-db" => ["--cache-dir", ""],
            _ => []
        };
        using var output = new StringWriter();
        int? code = null;
        var error = Record.Exception(() => code = Program.Run([verb, .. args], output));
        Assert.Equal(expectedCode, code);
        if (expectedCode is null) Assert.IsType<ArgumentException>(error);
        else Assert.Null(error);
        Assert.Contains(expectedText, error?.Message ?? output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void New_commands_are_discovered_without_a_central_list_and_order_is_stable()
    {
        foreach (Type[] types in new[] { new[] { typeof(Zulu), typeof(Alpha) }, new[] { typeof(Alpha), typeof(Zulu) } })
        {
            var registry = new CommandRegistry(types);
            Assert.Equal("first\nalpha\nzulu", registry.Usage);
            Assert.True(registry.TryGet("alpha", out var run));
            using var output = new StringWriter();
            Assert.Equal(7, run(["--new-option", "value"], output));
            Assert.Equal("--new-option,value", output.ToString());
            Assert.False(registry.TryGet("ALPHA", out _));
        }
    }

    [Fact]
    public void Duplicate_verbs_and_incompatible_handlers_fail_at_discovery()
    {
        Assert.Throws<ArgumentException>(() => new CommandRegistry([typeof(Alpha), typeof(Duplicate)]));
        Assert.Throws<ArgumentException>(() => new CommandRegistry([typeof(Invalid)]));
    }

    static class Alpha
    {
        [QualityCommand("alpha", "alpha")]
        static int Run(IReadOnlyList<string> args, TextWriter output) { output.Write(string.Join(',', args)); return 7; }
        [QualityCommand("first", "first", -1)]
        static int First(IReadOnlyList<string> args, TextWriter output) => 0;
    }
    static class Zulu
    {
        [QualityCommand("zulu", "zulu")]
        static int Run(IReadOnlyList<string> args, TextWriter output) => 0;
    }
    static class Duplicate
    {
        [QualityCommand("alpha", "duplicate")]
        static int Run(IReadOnlyList<string> args, TextWriter output) => 0;
    }
    static class Invalid
    {
        [QualityCommand("invalid", "invalid")]
        static void Run() { }
    }
}
