namespace AgentBridge.Quality.Tests;

// landing-candidate (docs/design/landing-train.md, slice T3) against a small offline GitHub: refs, commits with a tree and
// parents, and a merges endpoint whose answer per head is a tree ("t.."), "conflict", "nothing" (204) or "error".
public sealed class LandingCandidateTests : IDisposable
{
    static string Hex(char c) => new(c, 40);
    static readonly string Main = Hex('a'), MainTree = Hex('0'), H7 = Hex('7'), H8 = Hex('8'), H9 = Hex('9'), T7 = Hex('b'), T8 = Hex('c'), T9 = Hex('d');
    readonly string summary = Path.GetTempFileName(), outputs = Path.GetTempFileName();
    readonly Dictionary<string, string> refs = new(StringComparer.Ordinal);
    readonly Dictionary<string, (string Tree, string[] Parents)> commits = new(StringComparer.Ordinal);
    readonly List<string> calls = [];
    int made;

    public void Dispose() { File.Delete(summary); File.Delete(outputs); }

    (int Exit, string Log) Run(Dictionary<string, string> merges, string members, string failing = "", string? movedTo = null, bool publish = false, int movedAt = 2)
    {
        refs.Clear(); commits.Clear(); calls.Clear();
        refs["heads/main"] = Main;
        commits[Main] = (MainTree, []);
        var mainReads = 0;
        string New(string tree, params string[] parents) { var sha = (++made).ToString("x40"); commits[sha] = (tree, parents); return sha; }
        string Field(IReadOnlyList<string> a, string name) => a.First(x => x.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..];
        (int, string, string) Gh(IReadOnlyList<string> a)
        {
            var method = a[1] == "-X" ? a[2] : "GET";
            var path = a[method == "GET" ? 1 : 3]["repos/o/r/".Length..];
            var kind = (method, path) switch
            {
                ("GET", "git/ref/heads/main") => "main",
                ("GET", _) when path.StartsWith("git/commits/", StringComparison.Ordinal) => "tree",
                ("POST", "git/refs") => Field(a, "ref").StartsWith("refs/heads/landing-scratch/", StringComparison.Ordinal) ? "scratch" : "publish",
                ("POST", "merges") => "merge",
                ("POST", "git/commits") => "commit",
                ("PATCH", _) => "move",
                ("DELETE", _) => "delete",
                _ => "other",
            };
            calls.Add(kind);
            if (kind == "other" || failing.Split(' ').Contains(kind)) return (1, "", "gh: refused (HTTP 500)");
            switch (kind)
            {
                case "main": return (0, (++mainReads >= movedAt && movedTo is not null ? movedTo : refs["heads/main"]) + "\n", "");
                case "tree": return (0, commits[path["git/commits/".Length..]].Tree + "\n", "");
                case "scratch" or "publish": refs[Field(a, "ref")["refs/".Length..]] = Field(a, "sha"); return (0, "", "");
                case "merge":
                    var answer = merges[Field(a, "head")];
                    if (answer == "conflict") return (1, "", "gh: Merge conflict (HTTP 409)");
                    if (answer == "error") return (1, "", "gh: Server Error (HTTP 502)");
                    if (answer == "nothing") return (0, "", "");
                    // GitHub's merge commit: two parents, on the base branch.
                    var merge = New(answer, refs["heads/" + Field(a, "base")], Field(a, "head"));
                    refs["heads/" + Field(a, "base")] = merge;
                    return (0, $"{merge} {answer}\n", "");
                case "commit": return (0, New(Field(a, "tree"), Field(a, "parents[]")) + "\n", "");
                case "move": Assert.Contains("force=true", a); refs[path["git/refs/".Length..]] = Field(a, "sha"); return (0, "", "");
                default: refs.Remove(path["git/refs/".Length..]); return (0, "", "");
            }
        }
        File.WriteAllText(summary, ""); File.WriteAllText(outputs, "");
        using var log = new StringWriter();
        string[] args = ["--repository", "o/r", "--main", Main, "--members", members, "--name", "abc-1", "--summary", summary, "--output", outputs];
        var exit = LandingCandidateCommand.Run(publish ? [.. args, "--publish", "on"] : args, log, Gh);
        // Whatever happened: no unknown call, main untouched, and no scratch branch left once one was made.
        Assert.DoesNotContain("other", calls);
        Assert.Equal(Main, refs["heads/main"]);
        Assert.DoesNotContain(refs.Keys, r => r.StartsWith("heads/landing-scratch/", StringComparison.Ordinal));
        return (exit, log.ToString().ReplaceLineEndings("\n"));
    }

