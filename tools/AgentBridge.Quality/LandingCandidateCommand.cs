using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// The landing train's candidate builder (docs/design/landing-train.md, section 4 step 2; slice T3). It builds, through
// GitHub's API only, the commits main would have after squash-merging a batch's members in order: no checkout, no build,
// and no pull request code is run. No workflow runs it yet; it needs a token that may write contents.
static class LandingCandidateCommand
{
    internal const string Usage = """
          landing-candidate --repository OWNER/REPO --main COMMIT --members N@HEAD[,N@HEAD...] --name NAME
                            [--publish on] [--summary FILE] [--output FILE]
              Builds a landing train's candidate on main at COMMIT. For each member in order it asks GitHub to
              merge the member's exact head into the scratch branch landing-scratch/NAME, then writes one
              single-parent commit with that merge's tree on the candidate's tip and moves the scratch branch
              to it: the parent and tree GitHub's squash of that member onto main will have. A member that
              conflicts, or adds nothing, is left out and named. The scratch branch is deleted at the end. With
              --publish on, and main still at COMMIT, the branch landing/NAME is created at the tip; without
              it nothing stays (shadow). Prints "landing: candidate base=<commit> tip=<commit> tree=<tree>
              members=#N@<head>,... branch=<name or none>" or "landing: no candidate: <reason>"; FILE
              (--summary) gets that line, FILE (--output) gets tip=, tree=, branch= and members=. It never
              merges a pull request or touches main. Exit 1 if GitHub couldn't be read or written.
        """;
    const string Sha = "[0-9a-f]{40}";

    [QualityCommand("landing-candidate", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, a => GhCli.RunProcess(a, null));

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < args.Count && args[i] is "--repository" or "--main" or "--members" or "--name" or "--publish" or "--summary" or "--output"; i += 2)
            options.TryAdd(args[i], args[i + 1]);
        string[] members = options.TryGetValue("--members", out var list) ? list.Split(',') : [];
        if (args.Count != options.Count * 2 || !options.TryGetValue("--repository", out var repository) || !Regex.IsMatch(repository, @"\A[\w.-]+/[\w.-]+\z")
            || !options.TryGetValue("--main", out var main) || !Regex.IsMatch(main, $@"\A{Sha}\z")
            || !options.TryGetValue("--name", out var name) || !Regex.IsMatch(name, @"\A[0-9a-z][0-9a-z-]{0,39}\z")
            || members.Length is 0 or > LandingPlanCommand.MaxMax || members.Any(m => !Regex.IsMatch(m, $@"\A[1-9][0-9]*@{Sha}\z"))
            || members.Select(m => m.Split('@')[0]).Distinct(StringComparer.Ordinal).Count() != members.Length
            || options.TryGetValue("--publish", out var publish) && publish != "on")
        {
            output.WriteLine("landing-candidate: usage: landing-candidate --repository OWNER/REPO --main COMMIT --members N@HEAD[,N@HEAD...] --name NAME [--publish on] [--summary FILE] [--output FILE]");
            return 2;
        }
        string api = $"repos/{repository}/", scratch = "landing-scratch/" + name, branch = "landing/" + name;
        (int Exit, string Out, string Err) Gh(params string[] a) => gh(a);
        int Done(int exit, string line, string facts = "")
        {
            output.WriteLine(line);
            if (options.TryGetValue("--summary", out var summary) && summary.Length > 0) File.AppendAllText(summary, $"- {line}\n");
            if (facts.Length > 0 && options.TryGetValue("--output", out var outputs) && outputs.Length > 0) File.AppendAllText(outputs, facts);
            return exit;
        }
        // Main's head now, or "" when it can't be read.
        string MainNow() => Gh("api", api + "git/ref/heads/main", "--jq", ".object.sha") is { Exit: 0 } read && Regex.IsMatch(read.Out.Trim(), $@"\A{Sha}\z") ? read.Out.Trim() : "";

