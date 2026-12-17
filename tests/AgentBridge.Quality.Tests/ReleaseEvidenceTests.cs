using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class ReleaseEvidenceTests
{
    const string Sha = "0123456789abcdef0123456789abcdef01234567";
    const string Other = "abcdef0123456789abcdef0123456789abcdef01";

    static object Job(string name, string conclusion = "success", string status = "completed", string head = Sha, long id = 0) =>
        new { id = id == 0 ? Math.Abs(name.GetHashCode(StringComparison.Ordinal)) + 10L : id, name, head_sha = head, status, conclusion = status == "completed" ? conclusion : null };

    static List<object> WholeRing() =>
    [
        Job("plan", id: 5),
        .. Enumerable.Range(1, 4).Select(k => Job($"product (ubuntu-latest, {k}/4)")),
        .. Enumerable.Range(1, 9).Select(k => Job($"product (windows-latest, {k}/9)")),
        Job("product-complete"), Job("light-node"), Job("light-dotnet"), Job("light-pwa"), Job("ha-integration"),
        Job("app (win-x64)"), Job("quality-gate"),
    ];

    sealed class Fixture
    {
        public object? Run = new { id = 42, head_sha = Sha, status = "completed", conclusion = "success" };
        public List<object> Jobs = WholeRing();
        public int? TotalCount;
        public string Ring = "whole-ring=true";
        public string? Fail;
        public List<string> Calls = [];
        public string Gh(IReadOnlyList<string> args)
        {
            var path = args[1];
            Calls.Add(path);
            if (Fail is not null && path.Contains(Fail, StringComparison.Ordinal)) throw new InvalidOperationException("gh api failed (1); no retry was attempted.");
            if (path.StartsWith("repos/o/r/actions/workflows/ci.yml/runs?", StringComparison.Ordinal))
                return JsonSerializer.Serialize(new { workflow_runs = Run is null ? [] : new[] { Run } });
            if (path == "repos/o/r/actions/runs/42/jobs?filter=latest&per_page=100")
                return JsonSerializer.Serialize(new { total_count = TotalCount ?? Jobs.Count, jobs = Jobs });
            if (path == "repos/o/r/check-runs/5/annotations?per_page=100")
                return JsonSerializer.Serialize(new object[] { new { title = "plan-base", message = $"base={Other} relied-parent=none" }, new { title = "plan-ring", message = Ring } });
            throw new InvalidOperationException($"unexpected {path}");
        }
        public (int Code, string Output, string Outputs, string Summary) Check(params string[] args)
        {
            var dir = Directory.CreateTempSubdirectory();
            try
            {
                var outputs = Path.Combine(dir.FullName, "out"); var summary = Path.Combine(dir.FullName, "summary");
                using var writer = new StringWriter(CultureInfo.InvariantCulture);
                var code = ReleaseEvidence.Run(args.Length == 0 ? ["--sha", Sha] : args, writer, Gh,
                    name => name switch { "GITHUB_REPOSITORY" => "o/r", "GITHUB_OUTPUT" => outputs, "GITHUB_STEP_SUMMARY" => summary, _ => null });
                return (code, writer.ToString(), File.Exists(outputs) ? File.ReadAllText(outputs) : "", File.Exists(summary) ? File.ReadAllText(summary) : "");
            }
            finally { dir.Delete(true); }
        }
        public string Skips() { var r = Check(); Assert.Equal(0, r.Code); return r.Outputs.Split('\n')[0]; }
    }

    [Fact]
    public void A_whole_ring_green_R0_at_the_commit_is_evidence_for_every_x64_family()
    {
        var f = new Fixture();
        var (code, output, outputs, summary) = f.Check();
        Assert.Equal(0, code);
        Assert.Equal("release-skip=[\"product-x64\",\"light-node\",\"light-dotnet\",\"light-pwa\",\"ha-integration\"]\nevidence-run=42\n", outputs);
        Assert.Contains("R0 run 42 ran product-x64, light-node", output, StringComparison.Ordinal);
        Assert.Contains("| light-pwa | R0 ran it whole and green (run 42) |", summary, StringComparison.Ordinal);
        Assert.Contains("[run 42](https://github.com/o/r/actions/runs/42)", summary, StringComparison.Ordinal);
        Assert.Equal($"repos/o/r/actions/workflows/ci.yml/runs?head_sha={Sha}&branch=main&event=push&per_page=1", f.Calls[0]);
    }

    [Fact]
    public void Anything_short_of_exact_whole_green_evidence_fails_closed_for_that_family_or_all()
    {
        const string None = "release-skip=[]";
        Assert.Equal(None, new Fixture { Run = null }.Skips());
        Assert.Equal(None, new Fixture { Run = new { id = 42, head_sha = Other, status = "completed", conclusion = "success" } }.Skips());
        Assert.Equal(None, new Fixture { Run = new { id = 42, head_sha = Sha, status = "completed", conclusion = "failure" } }.Skips());
        Assert.Equal(None, new Fixture { Run = new { id = 42, head_sha = Sha, status = "in_progress", conclusion = (string?)null } }.Skips());
        Assert.Equal(None, new Fixture { Ring = "whole-ring=false" }.Skips());
        Assert.Equal(None, new Fixture { TotalCount = 101 }.Skips());
        // A job of a rerun on another head, even one outside every family.
        var moved = new Fixture(); moved.Jobs[^1] = Job("quality-gate", head: Other);
        Assert.Equal(None, moved.Skips());
        // A plan that predates the plan-ring notice records none.
        var unrecorded = new Fixture();
        string Unrecorded(IReadOnlyList<string> a) => a[1].Contains("/annotations", StringComparison.Ordinal) ? "[]" : unrecorded.Gh(a);
        using (var w = new StringWriter())
        {
            var dir = Directory.CreateTempSubdirectory();
            var outputs = Path.Combine(dir.FullName, "out");
            Assert.Equal(0, ReleaseEvidence.Run(["--sha", Sha], w, Unrecorded, n => n == "GITHUB_OUTPUT" ? outputs : n == "GITHUB_REPOSITORY" ? "o/r" : null));
            Assert.StartsWith(None, File.ReadAllText(outputs), StringComparison.Ordinal);
            dir.Delete(true);
        }

        // One family short: only that family runs.
        var skipped = new Fixture(); skipped.Jobs[skipped.Jobs.FindIndex(j => Name(j) == "light-pwa")] = Job("light-pwa", "skipped");
        Assert.Equal("release-skip=[\"product-x64\",\"light-node\",\"light-dotnet\",\"ha-integration\"]", skipped.Skips());
        var missing = new Fixture(); missing.Jobs.RemoveAll(j => Name(j) == "ha-integration");
        Assert.Equal("release-skip=[\"product-x64\",\"light-node\",\"light-dotnet\",\"light-pwa\"]", missing.Skips());
        var shard = new Fixture(); shard.Jobs.RemoveAll(j => Name(j) == "product (windows-latest, 7/9)");
        Assert.Equal("release-skip=[\"light-node\",\"light-dotnet\",\"light-pwa\",\"ha-integration\"]", shard.Skips());
        var cancelled = new Fixture(); cancelled.Jobs[cancelled.Jobs.FindIndex(j => Name(j) == "product (ubuntu-latest, 2/4)")] = Job("product (ubuntu-latest, 2/4)", "cancelled");
        Assert.DoesNotContain("product-x64", cancelled.Skips(), StringComparison.Ordinal);
        var twice = new Fixture(); twice.Jobs.Add(Job("product (windows-latest, 3/9)", id: 999));
        Assert.DoesNotContain("product-x64", twice.Skips(), StringComparison.Ordinal);
        // Consistent but too few shards: N is ci.yml's, not the run's.
        var fewer = new Fixture(); fewer.Jobs.RemoveAll(j => Name(j).StartsWith("product (ubuntu-latest", StringComparison.Ordinal)); fewer.Jobs.Add(Job("product (ubuntu-latest, 1/1)"));
        Assert.DoesNotContain("product-x64", fewer.Skips(), StringComparison.Ordinal);
        var extra = new Fixture(); extra.Jobs.Add(Job("product (windows-latest, 10/9)"));
        Assert.DoesNotContain("product-x64", extra.Skips(), StringComparison.Ordinal);
        var unfinished = new Fixture(); unfinished.Jobs[unfinished.Jobs.FindIndex(j => Name(j) == "light-node")] = Job("light-node", status: "in_progress");
        Assert.DoesNotContain("light-node", unfinished.Skips(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_read_failure_gives_no_evidence_and_bad_arguments_write_nothing()
    {
        var failed = new Fixture { Fail = "/jobs?" };
        var (code, _, outputs, summary) = failed.Check();
        Assert.Equal(0, code);
        Assert.Equal("release-skip=[]\nevidence-run=\n", outputs);
        Assert.Contains("runs: R0 unreadable", summary, StringComparison.Ordinal);

        var bad = new Fixture().Check("--sha", "HEAD");
        Assert.Equal(1, bad.Code); Assert.Equal("", bad.Outputs); Assert.Empty(new Fixture().Calls);
        Assert.Equal(1, new Fixture().Check("--sha", Sha, "--repository", "not a repo").Code);
    }

    [Fact]
    [Trait("Category", "Process")]
    public void The_shard_counts_are_ci_yml_product_names()
    {
        var ci = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"));
        Assert.Contains("format('{0}, {1}/{2}', matrix.os, matrix.shard, matrix.os == 'windows-latest' && 9 || 4)", ci, StringComparison.Ordinal);
        Assert.Equal([("ubuntu-latest", 4), ("windows-latest", 9)], ReleaseEvidence.ProductSystems);
    }

    static string Name(object job) => (string)job.GetType().GetProperty("name")!.GetValue(job)!;
}