    // The candidate is main's shape after the squashes: each member one commit, one parent (the tip before it), and the tree
    // GitHub's merge of its head gave. In shadow nothing is left on GitHub.
    [Fact]
    public void Each_member_becomes_one_single_parent_commit_with_its_merge_tree()
    {
        var run = Run(new() { [H7] = T7, [H8] = T8 }, $"7@{H7},8@{H8}");

        var tip = Regex("tip=([0-9a-f]{40})", run.Log);
        var (tree, parents) = commits[tip];
        Assert.Equal((0, T8), (run.Exit, tree));
        var first = Assert.Single(parents);
        Assert.Equal((T7, Main), (commits[first].Tree, Assert.Single(commits[first].Parents)));
        Assert.EndsWith($"landing: candidate base={Main} tip={tip} tree={T8} members=#7@{H7},#8@{H8} branch=none\n", run.Log, StringComparison.Ordinal);
        Assert.Equal($"tip={tip}\ntree={T8}\nbranch=\nmembers=[\"#7@{H7}\",\"#8@{H8}\"]\n", File.ReadAllText(outputs));
        Assert.Equal(["heads/main"], refs.Keys);
        Assert.Equal("main tree scratch merge commit move merge commit move delete", string.Join(' ', calls));
    }

    [Fact]
    public void Publish_creates_the_landing_branch_at_the_tip_when_main_has_not_moved()
    {
        var run = Run(new() { [H7] = T7 }, $"7@{H7}", publish: true);

        Assert.Equal(Regex("tip=([0-9a-f]{40})", run.Log), refs["heads/landing/abc-1"]);
        Assert.EndsWith(" branch=landing/abc-1\n", run.Log, StringComparison.Ordinal);
        Assert.Contains("branch=landing/abc-1\n", File.ReadAllText(outputs), StringComparison.Ordinal);
    }

    [Fact]
    public void A_main_that_moved_while_it_built_publishes_nothing()
    {
        var run = Run(new() { [H7] = T7 }, $"7@{H7}", movedTo: Hex('e'), publish: true);

        Assert.Equal((0, $"landing: no candidate: main moved from {Main} to {Hex('e')}\n", ""), (run.Exit, run.Log, File.ReadAllText(outputs)));
        Assert.DoesNotContain("publish", calls);
    }

    // No call creates a ref only while another ref is unchanged, so main is read again once the branch exists.
    [Fact]
    public void A_main_that_moved_as_the_branch_was_created_takes_the_branch_away_again()
    {
        var run = Run(new() { [H7] = T7 }, $"7@{H7}", movedTo: Hex('e'), publish: true, movedAt: 3);

        Assert.Equal((0, $"landing: no candidate: main moved from {Main} to {Hex('e')}\n", ""), (run.Exit, run.Log, File.ReadAllText(outputs)));
        Assert.Equal("main tree scratch merge commit move main publish main delete delete", string.Join(' ', calls));
        Assert.Equal(["heads/main"], refs.Keys);
    }

