using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

// landing-land (docs/design/landing-train.md, slice T5b) against an offline GitHub with a main ref that merges move. The
// candidate is main -> C1 (tree T1, #7) -> Tip (tree T2, #8), tested as pull request #9. Members are judged by the real
// arm-check on its clear fixture, so both have the fixture's head.
public sealed class LandingLandTests : IDisposable
{
    static string Hex(char c) => new(c, 40);
    const string Head = "1111111111111111111111111111111111111111", Main = "abcdefabcdefabcdefabcdefabcdefabcdefabcd", Poster = "agent-bridge-merge-rule";
    const string Generation = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    static readonly string C1 = Hex('2'), Tip = Hex('3'), T1 = Hex('4'), T2 = Hex('5'), Tested = Hex('6'), M7 = Hex('7'), M8 = Hex('8'), Else = Hex('e');
    static readonly string Root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    readonly string summary = Path.GetTempFileName(), outputs = Path.GetTempFileName();
    readonly List<string> calls = [];

    public void Dispose() { File.Delete(summary); File.Delete(outputs); }

    // change edits member N's snapshot. squash: the tree GitHub's squash of #7 and #8 gets. racedAfter: the member after
    // whose merge something else writes main. failing: a call kind, or "merge8", that GitHub refuses. built: the members
    // the candidate's commits name, where they are not the ones asked for. madeOn: the parent of #7's squash, where it
    // is not main. later edits #8's snapshot as it is read again after #7 has merged.
    (int Exit, string Log, string Calls) Run(Action<int, JsonNode, JsonNode>? change = null, string gates = "3 quality-gate=completed=success app-gate=completed=success", string? squash = null, int racedAfter = 0,
        string failing = "", string? tipParents = null, string mainNow = Main + " SUCCESS " + Generation, string members = "7@" + Head + ",8@" + Head, string? built = null, string? madeOn = null, Action<JsonNode>? later = null)
    {
        var main = Main;
        var trees = (squash ?? $"{T1} {T2}").Split(' ');
        var wrote = (built ?? members).Split(',').Select(m => $"landing: #{m.Split('@')[0]} at {m.Split('@')[1]}").ToArray();
        var commits = new Dictionary<string, string> { [C1] = $"{T1} {Main} {wrote[0]}", [Tip] = $"{T2} {tipParents ?? C1} {wrote[^1]}", [Tested] = $"{T2} {Main},{Tip}", [M7] = trees[0] + " " + (madeOn ?? Main), [M8] = trees[1] + " " + M7 };
        (int, string, string) Gh(IReadOnlyList<string> a)
        {
            var all = string.Join(' ', a);
            var path = a[1].StartsWith("repos/o/r/", StringComparison.Ordinal) ? a[1]["repos/o/r/".Length..] : "";
            var kind = all.Contains("query=@") ? "snapshot" : all.Contains("mergePullRequest(") ? "merge" + a.First(x => x.StartsWith("id=PR_", StringComparison.Ordinal))[6..]
                : all.Contains("merge-rule-generation") ? "still" : path == "pulls/9" ? "pull" : path == "git/ref/heads/main" ? "main"
                : path.StartsWith("git/commits/", StringComparison.Ordinal) ? "commit" : path.StartsWith("actions/runs/1/attempts/1/jobs?", StringComparison.Ordinal) ? "gates"
                : path.StartsWith($"actions/workflows/ci.yml/runs?head_sha={Tip}&", StringComparison.Ordinal) ? "runs" : "other";
            calls.Add(kind);
            if (kind == "other" || failing.Split(' ').Contains(kind) || (kind == "main" && failing == "main-after" && main != Main)) return (1, "", "gh: refused (HTTP 500)\nmore");
            switch (kind)
            {
                case "pull": return (0, $"open landing/abc-1 {Tip} main o/r {Tested}\n", "");
                case "main": return (0, main + "\n", "");
                case "gates": return (0, gates + "\n", "");
                case "runs": return (0, "1:1:completed\n", "");
                case "commit": return (0, (a[3].Contains("parents", StringComparison.Ordinal) ? commits[path[12..]] : commits[path[12..]].Split(' ')[0]) + "\n", "");
                case "still":
                    var now = mainNow.Split(' ');
                    return (0, new JsonObject { ["data"] = new JsonObject { ["repository"] = new JsonObject { ["main"] = new JsonObject { ["target"] = new JsonObject { ["oid"] = now[0],
                        ["status"] = new JsonObject { ["context"] = new JsonObject { ["state"] = now[1], ["description"] = now[2], ["creator"] = new JsonObject { ["login"] = Poster } } } } } } } }.ToJsonString(), "");
                case "snapshot":
                    var number = int.Parse(a.First(x => x.StartsWith("number=", StringComparison.Ordinal))[7..]);
                    var pr = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "tests", "AgentBridge.Quality.Tests", "Fixtures", "arm-check-clear.json")))!;
                    pr["id"] = "PR_" + number; pr["mergeStateStatus"] = "CLEAN"; pr["autoMergeRequest"] = null;
                    pr["commits"]!["nodes"]![0]!["commit"]!["status"]!["contexts"]!.AsArray().First(s => (string?)s!["context"] == "merge-rule")!["targetUrl"] = "https://run/1?generation=" + Generation[..16];
                    // After a merge main is the commit that merge made, which has no checkpoint yet.
                    var target = main != Main ? new JsonObject { ["oid"] = main, ["status"] = null }
                        : new JsonObject { ["oid"] = Main, ["status"] = new JsonObject { ["context"] = new JsonObject { ["state"] = "SUCCESS", ["description"] = Generation, ["creator"] = new JsonObject { ["login"] = Poster } } } };
                    if (main == Main) change?.Invoke(number, pr, target); else later?.Invoke(pr);
                    return (0, new JsonObject { ["data"] = new JsonObject { ["repository"] = new JsonObject { ["pullRequest"] = pr, ["main"] = new JsonObject { ["target"] = target } } } }.ToJsonString(), "");
                default:
                    Assert.Contains("head=" + Head, a);
                    var made = kind == "merge7" ? M7 : M8;
                    main = racedAfter == int.Parse(kind[5..]) ? Else : made;
                    return (0, made + "\n", "");
            }
        }
        calls.Clear();
        File.WriteAllText(summary, ""); File.WriteAllText(outputs, "");
        using var log = new StringWriter();
        var exit = LandingLandCommand.Run(["--repository", "o/r", "--repo", Root, "--pr", "9", "--main", Main, "--tip", Tip, "--members", members, "--summary", summary, "--output", outputs], log, Gh,
            (dir, repository) => Generation);
        Assert.DoesNotContain("other", calls);
        // Nothing is merged before every check has been read: the first merge comes after the last "still".
        var merge = calls.FindIndex(c => c.StartsWith("merge", StringComparison.Ordinal));
        Assert.True(merge == -1 || (calls.Contains("still") && merge > calls.LastIndexOf("still")));
        return (exit, log.ToString().ReplaceLineEndings("\n"), string.Join(' ', calls));
    }

    string Facts(bool complete, params string[] landed) =>
        $"landed=[{string.Join(',', landed.Select(l => $"{{\"pr\":{l.Split('=')[0]},\"head\":\"{Head}\",\"commit\":\"{l.Split('=')[1]}\"}}"))}]\ncomplete={(complete ? "true" : "false")}\nmain={Main}\ngeneration=";

    [Fact]
    public void It_lands_the_members_in_order_and_main_ends_as_the_candidates_tree()
    {
        var run = Run();

        Assert.Equal((0, "commit commit pull main commit runs gates runs snapshot snapshot still merge7 main commit snapshot merge8 main commit"), (run.Exit, run.Calls));
        // Between the two, #8 is judged again: arm-check's only objection is that main, now #7's merge, has no checkpoint.
        Assert.Contains($"landing: landed #7 at {Head} as {M7}\n#8 arm: no reason=merge-rule main's merge-rule-generation checkpoint is missing or unreadable", run.Log, StringComparison.Ordinal);
        Assert.EndsWith($"\nlanding: landed #8 at {Head} as {M8}\nlanding: complete main={M8} tree={T2}\n", run.Log, StringComparison.Ordinal);
        Assert.Equal((Facts(true, "7=" + M7, "8=" + M8) + Generation + "\n", $"- landing: complete main={M8} tree={T2}\n"), (File.ReadAllText(outputs), File.ReadAllText(summary)));
    }

    // The fence: after a merge, main must be that merge's commit. Something else wrote main after #7, so #8 is not merged.
    [Fact]
    public void A_main_someone_else_wrote_mid_run_stops_the_landing_at_the_first_miss()
    {
        var run = Run(racedAfter: 7);

        Assert.Equal((0, Facts(false, "7=" + M7) + Generation + "\n"), (run.Exit, File.ReadAllText(outputs)));
        Assert.EndsWith($"landing: stopped after 1 of 2: main is {Else}, not #7's merge commit {M7}: something else wrote main after it\n", run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("merge8", run.Calls, StringComparison.Ordinal);
    }

    // The after-check: main is read again after the last squash. Something else wrote main then, so the batch is not
    // complete, whatever landed, and no checkpoint may be carried for it.
    [Fact]
    public void A_main_someone_else_wrote_after_the_last_squash_is_not_complete()
    {
        var run = Run(racedAfter: 8);

        Assert.Equal((0, Facts(false, "7=" + M7, "8=" + M8) + Generation + "\n"), (run.Exit, File.ReadAllText(outputs)));
        Assert.EndsWith($"landing: stopped after 2 of 2: main is {Else}, not #8's merge commit {M8}: something else wrote main after it\n", run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("landing: complete", run.Log, StringComparison.Ordinal);
    }

    // The step trees are the candidate's, read before any merge. A squash with another tree stops the landing there, and
    // after the last member that is the after-check: main's tree is not the tree that was tested. On the expected parent
    // that is GitHub's squash differing from the candidate's, and is not said as a race.
    [Theory]
    [InlineData(true, "stopped after 1 of 2: #7's merge commit has tree eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee, not the candidate's 4444444444444444444444444444444444444444 at that step, on the expected parent: GitHub's squash is not the candidate's")]
    [InlineData(false, "stopped after 2 of 2: #8's merge commit has tree eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee, not the candidate's 5555555555555555555555555555555555555555 at that step, on the expected parent: GitHub's squash is not the candidate's")]
    public void A_squash_whose_tree_is_not_the_candidates_at_that_step_stops_the_landing(bool first, string line)
    {
        var run = Run(squash: first ? $"{Else} {T2}" : $"{T1} {Else}");

        Assert.Equal((0, !first), (run.Exit, run.Calls.Contains("merge8", StringComparison.Ordinal)));
        Assert.EndsWith($"landing: {line}\n", run.Log, StringComparison.Ordinal);
        Assert.Contains("complete=false\n", File.ReadAllText(outputs), StringComparison.Ordinal);
    }

    // O6's race is judged on the squash commit itself, and needs both: another parent and another tree. It is said as
    // that even when main has moved on since, so it is never counted as the later write a right squash can be followed by.
    [Theory]
    [InlineData(0, "")]
    [InlineData(7, "; main is now eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee")]
    public void A_squash_made_on_another_parent_with_another_tree_is_the_race_whatever_main_is_now(int racedAfter, string after)
    {
        var run = Run(squash: $"{Else} {T2}", madeOn: Tested, racedAfter: racedAfter);

        Assert.Equal(0, run.Exit);
        Assert.EndsWith($"landing: stopped after 1 of 2: raced: #7's merge commit was made on {Tested}, not {Main}, and has tree {Else}, not the candidate's {T1} at that step{after}\n", run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("merge8", run.Calls, StringComparison.Ordinal);
    }

    // Another parent with the candidate's tree is still not the main the next merge was tested on: it stops, not as a race.
    [Fact]
    public void A_squash_made_on_another_parent_with_the_candidates_tree_stops_and_is_not_said_as_a_race()
    {
        var run = Run(madeOn: Tested);

        Assert.Equal(0, run.Exit);
        Assert.EndsWith($"landing: stopped after 1 of 2: #7's merge commit was made on {Tested}, not {Main}, though its tree is the candidate's at that step\n", run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("raced", run.Log, StringComparison.Ordinal);
    }

    // The candidate's commits name the member and head each was built from. A list in another order, or with a head
    // that moved since, is not what the ring tested: nothing is merged, and nothing but the candidate is read.
    [Theory]
    [InlineData("8@1111111111111111111111111111111111111111,7@1111111111111111111111111111111111111111", "7@1111111111111111111111111111111111111111,8@1111111111111111111111111111111111111111", "is not #7 at 1111111111111111111111111111111111111111")]
    [InlineData("7@1111111111111111111111111111111111111111,8@1111111111111111111111111111111111111111", "7@1111111111111111111111111111111111111111,8@9999999999999999999999999999999999999999", "is not #8 at 1111111111111111111111111111111111111111")]
    public void Members_the_candidate_was_not_built_from_in_its_order_land_nothing(string members, string built, string reason)
    {
        var run = Run(members: members, built: built);

        Assert.Equal((0, "commit"), (run.Exit, run.Calls));
        Assert.Contains($"landing: stopped after 0 of 2: the candidate's commit {Tip} {reason}: the members are not the ones the candidate was built from, in its order\n", run.Log, StringComparison.Ordinal);
        Assert.StartsWith("landed=[]\ncomplete=false\n", File.ReadAllText(outputs), StringComparison.Ordinal);
    }

    public static TheoryData<string, Action<int, JsonNode, JsonNode>?, string, string?, string> Refusals => new()
    {
        { "the verdict is not green", null, "3 quality-gate=completed=failure app-gate=completed=success", null, Main + " SUCCESS " + Generation },
        { $"#8: arm-check did not say yes at {Head}", (n, pr, _) => { if (n == 8) pr["isDraft"] = true; }, "3 quality-gate=completed=success app-gate=completed=success", null, Main + " SUCCESS " + Generation },
        { "#7: it is armed for GitHub's auto-merge", (n, pr, _) => { if (n == 7) pr["autoMergeRequest"] = new JsonObject(); }, "3 quality-gate=completed=success app-gate=completed=success", null, Main + " SUCCESS " + Generation },
        { "#8: GitHub's merge state is BLOCKED", (n, pr, _) => { if (n == 8) pr["mergeStateStatus"] = "BLOCKED"; }, "3 quality-gate=completed=success app-gate=completed=success", null, Main + " SUCCESS " + Generation },
        { $"#8: its snapshot read main at {Hex('e')}", (n, _, target) => { if (n == 8) target["oid"] = Hex('e'); }, "3 quality-gate=completed=success app-gate=completed=success", null, Main + " SUCCESS " + Generation },
        { $"the candidate's commit {Hex('3')} is not a single-parent commit", null, "3 quality-gate=completed=success app-gate=completed=success", $"{Hex('2')},{Hex('9')}", Main + " SUCCESS " + Generation },
        { $"the candidate's commits lead to {Hex('2')}, not to main at {Main}, in 1 steps", null, "3 quality-gate=completed=success app-gate=completed=success", "one-member", Main + " SUCCESS " + Generation },
        { "main or its generation moved since the verdict was read (", null, "3 quality-gate=completed=success app-gate=completed=success", null, Main + " FAILURE " + Generation },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Nothing_is_merged_unless_the_candidate_the_verdict_every_member_and_main_all_hold(string reason, Action<int, JsonNode, JsonNode>? change, string gates, string? tipParents, string mainNow)
    {
        var run = tipParents == "one-member" ? Run(change, gates, mainNow: mainNow, members: "7@" + Head) : Run(change, gates, tipParents: tipParents, mainNow: mainNow);

        Assert.Equal(0, run.Exit);
        Assert.Contains($"landing: stopped after 0 of {(tipParents == "one-member" ? 1 : 2)}: {reason}", run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("merge", run.Calls, StringComparison.Ordinal);
        Assert.StartsWith("landed=[]\ncomplete=false\n", File.ReadAllText(outputs), StringComparison.Ordinal);
    }

    // #9748: a later member is judged again just before its merge, on an unchanged head. A guard that changed while the
    // first member landed stops the landing there; main having moved inside the batch, and GitHub still computing, do not.
    [Theory]
    [InlineData("draft", "arm-check now says: ")]
    [InlineData("armed", "it is now armed for GitHub's auto-merge")]
    [InlineData("BLOCKED", "GitHub's merge state is now BLOCKED")]
    [InlineData("head", "its head is now 9999999999999999999999999999999999999999")]
    [InlineData("retagged", "its merge-rule success is no longer the one judged against generation 0123456789abcdef")]
    [InlineData("untagged", "its merge-rule success is no longer the one judged against generation 0123456789abcdef")]
    public void A_later_member_whose_guards_changed_while_an_earlier_one_landed_is_not_merged(string what, string reason)
    {
        var run = Run(later: pr =>
        {
            if (what == "draft") pr["isDraft"] = true;
            else if (what == "armed") pr["autoMergeRequest"] = new JsonObject();
            else if (what == "head") pr["headRefOid"] = Hex('9');
            else if (what is "retagged" or "untagged")
                pr["commits"]!["nodes"]![0]!["commit"]!["status"]!["contexts"]!.AsArray().First(s => (string?)s!["context"] == "merge-rule")!["targetUrl"] = "https://run/2" + (what == "retagged" ? "?generation=fedcba9876543210" : "");
            else pr["mergeStateStatus"] = what;
        });

        Assert.Equal((0, Facts(false, "7=" + M7) + Generation + "\n"), (run.Exit, File.ReadAllText(outputs)));
        Assert.Contains($"landing: stopped after 1 of 2: #8: {reason}", run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("merge8", run.Calls, StringComparison.Ordinal);
    }

    [Fact]
    public void A_later_member_GitHub_is_still_computing_is_merged()
    {
        var run = Run(later: pr => pr["mergeStateStatus"] = "UNKNOWN");

        Assert.Equal(0, run.Exit);
        Assert.EndsWith($"landing: complete main={M8} tree={T2}\n", run.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_merge_GitHub_refuses_stops_the_landing_and_names_its_first_line()
    {
        var run = Run(failing: "merge8");

        Assert.Equal(0, run.Exit);
        Assert.EndsWith("landing: stopped after 1 of 2: GitHub refused the merge of #8: gh: refused (HTTP 500)\n", run.Log, StringComparison.Ordinal);
    }

    // Fail closed: an unreadable GitHub is exit 1, and after a merge it still reports what has landed.
    [Theory]
    [InlineData("commit", 0, "the candidate's commit 3333333333333333333333333333333333333333 could not be read")]
    [InlineData("gates", 0, "the verdict could not be read")]
    [InlineData("snapshot", 0, "#7 could not be read")]
    [InlineData("still", 0, "main unreadable")]
    [InlineData("main-after", 1, "main could not be read")]
    public void An_unreadable_GitHub_is_exit_1_and_nothing_more_is_merged(string failing, int landed, string reason)
    {
        var run = Run(failing: failing);

        Assert.Equal(1, run.Exit);
        Assert.EndsWith($"::error::landing: stopped after {landed} of 2: {reason}\n", run.Log, StringComparison.Ordinal);
        Assert.Equal(landed, run.Calls.Split(' ').Count(c => c.StartsWith("merge", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("--members", "7")]
    [InlineData("--members", "7@1111111111111111111111111111111111111111,7@2222222222222222222222222222222222222222")]
    [InlineData("--members", "9@1111111111111111111111111111111111111111")]
    [InlineData("--pr", "0")]
    [InlineData("--tip", "tip")]
    [InlineData("--main", "main")]
    public void A_bad_argument_is_usage_and_nothing_is_read(string name, string value)
    {
        var args = new Dictionary<string, string> { ["--repository"] = "o/r", ["--repo"] = Root, ["--pr"] = "9", ["--main"] = Main, ["--tip"] = Tip, ["--members"] = "7@" + Head, [name] = value };
        using var log = new StringWriter();

        Assert.Equal(2, LandingLandCommand.Run([.. args.SelectMany(p => new[] { p.Key, p.Value })], log, _ => throw new InvalidOperationException("no read"), (_, _) => null));
        Assert.StartsWith("landing-land: usage:", log.ToString(), StringComparison.Ordinal);
    }
}
