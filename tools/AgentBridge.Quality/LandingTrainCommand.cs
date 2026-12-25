using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// The landing train (docs/design/landing-train.md, sections 4 and 6; slice T5c): one step a run, and its state is on GitHub
// only. With no candidate open it plans a batch, builds the candidate and opens its pull request. With one open it reads
// the verdict: it waits, or lands and closes, or closes a red or void one. What it knows about a candidate it reads from
// the candidate's own commits, never from a pull request's title or body, and landing-land judges every member again,
// so nothing written on a pull request can land what merge-step would not merge. No workflow runs it yet.
static class LandingTrainCommand
{
    internal const string Usage = """
          landing-train --repository OWNER/REPO --repo DIR --login LOGIN --mode shadow|on [--max K]
                        [--deadline MINUTES] [--summary FILE] [--output FILE]
              One step of the landing train. A candidate is an open pull request into main from this
              repository's landing/NAME, opened by LOGIN (the train's bot). --mode on: more than one open,
              every newer one is closed. One open: landing-verdict on it. pending waits. green lands it with
              landing-land, then closes it. red or void closes it. Closing deletes the branch and comments
              why. None open: landing-plan's batch, then landing-candidate --publish on, then the pull
              request. After a red candidate on the same main the next batch is the first half of its
              members; a member that was red alone is left out until main moves or its head changes.
              --mode shadow is a dry run: it plans and says which members it would build a candidate
              for; it writes no branch, opens, closes, comments on and merges nothing, and leaves an open
              candidate alone. FILE (--summary) gets each line. --max is the batch size (default 8, 1 to
              50). A candidate still pending MINUTES after it was opened (default 90, 10 to 1440) is
              closed and marked in its title; its CI run is not cancelled. Its members are built once
              more; members closed that way twice on one main count as red there (halved, or left out).
              Exit 1 if GitHub couldn't be read or written.
        """;
    const string Sha = "[0-9a-f]{40}";
    // The end of a candidate's title once the deadline closed it.
    internal const string NoVerdict = " (no verdict)";
    // The most candidates one main may have: each is read again on every run that plans.
    const int Names = 100;
    internal const int DefaultDeadline = 90;

    internal delegate int Step(string command, IReadOnlyList<string> args, TextWriter output);