    [Fact]
    public void A_published_branch_that_cannot_be_taken_away_fails_the_run_and_is_named()
    {
        var (log, reads) = (new StringWriter(), 0);
        var exit = LandingCandidateCommand.Run(["--repository", "o/r", "--main", Main, "--members", $"7@{H7}", "--name", "abc-1", "--publish", "on"], log,
            a => a.Contains("DELETE") ? (1, "", "refused") : a.Contains("repos/o/r/merges") ? (0, $"{Hex('1')} {T7}", "")
                : a.Contains("repos/o/r/git/ref/heads/main") ? (0, ++reads > 2 ? Hex('e') : Main, "") : (0, a.Contains(".tree.sha") ? MainTree : Hex('2'), ""));

        Assert.Equal(1, exit);
        Assert.Contains("after landing/abc-1 was created, and that branch could not be deleted: delete it by hand; no candidate", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_conflicting_member_is_left_out_and_the_next_builds_on_the_same_tip()
    {
        var run = Run(new() { [H7] = T7, [H8] = "conflict", [H9] = T9 }, $"7@{H7},8@{H8},9@{H9}");

        Assert.Contains("landing: #8 left out: it conflicts with main or an earlier member\n", run.Log, StringComparison.Ordinal);
        Assert.EndsWith($"tree={T9} members=#7@{H7},#9@{H9} branch=none\n", run.Log, StringComparison.Ordinal);
        Assert.Equal(T7, commits[Assert.Single(commits[Regex("tip=([0-9a-f]{40})", run.Log)].Parents)].Tree);
    }

    // "nothing" is GitHub's 204 (the head is already in the base); a merge whose tree is the tip's adds nothing either.
    [Theory]
    [InlineData("nothing", "main tree scratch merge merge commit move delete")]
    [InlineData("same", "main tree scratch merge move merge commit move delete")]
    public void A_member_that_adds_nothing_is_left_out(string answer, string expected)
    {
        var run = Run(new() { [H7] = answer == "same" ? MainTree : answer, [H8] = T8 }, $"7@{H7},8@{H8}");

        Assert.Contains("landing: #7 left out: it adds nothing to the candidate\n", run.Log, StringComparison.Ordinal);
        Assert.EndsWith($"members=#8@{H8} branch=none\n", run.Log, StringComparison.Ordinal);
        Assert.Equal((expected, Main), (string.Join(' ', calls), Assert.Single(commits[Regex("tip=([0-9a-f]{40})", run.Log)].Parents)));
    }

    [Fact]
    public void No_member_taken_is_no_candidate()
    {
        var run = Run(new() { [H7] = "conflict" }, $"7@{H7}", publish: true);

        Assert.Equal(0, run.Exit);
        Assert.EndsWith("landing: no candidate: no member could be taken\n", run.Log, StringComparison.Ordinal);
        Assert.Equal(("", "- landing: no candidate: no member could be taken\n"), (File.ReadAllText(outputs), File.ReadAllText(summary)));
    }

    // Fail closed: a failure that is not a conflict stops the build, publishes nothing, and still deletes the scratch branch.
    [Theory]
    [InlineData("main", "main could not be read; nothing was built", "main")]
    [InlineData("tree", "main's tree could not be read; nothing was built", "main tree")]
    [InlineData("scratch", "the scratch branch landing-scratch/abc-1 could not be created; nothing was built", "main tree scratch")]
    [InlineData("commit", "the candidate's commit for #7 could not be written; no candidate", "main tree scratch merge commit delete")]
    [InlineData("move", "the scratch branch could not be moved after #7; no candidate", "main tree scratch merge commit move delete")]
    [InlineData("publish", "the branch landing/abc-1 could not be created; no candidate", "main tree scratch merge commit move main publish delete")]
    public void A_failed_read_or_write_fails_the_run_and_publishes_nothing(string failing, string error, string expected)
    {
        var run = Run(new() { [H7] = T7 }, $"7@{H7}", failing: failing, publish: true);

        Assert.Equal((1, expected, ""), (run.Exit, string.Join(' ', calls), File.ReadAllText(outputs)));
        Assert.Contains($"::error::landing-candidate: {error}\n", run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain(refs.Keys, r => r.StartsWith("heads/landing/", StringComparison.Ordinal));
    }

    [Fact]
    public void A_merge_GitHub_fails_for_another_reason_than_a_conflict_is_not_a_verdict_on_the_member()
    {
        var run = Run(new() { [H7] = T7, [H8] = "error" }, $"7@{H7},8@{H8}", publish: true);

        Assert.Equal(1, run.Exit);
        Assert.Contains("::error::landing-candidate: #8 could not be merged into the scratch branch; no candidate\n", run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("left out", run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("publish", calls);
    }

    [Fact]
    public void A_scratch_branch_that_cannot_be_deleted_is_named()
    {
        var log = new StringWriter();
        var exit = LandingCandidateCommand.Run(["--repository", "o/r", "--main", Main, "--members", $"7@{H7}", "--name", "abc-1"], log,
            a => a.Contains("DELETE") ? (1, "", "refused") : a.Contains("repos/o/r/merges") ? (1, "", "gh: Merge conflict (HTTP 409)") : (0, a.Contains(".tree.sha") ? MainTree : Main, ""));

        Assert.Equal(0, exit);
        Assert.Contains("::warning::landing-candidate: the scratch branch landing-scratch/abc-1 could not be deleted: delete it by hand", log.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--members", "7")]
    [InlineData("--members", "7@1111111111111111111111111111111111111111,7@2222222222222222222222222222222222222222")]
    [InlineData("--members", "0@1111111111111111111111111111111111111111")]
    [InlineData("--main", "main")]
    [InlineData("--name", "../x")]
    [InlineData("--name", "Main")]
    [InlineData("--publish", "yes")]
    public void A_bad_argument_is_usage_and_nothing_is_read(string name, string value)
    {
        var args = new Dictionary<string, string> { ["--repository"] = "o/r", ["--main"] = Main, ["--members"] = $"7@{H7}", ["--name"] = "abc-1", [name] = value };
        using var log = new StringWriter();

        Assert.Equal(2, LandingCandidateCommand.Run([.. args.SelectMany(p => new[] { p.Key, p.Value })], log, _ => throw new InvalidOperationException("no read")));
        Assert.StartsWith("landing-candidate: usage:", log.ToString(), StringComparison.Ordinal);
    }

    static string Regex(string pattern, string text) => System.Text.RegularExpressions.Regex.Match(text, pattern).Groups[1].Value;
}
