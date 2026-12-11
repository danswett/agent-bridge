using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using static AgentBridge.Quality.MainRed;
namespace AgentBridge.Quality.Tests;
// Pins the behaviours quality/test-main-red.ps1 checked on the legacy detector (#4956).
public class MainRedParityTests
{
    static readonly Run Red = new(100, 100, 1, "failure", "abcdef0123456789");
    static Issue Flaky(int number, string title, string author = "danswett") => new(number, author, "", Title: title);
    static Job Failed(string name, params string[] tests) => new(name, "failure", tests);
    static Comment Entry(long run, int attempt, string test) => new("github-actions", $"main-red: run={run} attempt={attempt} sha=abcdef01\n```\nJob: product\n  {test}\n```");
    static string Classify(IReadOnlyList<Job> jobs, IReadOnlyList<Issue>? flakes, Fake? github = null, IReadOnlySet<string>? previous = null,
        Comment[]? comments = null, Run? recovery = null, Func<Run?>? baseline = null) =>
        MainRedCommand.Classify(Red, null, comments ?? [], jobs, flakes, previous ?? new HashSet<string>(), recovery,
            baseline ?? (() => new(99, 99, 1, "success", "1111111123456789")), github ?? new Fake(), "o/r");
    static string[] Rows(string table) => table.Split('\n').Where(l => l.StartsWith("| ", StringComparison.Ordinal) && !l.StartsWith("| job ", StringComparison.Ordinal))
        .Select(l => l.Split(" | ")).Select(c => $"{c[2]}:{WebUtility.HtmlDecode(c[3][..^2])}").ToArray();
    static string Suspects(string table) => table[(table.IndexOf("\n\nsuspects", StringComparison.Ordinal) + 2)..];

    [Fact]
    public void Rows_put_exact_before_class_only_then_new_infra_and_aggregate()
    {
        var flakes = new[] { Flaky(10, "Flaky: A.B.C.Method"), Flaky(11, "Flaky: DTests.Other") };
        var table = Classify([Failed("product", "A.B.C.Method", "B.DTests.Third", "X.Y.Z"), Failed("app"), new("lab", "failure", [], false), Failed("quality-gate")], flakes);
        Assert.Equal(new[] { "FLAKE:#10 exact", "FLAKE:#11 class-only (DTests)", "NEW:no open flaky issue names it",
            "INFRA:no test failed in its log (build, timeout or runner)", "INFRA:log unreadable", "AGGREGATE:sums the other jobs" }, Rows(table));
        Assert.Contains("\nclassification (#2558): AGGREGATE 1, FLAKE 2, INFRA 2, NEW 1\n", table);
        Assert.Equal(new[] { "UNKNOWN:flaky issues unreadable" }, Rows(Classify([Failed("product", "A.B.C.Method")], null)));
    }

    [Fact]
    public void A_family_matches_standing_alone_from_a_trusted_author_and_unsupported_specs_stay_new()
    {
        var flakes = new[] { Flaky(1, "Flaky: FakeHostTestsX.Other"), Flaky(2, "Flaky: FakeHostTests.Another_method", "stranger"),
            Flaky(3, "Flaky: sign-in.spec.mjs:423 on chromium"), Flaky(4, "answer.spec is flaky"), Flaky(5, "Flaky: QTests.X", "github-actions[bot]") };
        Assert.Equal(new[] { "NEW:no open flaky issue names it", "FLAKE:#3 class-only (sign-in.spec.mjs)", "NEW:no open flaky issue names it",
            "FLAKE:#5 class-only (QTests)" }, Rows(Classify([Failed("pwa", "FakeHostTests.M", "test/sign-in.spec.mjs:80", "test/x.spec.ts:5", "A.QTests.M")], flakes)));
    }