    [QualityCommand("landing-train", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        (int Exit, string Out, string Err) Gh(IReadOnlyList<string> a) => GhCli.RunProcess(a, null);
        return Run(args, output, Gh, (command, a, o) => command switch
        {
            "landing-plan" => LandingPlanCommand.Run(a, o, Gh),
            "landing-candidate" => LandingCandidateCommand.Run(a, o, Gh),
            "landing-verdict" => LandingVerdictCommand.Run(a, o, Gh),
            _ => LandingLandCommand.Run(a, o, Gh, (dir, repository) => MergeStepCommand.Recompute(dir, repository, o, Environment.GetEnvironmentVariable, GhCli.RunProcess)),
        });
    }

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh, Step step, Func<DateTimeOffset>? clock = null)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < args.Count && args[i] is "--repository" or "--repo" or "--login" or "--mode" or "--max" or "--deadline" or "--summary" or "--output"; i += 2)
            options.TryAdd(args[i], args[i + 1]);
        var (max, deadline) = (LandingPlanCommand.DefaultMax, DefaultDeadline);
        if (args.Count != options.Count * 2 || !options.TryGetValue("--repo", out var dir)
            || !options.TryGetValue("--repository", out var repository) || !Regex.IsMatch(repository, @"\A[\w.-]+/[\w.-]+\z")
            || !options.TryGetValue("--login", out var login) || !Regex.IsMatch(login, @"\A[A-Za-z0-9-]+\[bot\]\z")
            || !options.TryGetValue("--mode", out var mode) || mode is not ("shadow" or "on")
            || options.TryGetValue("--max", out var k) && !(int.TryParse(k, NumberStyles.None, CultureInfo.InvariantCulture, out max) && max is >= 1 and <= LandingPlanCommand.MaxMax)
            || options.TryGetValue("--deadline", out var d) && !(int.TryParse(d, NumberStyles.None, CultureInfo.InvariantCulture, out deadline) && deadline is >= 10 and <= 1440))
        {
            output.WriteLine("landing-train: usage: landing-train --repository OWNER/REPO --repo DIR --login LOGIN --mode shadow|on [--max K] [--deadline MINUTES] [--summary FILE] [--output FILE]");
            return 2;
        }
        var api = $"repos/{repository}/";
        string[] files = [.. new[] { "--summary", "--output" }.Where(options.ContainsKey).SelectMany(o => new[] { o, options[o] })];
        string[] summary = options.TryGetValue("--summary", out var file) ? ["--summary", file] : [];
        string? Read(string path, string jq) => gh(["api", api + path, "--jq", jq]) is { Exit: 0 } read ? read.Out.Trim() : null;
        int Fail(string what)
        {
            output.WriteLine($"::error::landing-train: {what}; nothing more was done");
            return 1;
        }
        // A sub-command's run: its lines go to the log, and the last line of them that starts with what is asked for ("" if
        // none), read without the workflow annotation a failure is written with.
        (int Exit, string Line) Do(string says, string command, params string[] a)
        {
            using var said = new StringWriter();
            var exit = step(command, a, said);
            output.Write(said.ToString());
            return (exit, said.ToString().ReplaceLineEndings("\n").Split('\n').Select(l => l.StartsWith("::error::", StringComparison.Ordinal) ? l[9..] : l)
                .LastOrDefault(l => l.StartsWith(says, StringComparison.Ordinal)) ?? "");
        }
        // Candidates in a state, as "number branch tip opened no-verdict" lines: this repository's landing/ branches, opened by
        // the train. no-verdict is the mark the deadline's close leaves in the title: what CI says of that tip later does not undo it.
        List<string[]>? Candidates(string query)
        {
            var jq = $".[] | select((.head.ref | startswith(\"landing/\")) and .user.login == \"{login}\" and .head.repo.full_name == \"{repository}\") | \"\\(.number) \\(.head.ref) \\(.head.sha) \\(.created_at) \\(.title | endswith(\"{NoVerdict}\"))\"";
            if (gh(["api", .. query.StartsWith("state=open", StringComparison.Ordinal) ? new[] { "--paginate" } : [], api + "pulls?base=main&per_page=100&" + query, "--jq", jq]) is not { Exit: 0 } read) return null;
            var found = read.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => l.Split(' ')).ToList();
            return found.All(c => c.Length == 5 && c[4] is "true" or "false" && DateTimeOffset.TryParse(c[3], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _) && Regex.IsMatch(c[0], @"\A[1-9][0-9]*\z") && Regex.IsMatch(c[1], @"\Alanding/[0-9a-z][0-9a-z-]{0,39}\z") && Regex.IsMatch(c[2], $@"\A{Sha}\z")) ? found : null;
        }
        // A candidate from its own commits, tip back to the first commit landing-candidate did not write: the main it was
        // built on, its members in order and its tree. Null when unreadable; no members when the tip is not a candidate's.
        (string Main, List<string> Members, string Tree)? Walk(string tip)
        {
            var (at, tree, members) = (tip, "", new List<string>());
            while (true)
            {
                if (Read("git/commits/" + at, ".tree.sha + \" \" + ([.parents[].sha] | join(\",\")) + \" \" + .message") is not { } commit) return null;
                if (tree.Length == 0) tree = commit.Split(' ')[0];
                if (members.Count >= LandingPlanCommand.MaxMax || Regex.Match(commit, $@"\A{Sha} ({Sha}) landing: #([1-9][0-9]*) at ({Sha})\z") is not { Success: true } one) return (at, members, tree);
                members.Insert(0, $"{one.Groups[2].Value}@{one.Groups[3].Value}");
                at = one.Groups[1].Value;
            }
        }
        // The pull request is closed last, so a run that fails or dies part way leaves it open and the next run does the
        // whole of this again: at worst a second comment, never a branch or a reason lost. A branch already gone is fine.
        int Close(string[] c, string why, bool noVerdict = false)
        {
            output.WriteLine($"landing: closing candidate #{c[0]} ({c[1]}): {why}");
            if (gh(["api", "-X", "POST", api + $"issues/{c[0]}/comments", "-f", "body=Landing train: closed. " + why]).Exit != 0) return Fail($"candidate #{c[0]} could not be commented");
            if (gh(["api", "-X", "DELETE", api + "git/refs/heads/" + c[1]]) is { Exit: not 0 } kept && !(kept.Out + kept.Err).Contains("Reference does not exist", StringComparison.Ordinal))
                return Fail($"the branch {c[1]} could not be deleted");
            return gh(["api", "-X", "PATCH", api + "pulls/" + c[0], "-f", "state=closed", .. noVerdict ? new[] { "-f", $"title=landing: candidate {c[1]["landing/".Length..]}{NoVerdict}" } : []]).Exit != 0
                ? Fail($"candidate #{c[0]} could not be closed") : 0;
        }

        if (Candidates("state=open&sort=created&direction=asc") is not { } open) return Fail("the open candidates could not be read");
        // A dry run writes nothing to a pull request: an open candidate (left by a train that was on) is named and left.
        if (mode != "on" && open.Count > 0) output.WriteLine($"landing: shadow: candidate #{string.Join(", #", open.Select(c => c[0]))} is open and is left alone");
        // One candidate at a time: a race that left two keeps the oldest.
        foreach (var newer in open.OrderBy(c => int.Parse(c[0], CultureInfo.InvariantCulture)).Skip(mode == "on" ? 1 : open.Count))
            if (Close(newer, "an older candidate is open, and the train runs one at a time") != 0) return 1;
        if (mode == "on" && open.Count > 0)
        {
            var c = open.MinBy(c => int.Parse(c[0], CultureInfo.InvariantCulture))!;
            if (Walk(c[2]) is not { } built) return Fail($"candidate #{c[0]}'s commits could not be read");
            if (built.Members.Count == 0) return Close(c, "its head is not a commit the train built");
            // The verdict is on the head read here, and landing-land is given the same head: what lands is what was judged.
            var verdict = Do("landing: verdict ", "landing-verdict", "--repository", repository, "--pr", c[0], "--main", built.Main, "--tip", c[2], "--tree", built.Tree);
            if (verdict.Exit != 0 || Regex.Match(verdict.Line, @"\Alanding: verdict (green|red|pending|void) ") is not { Success: true } said) return Fail($"candidate #{c[0]}'s verdict could not be read");
            // The deadline (section 6): a candidate with no verdict holds the only train, so one that is still pending this
            // long after it was opened is closed. Its run is left to end by itself: this job's token cancels no run.
            if (said.Groups[1].Value == "pending")
                return (clock?.Invoke() ?? DateTimeOffset.UtcNow) - DateTimeOffset.Parse(c[3], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) > TimeSpan.FromMinutes(deadline)
                    ? Close(c, $"no verdict {deadline} minutes after it was opened ({verdict.Line})", noVerdict: true) : 0;
            if (said.Groups[1].Value != "green") return Close(c, verdict.Line);

            var land = Do("landing: ", "landing-land", ["--repository", repository, "--repo", dir, "--pr", c[0], "--main", built.Main, "--tip", c[2], "--members", string.Join(',', built.Members), .. files]);
            return Math.Max(land.Exit, Close(c, land.Line.Length == 0 ? "landing-land said nothing" : land.Line));
        }

        if (Read("git/ref/heads/main", ".object.sha") is not { } main || !Regex.IsMatch(main, $@"\A{Sha}\z")) return Fail("main could not be read");
        // Every candidate this main has had, each asked for by its own branch name (landing/MAIN8-1, -2, ...) until one
        // has none: a list of the repository's closed pull requests would be one page of everyone's, and would forget.
        var same = new List<string[]>();
        var next = 1;
        for (; ; next++)
        {
            if (next > Names)
            {
                output.WriteLine($"landing: no batch: {Names} candidates were already built on this main; the train waits for main to move");
                return 0;
            }
            if (Candidates($"state=closed&head={repository.Split('/')[0]}:landing/{main[..8]}-{next}") is not { } named) return Fail("the closed candidates could not be read");
            if (named.Count == 0) break;
            same.AddRange(named);
        }
        // What was red on this main, newest first: a batch is halved, and a member that was red alone is left out.
        same.Reverse();
        var (alone, green) = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        // The deadline's closes on this main (section 6), by the members each candidate was built with (the builder may have
        // dropped a planned one, so the plan is never the key). The first is retried: it is no verdict, even if its run
        // ends green later (nothing landed). The second makes those members red here, as a red run would: a batch is
        // halved and one member is left out, so the train goes on to others and never builds the same candidate a third time.
        var read = new List<(string[] C, List<string> Members, string Verdict)>();
        foreach (var c in same)
        {
            if (Walk(c[2]) is not { } was || LandingVerdictCommand.Gate(Read, c[2]) is not { } gate) return Fail($"closed candidate #{c[0]} could not be read");
            if (was.Main == main) read.Add((c, was.Members, gate.Verdict));
        }
        var late = read.Where(r => r.C[4] == "true" && r.Verdict != "red").GroupBy(r => string.Join(',', r.Members)).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        List<string>? half = null;
        var told = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (c, was, verdict) in read)
        {
            var key = string.Join(',', was);
            var twice = verdict != "red" && c[4] == "true" && late.GetValueOrDefault(key) >= 2;
            if (verdict == "green" && c[4] != "true") green.Add(key);
            if (verdict != "red" && !twice) continue;
            if (twice && told.Add(key))
                output.WriteLine($"landing: {string.Join(", ", was.Select(m => "#" + m.Split('@')[0]))} got no verdict twice on this main and counts as red here");
            if (was.Count == 1) alone.Add(was[0]);
            else if (c == same[0]) half = was.Take((was.Count + 1) / 2).ToList();
        }
        var plan = Do("landing: batch ", "landing-plan", ["--repository", repository, "--repo", dir, "--max", max.ToString(CultureInfo.InvariantCulture),
            .. alone.Count > 0 ? new[] { "--except", string.Join(',', alone.Order(StringComparer.Ordinal)) } : [], .. summary]);
        if (Regex.Match(plan.Line, $@"\Alanding: batch main=({Sha}) generation=[0-9a-f]{{16}} members=(\S+)\z") is not { Success: true } batch) return plan.Exit;
        if (batch.Groups[1].Value != main) return Fail($"main moved from {main} while the batch was planned");
        var planned = batch.Groups[2].Value.Split(',').Select(m => m.TrimStart('#')).Where(m => !alone.Contains(m)).ToList();
        var members = (half?.Where(planned.Contains).ToList() is { Count: > 0 } halved ? halved : planned).Take(max).ToList();
        if (members.Count == 0)
        {
            output.WriteLine("landing: no batch: every planned member was red alone on this main");
            return plan.Exit;
        }
        // Green on this main already and still not landed (shadow, or a landing that stopped): testing it again proves nothing.
        if (green.Contains(string.Join(',', members)))
        {
            output.WriteLine("landing: no batch: this batch was already green on this main");
            return plan.Exit;
        }
        var name = $"{main[..8]}-{next}";
        // A dry run stops here: it writes nothing to GitHub, not even the builder's scratch branch (Engineering, Dec 22).
        if (mode != "on")
        {
            var would = $"landing: shadow: would build candidate {name} on {main} for {string.Join(", ", members.Select(m => "#" + m.Replace("@", " at ", StringComparison.Ordinal)))}";
            output.WriteLine(would);
            if (summary.Length > 0) File.AppendAllText(summary[1], $"- {would}\n");
            return plan.Exit;
        }
        // A run that died after writing a branch and before opening its pull request left this name taken, and the builder
        // refuses a branch that exists. No candidate is open here, so a branch of this name is that run's: it is deleted.
        foreach (var left in new[] { "landing/" + name, "landing-scratch/" + name })
        {
            var gone = gh(["api", "-X", "DELETE", api + "git/refs/heads/" + left]);
            if (gone.Exit == 0) output.WriteLine($"landing: deleted {left}, left by a run that opened no pull request");
            else if (!(gone.Out + gone.Err).Contains("Reference does not exist", StringComparison.Ordinal)) return Fail($"the branch {left}, if an earlier run left it, could not be deleted");
        }
        var candidate = Do("landing: candidate ", "landing-candidate", ["--repository", repository, "--main", main, "--members", string.Join(',', members), "--name", name, "--publish", "on", .. summary]);
        if (candidate.Exit != 0 || !candidate.Line.EndsWith(" branch=landing/" + name, StringComparison.Ordinal)) return candidate.Exit;
        var opened = gh(["api", "-X", "POST", api + "pulls", "-f", "base=main", "-f", "head=landing/" + name, "-f", $"title=landing: candidate {name} (the train closes it; never merge)",
            "-f", "body=A landing train's candidate (docs/design/landing-train.md). It exists to be tested; its members land as their own pull requests.", "--jq", ".number"]);
        if (opened.Exit != 0)
        {
            gh(["api", "-X", "DELETE", api + "git/refs/heads/landing/" + name]);
            return Fail($"the pull request for landing/{name} could not be opened");
        }
        output.WriteLine($"landing: opened candidate #{opened.Out.Trim()} (landing/{name}) for {string.Join(", ", members.Select(m => "#" + m.Split('@')[0]))}");
        return plan.Exit;
    }
}
