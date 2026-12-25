namespace AgentBridge.Quality.Tests;

// landing-train (docs/design/landing-train.md, slice T5c): one step a run. GitHub is offline here (pull request lists,
// commits, CI's runs and gates on a tip, and the train's own writes) and the four commands it drives are scripted: each
// has its own tests. Candidates are built by Chain, as landing-candidate writes them.
public sealed class LandingTrainTests
{
    static string Hex(char c) => new(c, 40);
    const string Bot = "ab-train[bot]", Generation = "0123456789abcdef";
    static readonly string Main = "abcdefab" + new string('0', 32), H7 = Hex('7'), H8 = Hex('8'), H9 = Hex('9'), H6 = Hex('6');
    readonly Dictionary<string, string> commits = new() { [Main] = Hex('1') + "  Merge something (#1)\n\nbody" };
    readonly Dictionary<string, string> gates = [];
    // The tips CI ran on: a tip's run id is its place here, so an attempt's jobs are that tip's gates.
    readonly List<string> ran = [];
    int Ran(string tip) { if (!ran.Contains(tip)) ran.Add(tip); return ran.IndexOf(tip) + 1; }
    readonly List<string> open = [], closed = [], writes = [], steps = [];
    // Branches a dead run left: any other landing branch the train deletes before it builds does not exist.
    readonly HashSet<string> left = [];
    // Tips CI has not finished on. Every candidate was opened at Opened, and a run's clock is `age` minutes after it.
    readonly HashSet<string> unfinished = [];
    const string Opened = "2026-01-01T00:00:00Z";
    int made;
    // Closed candidates (by number) whose title carries the deadline's mark.
    readonly HashSet<string> noVerdict = [];

    // A candidate on main: one single-parent commit a member, messages as landing-candidate writes them. Returns its tip.
    string Chain(params string[] members)
    {
        var at = Main;
        foreach (var m in members)
        {
            var sha = (++made).ToString("x40");
            commits[sha] = $"{made.ToString("x39")}f {at} landing: #{m.Split('@')[0]} at {m.Split('@')[1]}";
            at = sha;
        }
        return at;
    }