        var now = MainNow();
        if (now.Length == 0) return Done(1, "::error::landing-candidate: main could not be read; nothing was built");
        if (now != main) return Done(0, $"landing: no candidate: main moved from {main} to {now}");
        var read = Gh("api", api + "git/commits/" + main, "--jq", ".tree.sha");
        var tree = read.Out.Trim();
        if (read.Exit != 0 || !Regex.IsMatch(tree, $@"\A{Sha}\z")) return Done(1, "::error::landing-candidate: main's tree could not be read; nothing was built");
        // A scratch branch left by a run that died is not reused: the caller gives each candidate a new NAME.
        if (Gh("api", "-X", "POST", api + "git/refs", "-f", "ref=refs/heads/" + scratch, "-f", "sha=" + main).Exit != 0)
            return Done(1, $"::error::landing-candidate: the scratch branch {scratch} could not be created; nothing was built");
        var tip = main;
        var taken = new List<string>();
        var failed = "";
        try
        {
            foreach (var member in members)
            {
                var (pr, head) = (member.Split('@')[0], member.Split('@')[1]);
                var merge = Gh("api", "-X", "POST", api + "merges", "-f", "base=" + scratch, "-f", "head=" + head, "-f", $"commit_message=landing: #{pr} at {head}", "--jq", ".sha + \" \" + .commit.tree.sha");
                if (merge.Exit != 0)
                {
                    // 409 is GitHub's "Merge conflict". Anything else is not a verdict on the member: stop, publish nothing.
                    if (!(merge.Out + merge.Err).Contains("HTTP 409", StringComparison.Ordinal)) { failed = $"#{pr} could not be merged into the scratch branch"; break; }
                    output.WriteLine($"landing: #{pr} left out: it conflicts with main or an earlier member");
                    continue;
                }
                // 204, no body: the head is already in the scratch branch's history. Otherwise "<merge commit> <its tree>".
                var made = Regex.Match(merge.Out.Trim(), $@"\A({Sha}) ({Sha})\z");
                if (merge.Out.Trim().Length > 0 && !made.Success) { failed = $"GitHub's merge of #{pr} could not be read"; break; }
                var merged = made.Success ? made.Groups[2].Value : tree;
                var commit = tip;
                if (merged != tree)
                {
                    var write = Gh("api", "-X", "POST", api + "git/commits", "-f", $"message=landing: #{pr} at {head}", "-f", "tree=" + merged, "-f", "parents[]=" + tip, "--jq", ".sha");
                    commit = write.Out.Trim();
                    if (write.Exit != 0 || !Regex.IsMatch(commit, $@"\A{Sha}\z")) { failed = $"the candidate's commit for #{pr} could not be written"; break; }
                }
                // Off GitHub's merge commit, onto the single-parent commit (or back to the tip when the member added nothing).
                if (made.Success && Gh("api", "-X", "PATCH", api + "git/refs/heads/" + scratch, "-f", "sha=" + commit, "-F", "force=true").Exit != 0) { failed = $"the scratch branch could not be moved after #{pr}"; break; }
                if (merged == tree) { output.WriteLine($"landing: #{pr} left out: it adds nothing to the candidate"); continue; }
                (tip, tree) = (commit, merged);
                taken.Add($"#{pr}@{head}");
            }
            var published = "none";
            if (failed.Length == 0 && taken.Count > 0 && options.ContainsKey("--publish"))
            {
                now = MainNow();
                if (now.Length == 0) failed = "main could not be read again";
                else if (now != main) return Done(0, $"landing: no candidate: main moved from {main} to {now}");
                else if (Gh("api", "-X", "POST", api + "git/refs", "-f", "ref=refs/heads/" + branch, "-f", "sha=" + tip).Exit != 0) failed = $"the branch {branch} could not be created";
                // GitHub has no "create this ref only while that ref is unchanged", so main is read once more after the
                // branch exists. A main that moved in between takes the branch away again: a reader may see it briefly.
                else if ((now = MainNow()) == main) published = branch;
                else if (Gh("api", "-X", "DELETE", api + "git/refs/heads/" + branch).Exit != 0) failed = $"main moved or could not be read after {branch} was created, and that branch could not be deleted: delete it by hand";
                else if (now.Length == 0) failed = $"main could not be read after {branch} was created; the branch was deleted";
                else return Done(0, $"landing: no candidate: main moved from {main} to {now}");
            }
            if (failed.Length > 0) return Done(1, $"::error::landing-candidate: {failed}; no candidate");
            if (taken.Count == 0) return Done(0, "landing: no candidate: no member could be taken");
            return Done(0, $"landing: candidate base={main} tip={tip} tree={tree} members={string.Join(',', taken)} branch={published}",
                $"tip={tip}\ntree={tree}\nbranch={(published == "none" ? "" : published)}\nmembers={new JsonArray([.. taken.Select(t => (JsonNode)t)]).ToJsonString()}\n");
        }
        finally
        {
            if (Gh("api", "-X", "DELETE", api + "git/refs/heads/" + scratch).Exit != 0)
                output.WriteLine($"::warning::landing-candidate: the scratch branch {scratch} could not be deleted: delete it by hand");
        }
    }
}
