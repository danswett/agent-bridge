using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// The landing train's landing (docs/design/landing-train.md, section 4 steps 4 and 5; slice T5b). It squash-merges a
// candidate's members in order, and only what the pull request ring tested: before the first merge everything
// merge-step requires of one merge holds for every member, and after each merge main must be exactly the commit that
// merge made, with the tree the candidate has at that step. The fence is a read then a write (section 4): it finds a
// main that moved, it does not prevent one. No workflow runs it yet; it needs the merge step's token.
static class LandingLandCommand
{
    internal const string Usage = """
          landing-land --repository OWNER/REPO --repo DIR --pr N --main COMMIT --tip COMMIT
                       --members N@HEAD[,N@HEAD...] [--summary FILE] [--output FILE]
              Lands a landing train's candidate: squash-merges its members in order (expectedHeadOid HEAD).
              Nothing is merged unless the candidate's commits lead from the tip to main at COMMIT through one
              single-parent commit a member that names it at HEAD, landing-verdict says green for pull request N
              at that tip and tree, every member has arm-check's yes at HEAD on that main and generation, is not
              armed and is CLEAN or UNSTABLE, and main is still what merge-step requires just before a merge. After
              each merge main must be the commit that merge made, with the candidate's tree at that step; at the
              first miss, or a refused merge, it stops and merges nothing more. Prints "landing: landed #N at
              <head> as <commit>" for each merge, then "landing: complete main=<commit> tree=<tree>" or
              "landing: stopped after K of M: <reason>". --output gets landed=<JSON list of pr, head, commit>,
              complete=true|false, main= and generation=. Exit 1 if GitHub couldn't be read.
        """;
    const string Sha = "[0-9a-f]{40}", No = "arm: no reason=";