    [Fact]
    public void Repeats_are_marked_and_recurrence_counts_only_entries_after_recovery()
    {
        var flakes = new[] { Flaky(10, "Flaky: A.B.C.Method") };
        var table = Classify([Failed("product", "A.B.C.Method", "X.Y.Z")], flakes, previous: new HashSet<string> { "A.B.C.Method", "X.Y.Z" },
            comments: [Entry(97, 1, "X.Y.Z"), Entry(98, 1, "X.Y.Z"), Entry(99, 1, "X.Y.Z")]);
        Assert.Equal(new[] { "FLAKE-REPEATED:#10 exact; failed again on retry",
            "NEW-REPEATED:no open flaky issue names it; failed again on retry; also in 3 earlier entries of this incident" }, Rows(table));
        var recovery = Red with { Attempt = 2, Conclusion = "success" };
        Assert.DoesNotContain("earlier entr", Classify([Failed("product", "X.Y.Z")], [], comments: [Entry(100, 1, "X.Y.Z")], recovery: recovery));
        Assert.Contains("NEW:no open flaky issue names it; also in 1 earlier entry of this incident",
            Rows(Classify([Failed("product", "X.Y.Z")], [], comments: [Entry(100, 1, "X.Y.Z"), Entry(100, 3, "X.Y.Z")], recovery: recovery)));
    }

    [Fact]
    public void Table_cells_are_sanitized_and_never_change_the_entry_tests()
    {
        var entry = "main-red: run=5 attempt=1 sha=abcdef01\nCI on main: x\n\n```\nJob: product (windows-latest)\n  A.B.C.Method\nJob: quality-gate\n  no test name was found\n```";
        var table = Classify([Failed("p|x", "a@b")], []);
        Assert.Contains("\n| p/x | a&#91;at&#93;b | NEW | no open flaky issue names it |", table);
        Assert.Equal(new[] { "A.B.C.Method" }, MainRedEvidence.EntryTests(entry + "\n" + table));
        Assert.DoesNotContain(table.Split('\n'), l => l.StartsWith("  ", StringComparison.Ordinal));
    }

    [Fact]
    public void Suspects_rank_test_then_product_touches_and_keep_complete_or_unlinked_commits()
    {
        (string, string, int?, string[], bool)[] commits = [("a1a1a1a1a1", "Docs only\nbody", 41, ["docs/readme.md"], false),
            ("b2b2b2b2b2", "Host shutdown rework", 42, ["src/Host/FakeHost.cs"], false),
            ("c3c3c3c3c3", "Tweak", 43, ["tests/X/FakeHostTests.cs", .. Enumerable.Range(1, 99).Select(n => $"docs/{n}.md")], false)];
        var fake = Fake.Suspects(commits);
        Assert.Equal("suspects since green 11111111 (3 commit(s)):\n- c3c3c3c3 #43 Tweak (touches FakeHostTests)\n" +
            "- b2b2b2b2 #42 Host shutdown rework (touches FakeHost)\n- a1a1a1a1 #41 Docs only", Suspects(Classify([Failed("product", "FakeHostTests.A_host_that_stops")], [], fake)));
        Assert.Equal(new[] { "repos/o/r/compare/1111111123456789...abcdef0123456789", "graphql" }, fake.Calls);
        fake = Fake.Suspects([.. commits.Select(c => c with { Item3 = null })]);
        Assert.EndsWith("\n- c3c3c3c3 Tweak\n- b2b2b2b2 Host shutdown rework\n- a1a1a1a1 Docs only", Classify([Failed("product", "FakeHostTests.M")], [], fake));
    }

    [Theory]
    [InlineData("incomplete", "pull request files incomplete", 2)]
    [InlineData("graphql", "pull request files unreadable", 2)]
    [InlineData("null", "pull request files unreadable", 2)]
    [InlineData("20", "comparison coverage incomplete or over 20 commits", 1)]
    [InlineData("21", "comparison coverage incomplete or over 20 commits", 1)]
    [InlineData("compare", "the compare read failed", 1)]
    [InlineData("baseline", "green baseline unreadable", 0)]
    public void Suspects_disclose_unreadable_or_incomplete_evidence(string failure, string reason, int reads)
    {
        var count = failure is "20" or "21" ? int.Parse(failure) : 1;
        var fake = Fake.Suspects([.. Enumerable.Range(1, count).Select(n => (n.ToString("x40"), $"Commit {n}", (int?)n, new[] { "src/A.cs" }, failure == "incomplete"))],
            total: failure is "20" or "21" ? 21 : null);
        if (failure == "graphql") fake.Graph = null;
        if (failure == "null") fake.Graph = """{"data":{"repository":null}}""";
        if (failure == "compare") fake.Compare = null;
        var table = Classify([Failed("product", "A.B.C")], [], fake,
            baseline: failure == "baseline" ? () => throw new InvalidOperationException("private") : null);
        Assert.Equal($"suspects: unavailable ({reason})", Suspects(table));
        Assert.Equal(reads, fake.Calls.Count);
    }