    (int Exit, string Log) Run(string mode = "on", string verdict = "pending", string plan = "", string failing = "", string land = "landing: complete main=x tree=y", string max = "8", int age = 30, string deadline = "")
    {
        (int, string, string) Gh(IReadOnlyList<string> a)
        {
            var path = a.First(x => x.StartsWith("repos/o/r/", StringComparison.Ordinal))["repos/o/r/".Length..];
            var method = a.Contains("-X") ? a[a.ToList().IndexOf("-X") + 1] : "GET";
            var kind = method == "GET" ? path.StartsWith("pulls?", StringComparison.Ordinal) ? path.Contains("state=open") ? "open" : "closed"
                    : path == "git/ref/heads/main" ? "main" : path.StartsWith("git/commits/", StringComparison.Ordinal) ? "commit" : path.StartsWith("actions/runs/", StringComparison.Ordinal) ? "gates" : path.StartsWith("actions/workflows/ci.yml/runs?head_sha=", StringComparison.Ordinal) ? "runs" : "other"
                : method == "PATCH" && a.Contains("state=closed") ? "close " + path + (a.FirstOrDefault(x => x.StartsWith("title=", StringComparison.Ordinal)) is { } title ? " " + title : "") : method == "DELETE" ? "delete " + path
                : method == "POST" && path.EndsWith("/comments", StringComparison.Ordinal) ? "comment " + path : method == "POST" && path == "pulls" ? "pull " + a.First(x => x.StartsWith("head=", StringComparison.Ordinal)) : "other";
            Assert.NotEqual("other", kind);
            if (kind.StartsWith("delete git/refs/heads/landing", StringComparison.Ordinal) && !failing.Split(' ').Contains("delete") && !left.Remove(kind[22..]) && !open.Any(o => o.Split(' ')[1] == kind[22..]))
                return (1, "{\"message\":\"Reference does not exist\"}", "gh: Reference does not exist (HTTP 422)");
            if (method != "GET") writes.Add(kind);
            if (failing == "gone" && method == "DELETE") return (1, "{\"message\":\"Reference does not exist\"}", "gh: Reference does not exist (HTTP 422)");
            if (failing.Split(' ').Contains(kind.Split(' ')[0])) return (1, "", "gh: refused (HTTP 500)");
            if (kind is "open" or "closed")
            {
                // The filter names the train's login and this repository, so nobody else's landing/ branch is a candidate.
                Assert.Contains($".user.login == \"{Bot}\" and .head.repo.full_name == \"o/r\"", a[^1], StringComparison.Ordinal);
                Assert.Equal(kind == "open", a.Contains("--paginate"));
                // A closed candidate is asked for by its own branch, never found in a page of the repository's pull requests.
                if (kind == "closed") Assert.Matches(@"\Apulls\?base=main&per_page=100&state=closed&head=o:landing/abcdefab-[0-9]+\z", path);
            }
            return (0, kind switch
            {
                "open" => string.Join('\n', open.Select(c => $"{c} {Opened} false")), "closed" => string.Join('\n', closed.Where(c => c.Split(' ')[1] == path.Split("head=o:")[1]).Select(c => $"{c} {Opened} {(noVerdict.Contains(c.Split(' ')[0]) ? "true" : "false")}")), "main" => Main, "commit" => commits[path[12..]],
                "runs" => path.Split("head_sha=")[1].Split('&')[0] is var tip && unfinished.Contains(tip) ? $"{Ran(tip)}:1:in_progress" : $"{Ran(tip)}:1:completed",
                "gates" => gates[ran[int.Parse(path.Split('/')[2]) - 1]], _ when kind.StartsWith("pull ", StringComparison.Ordinal) => "40", _ => "",
            } + "\n", "");
        }
        int Step(string command, IReadOnlyList<string> a, TextWriter o)
        {
            steps.Add(command + " " + string.Join(' ', a));
            if (failing.Split(' ').Contains(command)) return 1;
            if (command == "landing-candidate") left.Add("landing/" + a[a.ToList().IndexOf("--name") + 1]);
            o.WriteLine(command switch
            {
                "landing-plan" => plan.Length == 0 ? "landing: no batch" : $"landing: batch main={Main} generation={Generation} members={plan}",
                "landing-candidate" => $"landing: candidate base={Main} tip={Hex('d')} tree={Hex('e')} members=x branch=landing/{a[a.ToList().IndexOf("--name") + 1]}\n::warning::after the line",
                "landing-verdict" => $"landing: verdict {verdict} pr=#{a[a.ToList().IndexOf("--pr") + 1]} tip={a[a.ToList().IndexOf("--tip") + 1]}: because",
                _ => land,
            });
            return 0;
        }
        using var log = new StringWriter();
        var exit = LandingTrainCommand.Run(["--repository", "o/r", "--repo", "DIR", "--login", Bot, "--mode", mode, "--max", max, .. deadline.Length > 0 ? new[] { "--deadline", deadline } : [], "--output", "OUT"], log, Gh, Step,
            () => DateTimeOffset.Parse(Opened, System.Globalization.CultureInfo.InvariantCulture).AddMinutes(age));
        return (exit, log.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void With_no_candidate_it_plans_builds_and_opens_one()
    {
        var run = Run(plan: $"#7@{H7},#8@{H8}");

        Assert.Equal((0, $"landing-plan --repository o/r --repo DIR --max 8|landing-candidate --repository o/r --main {Main} --members 7@{H7},8@{H8} --name abcdefab-1 --publish on"), (run.Exit, string.Join('|', steps)));
        Assert.Equal(["pull head=landing/abcdefab-1"], writes);
        Assert.EndsWith("landing: opened candidate #40 (landing/abcdefab-1) for #7, #8\n", run.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void No_batch_opens_nothing()
    {
        Assert.Equal((0, 1, 0), (Run().Exit, steps.Count, writes.Count));
    }

    [Fact]
    public void A_pending_candidate_is_left_alone()
    {
        open.Add($"30 landing/abcdefab-1 {Chain("7@" + H7)}");

        Assert.Equal((0, 1, 0), (Run().Exit, steps.Count, writes.Count));
    }

    // What lands is what was judged: the head the verdict was read on, with the members and main its own commits name.
    [Fact]
    public void A_green_candidate_is_landed_at_the_judged_head_with_the_members_its_commits_name_then_closed()
    {
        var tip = Chain("7@" + H7, "8@" + H8);
        open.Add($"30 landing/abcdefab-1 {tip}");

        var run = Run(verdict: "green");

        Assert.Equal((0, $"landing-verdict --repository o/r --pr 30 --main {Main} --tip {tip} --tree {commits[tip].Split(' ')[0]}|landing-land --repository o/r --repo DIR --pr 30 --main {Main} --tip {tip} --members 7@{H7},8@{H8} --output OUT"),
            (run.Exit, string.Join('|', steps)));
        Assert.Equal(["comment issues/30/comments", "delete git/refs/heads/landing/abcdefab-1", "close pulls/30"], writes);
        Assert.Contains("landing: closing candidate #30 (landing/abcdefab-1): landing: complete main=x tree=y\n", run.Log, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("on", "red", "landing: verdict red pr=#30 tip=")]
    [InlineData("on", "void", "landing: verdict void pr=#30 tip=")]
    public void A_red_or_void_candidate_lands_nothing_and_is_closed(string mode, string verdict, string why)
    {
        open.Add($"30 landing/abcdefab-1 {Chain("7@" + H7, "8@" + H8)}");

        var run = Run(mode, verdict);

        Assert.Equal((0, 1, 3), (run.Exit, steps.Count, writes.Count));
        Assert.Contains("landing: closing candidate #30 (landing/abcdefab-1): " + why, run.Log, StringComparison.Ordinal);
    }

    // Shadow is a dry run (the Chief and Engineering, Dec 22): it plans and says what it would build, and writes nothing
    // to GitHub: no branch, and no pull request opened, closed or commented. The fake GitHub here fails any call it does
    // not know, so a scratch branch would fail the test. Candidates a train that was on left open are named and left.
    [Fact]
    public void Shadow_mode_writes_nothing_to_any_pull_request_and_publishes_no_branch()
    {
        open.Add($"30 landing/abcdefab-1 {Chain("7@" + H7)}");
        open.Add($"31 landing/abcdefab-2 {Chain("8@" + H8)}");

        var run = Run("shadow", "green", plan: $"#7@{H7},#8@{H8}");

        Assert.Equal((0, "landing-plan --repository o/r --repo DIR --max 8"), (run.Exit, string.Join('|', steps)));
        Assert.Empty(writes);
        Assert.StartsWith("landing: shadow: candidate #30, #31 is open and is left alone\n", run.Log, StringComparison.Ordinal);
        Assert.EndsWith($"landing: shadow: would build candidate abcdefab-1 on {Main} for #7 at {H7}, #8 at {H8}\n", run.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_stopped_landing_still_closes_the_candidate_and_a_failed_one_fails_the_run()
    {
        open.Add($"30 landing/abcdefab-1 {Chain("7@" + H7)}");
        Assert.Contains("): landing: stopped after 0 of 1: why\n", Run(verdict: "green", land: "landing: stopped after 0 of 1: why").Log, StringComparison.Ordinal);
        Assert.Equal((1, 6), (Run(verdict: "green", failing: "landing-land").Exit, writes.Count));
        // landing-land writes a failure as a workflow annotation: the reason posted is still that line, not an earlier one.
        Assert.Contains("): landing: stopped after 1 of 2: main could not be read\n", Run(verdict: "green", land: "landing: landed #7 at x as y\n::error::landing: stopped after 1 of 2: main could not be read").Log, StringComparison.Ordinal);
    }

    // Closing is resumable: the pull request is closed last, so a write that fails leaves it open for the next run, and a
    // branch that an earlier, interrupted close already deleted does not stop this one.
    [Theory]
    [InlineData("comment", 1, "comment issues/30/comments")]
    [InlineData("delete", 1, "comment issues/30/comments|delete git/refs/heads/landing/abcdefab-1")]
    [InlineData("gone", 0, "comment issues/30/comments|delete git/refs/heads/landing/abcdefab-1|close pulls/30")]
    public void A_close_that_fails_part_way_leaves_the_pull_request_open_and_a_branch_already_gone_is_fine(string failing, int exit, string written)
    {
        open.Add($"30 landing/abcdefab-1 {Chain("7@" + H7)}");

        Assert.Equal((exit, written), (Run(verdict: "red", failing: failing).Exit, string.Join('|', writes)));
    }

    // One candidate at a time: a race that left two keeps the oldest, whatever order GitHub lists them in.
    [Fact]
    public void Of_two_open_candidates_the_newer_is_closed_and_the_older_is_stepped()
    {
        open.Add($"31 landing/abcdefab-2 {Chain("8@" + H8)}");
        open.Add($"30 landing/abcdefab-1 {Chain("7@" + H7)}");

        var run = Run();

        Assert.Equal((0, "comment issues/31/comments|delete git/refs/heads/landing/abcdefab-2|close pulls/31"), (run.Exit, string.Join('|', writes)));
        Assert.StartsWith("landing-verdict --repository o/r --pr 30 ", Assert.Single(steps), StringComparison.Ordinal);
    }

    [Fact]
    public void A_head_the_train_did_not_build_is_closed_unjudged()
    {
        open.Add($"30 landing/abcdefab-1 {Main}");

        var run = Run(verdict: "green");

        Assert.Equal((0, 0, 3), (run.Exit, steps.Count, writes.Count));
        Assert.Contains("its head is not a commit the train built", run.Log, StringComparison.Ordinal);
    }

    void Closed(int number, string verdict, params string[] members)
    {
        var tip = Chain(members);
        closed.Add($"{number} landing/abcdefab-{closed.Count + 1} {tip}");
        gates[tip] = verdict == "red" ? "3 quality-gate=completed=failure app-gate=completed=success" : "3 quality-gate=completed=success app-gate=completed=success";
    }

    // The same failing set is not rebuilt for ever: a red batch is halved, and a member that was red alone is left out.
    [Fact]
    public void After_a_red_batch_the_next_is_its_first_half()
    {
        Closed(22, "red", "6@" + H6, "7@" + H7, "8@" + H8);

        Run(plan: $"#6@{H6},#7@{H7},#8@{H8},#9@{H9}");

        Assert.Contains($" --members 6@{H6},7@{H7} --name abcdefab-2 ", steps[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void A_member_that_was_red_alone_is_left_out_until_main_or_its_head_changes()
    {
        Closed(22, "green", "9@" + H9);
        Closed(21, "red", "6@" + H6);

        Run(plan: $"#6@{H6},#7@{H7},#8@{Hex('a')}", max: "2");

        // The one left out is named to the planner, so it takes no place in the batch, and a new head is another member.
        Assert.Equal(($"landing-plan --repository o/r --repo DIR --max 2 --except 6@{H6}", true), (steps[0], steps[^1].Contains($" --members 7@{H7},8@{Hex('a')} --name abcdefab-3 ", StringComparison.Ordinal)));
        closed.Clear();
        Closed(21, "red", "6@" + Hex('b'));
        Assert.Contains($" --members 6@{H6},7@{H7} ", (Run(plan: $"#6@{H6},#7@{H7}"), steps[^1]).Item2, StringComparison.Ordinal);
    }

    [Fact]
    public void A_batch_that_was_already_green_on_this_main_or_is_all_red_alone_is_not_built_again()
    {
        Closed(22, "green", "7@" + H7, "8@" + H8);
        Assert.Contains("landing: no batch: this batch was already green on this main\n", Run(plan: $"#7@{H7},#8@{H8}").Log, StringComparison.Ordinal);
        Closed(23, "red", "9@" + H9);
        Assert.Contains("landing: no batch: every planned member was red alone on this main\n", Run(plan: $"#9@{H9}").Log, StringComparison.Ordinal);
        Assert.DoesNotContain(steps, s => s.StartsWith("landing-candidate", StringComparison.Ordinal));
        Assert.Empty(writes);
    }

    // A run that died between writing a branch and opening its pull request must not block the name for ever.
    [Fact]
    public void Branches_a_dead_run_left_under_the_next_name_are_deleted_before_it_is_built()
    {
        left.Add("landing-scratch/abcdefab-1");

        var run = Run(plan: $"#7@{H7}");

        Assert.Equal((0, "delete git/refs/heads/landing-scratch/abcdefab-1|pull head=landing/abcdefab-1"), (run.Exit, string.Join('|', writes)));
        Assert.Contains("landing: deleted landing-scratch/abcdefab-1, left by a run that opened no pull request\n", run.Log, StringComparison.Ordinal);
    }

    // The deadline (section 6): a candidate with no verdict would hold the only train, so it is closed, not waited on.
    [Theory]
    [InlineData(90, "", 0)]
    [InlineData(91, "", 3)]
    [InlineData(11, "10", 3)]
    [InlineData(600, "1440", 0)]
    public void A_candidate_still_pending_after_the_deadline_is_closed(int age, string deadline, int written)
    {
        open.Add($"30 landing/abcdefab-1 {Chain("7@" + H7)}");

        var run = Run(age: age, deadline: deadline);

        Assert.Equal((0, 1, written), (run.Exit, steps.Count, writes.Count));
        if (written > 0) Assert.Contains($"landing: closing candidate #30 (landing/abcdefab-1): no verdict {(deadline.Length > 0 ? deadline : "90")} minutes after it was opened (landing: verdict pending pr=#30 ", run.Log, StringComparison.Ordinal);
    }

    // The deadline's close is marked in the candidate's title, and the mark is what counts afterwards, not what CI says of that
    // tip later. Once: the same members are built again, even if the closed run has since gone green (nothing landed).
    // Twice: they count as red on this main, so a batch is halved and one member is left out, and the train goes on.
    [Fact]
    public void Members_closed_without_a_verdict_are_built_once_more_and_the_second_time_count_as_red()
    {
        open.Add($"30 landing/abcdefab-1 {Chain("7@" + H7, "8@" + H8)}");
        Run(age: 91);
        Assert.Equal("close pulls/30 title=landing: candidate abcdefab-1 (no verdict)", writes[^1]);
        open.Clear();

        // Closed by the deadline, and its run ended green afterwards: built again all the same.
        Closed(21, "green", "7@" + H7, "8@" + H8);
        noVerdict.Add("21");
        Assert.Contains($" --members 7@{H7},8@{H8} --name abcdefab-2 ", (Run(plan: $"#7@{H7},#8@{H8}"), steps[^1]).Item2, StringComparison.Ordinal);
        // Not marked, the same green candidate is not built again (a landing that stopped).
        noVerdict.Clear();
        Assert.Contains("landing: no batch: this batch was already green on this main\n", Run(plan: $"#7@{H7},#8@{H8}").Log, StringComparison.Ordinal);

        // A second close without a verdict, the run still unfinished: the batch is halved, as after a red run.
        noVerdict.Add("21");
        Closed(22, "green", "7@" + H7, "8@" + H8);
        noVerdict.Add("22");
        unfinished.Add(closed[^1].Split(' ')[2]);
        var run = Run(plan: $"#7@{H7},#8@{H8}");
        Assert.Contains("landing: #7, #8 got no verdict twice on this main and counts as red here\n", run.Log, StringComparison.Ordinal);
        Assert.Contains($" --members 7@{H7} --name abcdefab-3 ", steps[^1], StringComparison.Ordinal);

        // The builder may drop a planned member, so the count goes by what each candidate was built with: #7 alone, twice,
        // is left out of the plan, whatever else was planned beside it.
        closed.Clear(); noVerdict.Clear();
        foreach (var n in new[] { 23, 24 }) { Closed(n, "green", "7@" + H7); noVerdict.Add(n.ToString()); }
        steps.Clear();
        Run(plan: $"#8@{H8}");
        Assert.Contains($" --except 7@{H7} ", steps[0] + " ", StringComparison.Ordinal);
    }

    // Each candidate of a main is read again on every run that plans, so one main gets a bounded number of them.
    [Fact]
    public void A_main_that_has_had_its_fill_of_candidates_gets_no_more()
    {
        for (var n = 0; n < 100; n++) closed.Add($"{200 + n} landing/abcdefab-{n + 1} {Main}");

        var run = Run(plan: $"#7@{H7}");

        Assert.Equal((0, 0, 0), (run.Exit, steps.Count, writes.Count));
        Assert.EndsWith("landing: no batch: 100 candidates were already built on this main; the train waits for main to move\n", run.Log, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("delete", "the branch landing/abcdefab-1, if an earlier run left it, could not be deleted", 1)]
    [InlineData("open", "the open candidates could not be read", 0)]
    [InlineData("closed", "the closed candidates could not be read", 0)]
    [InlineData("main", "main could not be read", 0)]
    [InlineData("pull", "the pull request for landing/abcdefab-1 could not be opened", 2)]
    public void A_read_or_write_that_fails_is_exit_1_and_a_branch_without_a_pull_request_is_deleted(string failing, string what, int written)
    {
        var run = Run(plan: $"#7@{H7}", failing: failing);

        Assert.Equal((1, written), (run.Exit, writes.Count));
        Assert.EndsWith($"::error::landing-train: {what}; nothing more was done\n", run.Log, StringComparison.Ordinal);
        if (written > 0) Assert.Equal("delete git/refs/heads/landing/abcdefab-1", writes[^1]);
    }

    // The login is the automation App's bot: a person's login can never name a candidate's author.
    [Theory]
    [InlineData("--login", "a-person")]
    [InlineData("--login", "x\" or true or \"[bot]")]
    [InlineData("--mode", "off")]
    [InlineData("--max", "51")]
    [InlineData("--deadline", "9")]
    [InlineData("--deadline", "1441")]
    public void A_bad_argument_is_usage_and_nothing_is_read(string name, string value)
    {
        var args = new Dictionary<string, string> { ["--repository"] = "o/r", ["--repo"] = "DIR", ["--login"] = Bot, ["--mode"] = "on", [name] = value };
        using var log = new StringWriter();

        Assert.Equal(2, LandingTrainCommand.Run([.. args.SelectMany(p => new[] { p.Key, p.Value })], log, _ => throw new InvalidOperationException("no read"), (_, _, _) => throw new InvalidOperationException("no step")));
        Assert.StartsWith("landing-train: usage:", log.ToString(), StringComparison.Ordinal);
    }
}