    [QualityCommand("landing-land", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, a => GhCli.RunProcess(a, null),
        (dir, repository) => MergeStepCommand.Recompute(dir, repository, output, Environment.GetEnvironmentVariable, GhCli.RunProcess));

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh,
        Func<string, string, string?> recompute)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < args.Count && args[i] is "--repository" or "--repo" or "--pr" or "--main" or "--tip" or "--members" or "--summary" or "--output"; i += 2)
            options.TryAdd(args[i], args[i + 1]);
        string[] members = options.TryGetValue("--members", out var list) ? list.Split(',') : [];
        if (args.Count != options.Count * 2 || !options.TryGetValue("--repo", out var dir)
            || !options.TryGetValue("--repository", out var repository) || !Regex.IsMatch(repository, @"\A[\w.-]+/[\w.-]+\z")
            || !options.TryGetValue("--pr", out var batch) || !Regex.IsMatch(batch, @"\A[1-9][0-9]*\z")
            || !options.TryGetValue("--main", out var main) || !Regex.IsMatch(main, $@"\A{Sha}\z")
            || !options.TryGetValue("--tip", out var tip) || !Regex.IsMatch(tip, $@"\A{Sha}\z")
            || members.Length is 0 or > LandingPlanCommand.MaxMax || members.Any(m => !Regex.IsMatch(m, $@"\A[1-9][0-9]*@{Sha}\z"))
            || members.Select(m => m.Split('@')[0]).Append(batch).Distinct(StringComparer.Ordinal).Count() != members.Length + 1)
        {
            output.WriteLine("landing-land: usage: landing-land --repository OWNER/REPO --repo DIR --pr N --main COMMIT --tip COMMIT --members N@HEAD[,N@HEAD...] [--summary FILE] [--output FILE]");
            return 2;
        }
        var api = $"repos/{repository}/";
        var landed = new JsonArray();
        var generation = "";
        string? Read(string path, string jq) => gh(["api", api + path, "--jq", jq]) is { Exit: 0 } read ? read.Out.Trim() : null;
        // The end of a run: its line, the summary and the facts the carry job needs. Exit 1 only for an unreadable GitHub.
        int Done(int exit, string line, bool complete = false)
        {
            output.WriteLine(line);
            if (options.TryGetValue("--summary", out var summary) && summary.Length > 0) File.AppendAllText(summary, $"- {line}\n");
            if (options.TryGetValue("--output", out var outputs) && outputs.Length > 0)
                File.AppendAllText(outputs, $"landed={landed.ToJsonString()}\ncomplete={(complete ? "true" : "false")}\nmain={main}\ngeneration={generation}\n");
            return exit;
        }
        int Stop(string reason, int exit = 0) => Done(exit, $"{(exit == 0 ? "" : "::error::")}landing: stopped after {landed.Count} of {members.Length}: {reason}");

        // The candidate's tree after each member, read before anything is merged: tip back to main, one parent each, and
        // each commit is the one landing-candidate wrote for that member at that head, so the list is the order tested.
        var trees = new string[members.Length];
        var at = tip;
        for (var i = members.Length - 1; i >= 0; i--)
        {
            if (Read("git/commits/" + at, ".tree.sha + \" \" + ([.parents[].sha] | join(\",\")) + \" \" + (.message | split(\"\\n\")[0])") is not { } commit) return Stop($"the candidate's commit {at} could not be read", 1);
            if (Regex.Match(commit, $@"\A({Sha}) ({Sha}) (.*)\z") is not { Success: true } one) return Stop($"the candidate's commit {at} is not a single-parent commit");
            var (pr, head) = (members[i].Split('@')[0], members[i].Split('@')[1]);
            if (one.Groups[3].Value != $"landing: #{pr} at {head}") return Stop($"the candidate's commit {at} is not #{pr} at {head}: the members are not the ones the candidate was built from, in its order");
            (trees[i], at) = (one.Groups[1].Value, one.Groups[2].Value);
        }
        if (at != main) return Stop($"the candidate's commits lead to {at}, not to main at {main}, in {members.Length} steps");

        using (var said = new StringWriter())
        {
            var rc = LandingVerdictCommand.Run(["--repository", repository, "--pr", batch, "--main", main, "--tip", tip, "--tree", trees[^1]], said, gh);
            output.Write(said.ToString());
            if (rc != 0) return Stop("the verdict could not be read", 1);
            if (!said.ToString().StartsWith("landing: verdict green ", StringComparison.Ordinal)) return Stop("the verdict is not green");
        }

        // Every member, judged as merge-step judges its one merge, all on the main and generation the candidate was built on.
        var ids = new string[members.Length];
        for (var i = 0; i < members.Length; i++)
        {
            var (pr, head) = (members[i].Split('@')[0], members[i].Split('@')[1]);
            if (MergeStepCommand.Judge(gh, repository, dir, pr, output) is not { } j) return Stop($"#{pr} could not be read", 1);
            var no = j.Rc != 0 || !Regex.IsMatch(j.Said, $@"^arm: yes head={head}$", RegexOptions.Multiline) ? $"arm-check did not say yes at {head}"
                : j.Armed ? "it is armed for GitHub's auto-merge"
                : j.State is not ("CLEAN" or "UNSTABLE") ? $"GitHub's merge state is {(j.State.Length == 0 ? "unread" : j.State)}"
                : j.Main != main ? $"its snapshot read main at {(j.Main.Length == 0 ? "no commit" : j.Main)}"
                : !Regex.IsMatch(j.Generation, @"\A[0-9a-f]{64}\z") || i > 0 && j.Generation != generation ? "its snapshot read no generation, or another than the first member's"
                : null;
            if (no is not null) return Stop($"#{pr}: {no}");
            (ids[i], generation) = (j.Id, j.Generation);
        }
        if (MergeStepCommand.MainStill(gh, repository, dir, main, generation, recompute) is { } moved) return Stop(moved.Text, moved.Read ? 0 : 1);

        for (var i = 0; i < members.Length; i++)
        {
            var (pr, head) = (members[i].Split('@')[0], members[i].Split('@')[1]);
            // A later member is judged again just before its merge (#9748): a guard can change on an unchanged head while
            // earlier members land. arm-check's whole yes is not asked for, because main has moved inside this batch and
            // the commit a squash made has no checkpoint yet: its two objections that say only that are passed, and so is
            // UNKNOWN (GitHub still computing after the merge before). Anything else stops the landing here.
            if (i > 0)
            {
                if (MergeStepCommand.Judge(gh, repository, dir, pr, output) is not { } again) return Stop($"#{pr} could not be read again", 1);
                var objections = again.Said.Split('\n').Where(l => l.StartsWith(No, StringComparison.Ordinal)).Select(l => l[No.Length..])
                    .Where(o => !o.StartsWith("merge-rule main's merge-rule-generation checkpoint is missing or unreadable", StringComparison.Ordinal)
                        && !o.StartsWith($"merge-rule success on {head} was judged against generation {generation[..16]}, not main's current ", StringComparison.Ordinal)).ToArray();
                // With no checkpoint on main arm-check cannot say which generation the member's merge-rule success was judged
                // against, so that is read here: every merge-rule status on the head must still carry the batch's generation.
                var tags = (again.Pull?["commits"]?["nodes"]?[0]?["commit"]?["status"]?["contexts"] as JsonArray ?? [])
                    .Where(c => (string?)c?["context"] == MergeRule.StatusContext).Select(c => MergeRuleCommand.GenerationTag((string?)c?["targetUrl"])).ToArray();
                var no = again.Oid != head ? $"its head is now {(again.Oid.Length == 0 ? "unread" : again.Oid)}"
                    : again.Armed ? "it is now armed for GitHub's auto-merge"
                    : again.State is not ("CLEAN" or "UNSTABLE" or "UNKNOWN") ? $"GitHub's merge state is now {(again.State.Length == 0 ? "unread" : again.State)}"
                    : objections.Length > 0 ? $"arm-check now says: {objections[0]}"
                    : tags.Length == 0 || tags.Any(t => t != generation[..16]) ? $"its merge-rule success is no longer the one judged against generation {generation[..16]}"
                    : again.Rc != 0 && !again.Said.Contains(No, StringComparison.Ordinal) ? "arm-check gave no answer"
                    : null;
                if (no is not null) return Stop($"#{pr}: {no}");
            }
            var merge = gh(["api", "graphql", "-f", "id=" + ids[i], "-f", "head=" + head, "-f", "query=" + MergeStepCommand.Merge, "--jq", ".data.mergePullRequest.pullRequest.mergeCommit.oid // \"\""]);
            if (merge.Exit != 0) return Stop($"GitHub refused the merge of #{pr}: {(merge.Out + merge.Err).ReplaceLineEndings("\n").Trim('\n').Split('\n')[0]}");
            var made = merge.Out.Trim();
            landed.Add(new JsonObject { ["pr"] = int.Parse(pr, System.Globalization.CultureInfo.InvariantCulture), ["head"] = head, ["commit"] = made });
            output.WriteLine($"landing: landed #{pr} at {head} as {made}");
            // The fence for the next merge, and after the last one the after-check: main is that commit, with the step's tree.
            if (!Regex.IsMatch(made, $@"\A{Sha}\z")) return Stop($"GitHub named no merge commit for #{pr}", 1);
            // The merge commit itself is judged first, whatever main is now, and three misses are said apart (O6): made on
            // another parent with another tree is the race (something wrote main before it, an untested tree reached main);
            // another tree on the expected parent is GitHub's squash differing from the candidate's, no race; and a main
            // that moved on after a right merge is a later write.
            if (Read("git/ref/heads/main", ".object.sha") is not { } now) return Stop("main could not be read", 1);
            if (Read("git/commits/" + made, ".tree.sha + \" \" + ([.parents[].sha] | join(\",\"))") is not { } commit) return Stop($"#{pr}'s merge commit could not be read", 1);
            var (tree, parent, expected) = (commit.Split(' ')[0], commit.Split(' ').ElementAtOrDefault(1) ?? "", i == 0 ? main : (string)landed[i - 1]!["commit"]!);
            var after = now == made ? "" : $"; main is now {now}";
            if (parent != expected)
                return Stop(tree != trees[i] ? $"raced: #{pr}'s merge commit was made on {parent}, not {expected}, and has tree {tree}, not the candidate's {trees[i]} at that step{after}"
                    : $"#{pr}'s merge commit was made on {parent}, not {expected}, though its tree is the candidate's at that step{after}");
            if (tree != trees[i]) return Stop($"#{pr}'s merge commit has tree {tree}, not the candidate's {trees[i]} at that step, on the expected parent: GitHub's squash is not the candidate's{after}");
            if (now != made) return Stop($"main is {now}, not #{pr}'s merge commit {made}: something else wrote main after it");
        }
        return Done(0, $"landing: complete main={landed[^1]!["commit"]} tree={trees[^1]}", complete: true);
    }
}