    [Fact]
    public void Suspects_name_the_first_touched_family_alphabetically_and_known_flakes_read_nothing()
    {
        var fake = Fake.Suspects([("d4d4d4d4d4", "Both", 7, ["tests/AlphaTests.cs", "tests/BetaTests.cs"], false)]);
        Assert.EndsWith("- d4d4d4d4 #7 Both (touches AlphaTests)", Classify([Failed("product", "X.BetaTests.M", "X.AlphaTests.M")], [], fake));
        fake = new Fake();
        Assert.Equal(new[] { "FLAKE:#70 exact" }, Rows(Classify([Failed("product", "A.B.C.Method")], [Flaky(70, "Flaky: A.B.C.Method")], fake)));
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public void Historical_reds_classify_as_the_legacy_detector_did()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "fixtures", "main-red-2026-11-23.json")));
        var flakes = fixture.RootElement.GetProperty("flaky").EnumerateArray().Select(f => new Issue(f.GetProperty("number").GetInt32(),
            f.GetProperty("author").GetProperty("login").GetString()!, f.GetProperty("body").GetString()!, Title: f.GetProperty("title").GetString()!)).ToArray();
        var prior = new List<Comment>(); var tally = new SortedDictionary<string, int>(StringComparer.Ordinal); string? fakeHost = null;
        foreach (var entry in fixture.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetString()!))
        {
            var jobs = new List<(string Name, List<string> Tests)>();
            foreach (var line in Regex.Split(entry, @"\r?\n"))
                if (Regex.Match(line, @"^Job( \(post-merge-tier\))?: (.*)$") is { Success: true } job) jobs.Add((job.Groups[2].Value, []));
                else if (jobs.Count > 0 && Regex.Match(line, @"^  (\S.*)$") is { Success: true } test && test.Groups[1].Value != "no test name was found") jobs[^1].Tests.Add(test.Groups[1].Value);
            var table = Classify([.. jobs.Select(j => new Job(j.Name, "failure", j.Tests))], flakes, comments: [.. prior], baseline: () => null);
            foreach (var row in table.Split('\n').Where(l => l.StartsWith("| ", StringComparison.Ordinal) && !l.StartsWith("| job ", StringComparison.Ordinal)).Select(l => l.Split(" | ")))
            {
                var key = row[2] + (row[3].Contains("class-only", StringComparison.Ordinal) ? " class-only" : row[2] == "FLAKE" ? " exact" : "");
                tally[key] = tally.GetValueOrDefault(key) + 1;
                if (row[1].StartsWith("FakeHostTests.", StringComparison.Ordinal)) fakeHost = row[2] + " " + row[3];
            }
            prior.Add(new("github-actions", entry));
        }
        Assert.Equal("AGGREGATE=5 FLAKE class-only=5 FLAKE exact=3 INFRA=8 NEW=7", string.Join(' ', tally.Select(t => $"{t.Key}={t.Value}")));
        Assert.Matches(@"^NEW .*also in 4 earlier entries", fakeHost);
    }

    sealed class Fake : IGitHub
    {
        internal string? Compare, Graph;
        internal readonly List<string> Calls = [];
        internal static Fake Suspects((string Sha, string Message, int? Pr, string[] Files, bool More)[] commits, int? total = null) => new()
        {
            Compare = JsonSerializer.Serialize(new { total_commits = total ?? commits.Length, commits = commits.Select(c => new { sha = c.Sha, commit = new { message = c.Message } }) }),
            Graph = JsonSerializer.Serialize(new { data = new { repository = commits.Select((c, i) => (i, c)).ToDictionary(x => $"c{x.i}", x => Pr(x.c.Pr, x.c.Files, x.c.More)) } })
        };
        static object Pr(int? number, string[] files, bool more) =>
            new { associatedPullRequests = new { nodes = number is null ? [] : new object[] { new { number, files = new { nodes = files.Select(p => new { path = p }), pageInfo = new { hasNextPage = more } } } } } };
        public JsonDocument Rest(string path) { Calls.Add(path); return JsonDocument.Parse(Compare ?? throw new InvalidOperationException("private")); }
        public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables) { Calls.Add("graphql"); return JsonDocument.Parse(Graph ?? throw new InvalidOperationException("private")); }
        public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl) =>
            throw new Xunit.Sdk.XunitException("Classification must never write.");
    }
}
