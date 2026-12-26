using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// The landing train's verdict on a candidate (docs/design/landing-train.md, section 4 steps 3 and 4; slice T5). The
// candidate is tested as a pull request from landing/NAME on the pull request ring; this reads what that run said and
// whether what it tested is the candidate. It only reads: it never merges, closes, comments or writes a ref, and no
// workflow runs it yet.
static class LandingVerdictCommand
{
    internal const string Usage = """
          landing-verdict --repository OWNER/REPO --pr N --main COMMIT --tip COMMIT --tree TREE
                          [--summary FILE] [--output FILE]
              What the pull request ring said about a landing train's candidate, and nothing else: no merge,
              close, comment or ref. N is the candidate's pull request (from landing/NAME into main), COMMIT
              (--main) the main commit it was built on, COMMIT (--tip) and TREE its tip and tree, as
              landing-candidate printed them. void: the pull request is not open, is not that branch at that
              tip, main has moved, or GitHub's test merge of it has another tree than TREE. pending: GitHub has
              not built the test merge of this main and tip yet, or a CI run of the tip is unfinished or was
              run again while it was read. green: every CI run of the tip is finished and the latest
              attempt of each has a quality-gate and an app-gate job that succeeded. red: one did not, or that
              attempt has none. Prints "landing: verdict <green|red|pending|void> pr=#N tip=<commit>" and the reason; FILE
              (--summary) gets that line, FILE (--output) gets verdict=. Exit 1 if GitHub couldn't be read.
        """;
    const string Sha = "[0-9a-f]{40}";

    [QualityCommand("landing-verdict", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, a => GhCli.RunProcess(a, null));

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < args.Count && args[i] is "--repository" or "--pr" or "--main" or "--tip" or "--tree" or "--summary" or "--output"; i += 2)
            options.TryAdd(args[i], args[i + 1]);
        if (args.Count != options.Count * 2 || !options.TryGetValue("--repository", out var repository) || !Regex.IsMatch(repository, @"\A[\w.-]+/[\w.-]+\z")
            || !options.TryGetValue("--pr", out var pr) || !Regex.IsMatch(pr, @"\A[1-9][0-9]*\z")
            || !options.TryGetValue("--main", out var main) || !Regex.IsMatch(main, $@"\A{Sha}\z")
            || !options.TryGetValue("--tip", out var tip) || !Regex.IsMatch(tip, $@"\A{Sha}\z")
            || !options.TryGetValue("--tree", out var tree) || !Regex.IsMatch(tree, $@"\A{Sha}\z"))
        {
            output.WriteLine("landing-verdict: usage: landing-verdict --repository OWNER/REPO --pr N --main COMMIT --tip COMMIT --tree TREE [--summary FILE] [--output FILE]");
            return 2;
        }
        var api = $"repos/{repository}/";
        // One read: its trimmed output, or null when gh failed.
        string? Read(string path, string jq) => gh(["api", api + path, "--jq", jq]) is { Exit: 0 } read ? read.Out.Trim() : null;
        int Unread(string what)
        {
            output.WriteLine($"::error::landing-verdict: {what} could not be read; no verdict");
            return 1;
        }
        int Say(string verdict, string reason)
        {
            var line = $"landing: verdict {verdict} pr=#{pr} tip={tip}: {reason}";
            output.WriteLine(line);
            if (options.TryGetValue("--summary", out var summary) && summary.Length > 0) File.AppendAllText(summary, $"- {line}\n");
            if (options.TryGetValue("--output", out var outputs) && outputs.Length > 0) File.AppendAllText(outputs, $"verdict={verdict}\n");
            return 0;
        }

        // state, head branch, head commit, base branch, head repository, GitHub's test merge commit ("-" when it has none).
        if (Read("pulls/" + pr, "[.state, .head.ref, .head.sha, .base.ref, (.head.repo.full_name // \"-\"), (.merge_commit_sha // \"-\")] | join(\" \")") is not { } pull
            || pull.Split(' ') is not { Length: 6 } p)
            return Unread($"pull request #{pr}");
        if (p[0] != "open") return Say("void", "the pull request is not open");
        if (!p[1].StartsWith("landing/", StringComparison.Ordinal) || p[3] != "main" || !string.Equals(p[4], repository, StringComparison.OrdinalIgnoreCase))
            return Say("void", "the pull request is not from a landing/ branch of this repository into main");
        if (p[2] != tip) return Say("void", $"the pull request's head is {p[2]}");
        if (Read("git/ref/heads/main", ".object.sha") is not { } now || !Regex.IsMatch(now, $@"\A{Sha}\z")) return Unread("main");
        if (now != main) return Say("void", $"main moved from {main} to {now}");

        // GitHub tests its merge of the head with main. Built on this main, that merge must have main and the tip as
        // parents and the candidate's own tree: then what the ring tested is what landing will put on main.
        if (!Regex.IsMatch(p[5], $@"\A{Sha}\z")) return Say("pending", "GitHub has not built its test merge yet");
        if (Read("git/commits/" + p[5], ".tree.sha + \" \" + ([.parents[].sha] | join(\",\"))") is not { } merge || merge.Split(' ') is not { Length: 2 } m)
            return Unread("GitHub's test merge");
        if (m[1] != $"{main},{tip}") return Say("pending", "GitHub's test merge is not of this main and tip yet");
        if (m[0] != tree) return Say("void", $"GitHub's test merge has tree {m[0]}, not the candidate's {tree}");

        return Gate(Read, tip) is { } gate ? Say(gate.Verdict, gate.Reason) : Unread("CI's result on the tip");
    }

    // The workflow that tests a candidate's pull request, and its two summing checks: quality-gate leaves the app's
    // packaging and tests to app-gate (ci.yml), and the merge rule requires both of a pull request.
    internal const string Workflow = "ci.yml";
    internal static readonly string[] Gates = ["quality-gate", "app-gate"];
    const int Page = 100, Pages = 20;

    // What CI said on a candidate's tip: green, red or pending, or null when it can't be read. The tip is a commit the
    // train wrote, so the only pull request runs on it are its own pull request's. Nothing is said while a run of the tip
    // is unfinished, and the runs are read again after the gates: an attempt that started or ended in between is
    // pending, never a verdict. Every run answers for itself and by its latest attempt's own jobs: a re-run keeps the
    // earlier attempt's check runs in view, so the gates are read as that attempt's jobs, not as the tip's check runs.
    // A run whose latest attempt has no gate job (a startup failure, or a re-run cancelled before its gates were made)
    // is red whatever an earlier attempt or an older run said. Jobs are read to the last page GitHub counts.
    // landing-train reads a closed candidate's result through it too.
    internal static (string Verdict, string Reason)? Gate(Func<string, string, string?> read, string tip)
    {
        // "run:attempt:status" of every pull request run of the workflow on the tip. One page: a full one may be cut.
        string[]? Runs() => read($"actions/workflows/{Workflow}/runs?head_sha={tip}&event=pull_request&per_page={Page}",
                "[.workflow_runs[] | \"\\(.id):\\(.run_attempt):\\(.status)\"] | join(\" \")") is { } text
            && text.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: < Page } runs && runs.All(r => Regex.IsMatch(r, @"\A[0-9]+:[0-9]+:[a-z_]+\z")) ? runs : null;

        if (Runs() is not { } before) return null;
        if (before.Length == 0) return ("pending", "CI has not started on the tip");
        if (before.Any(r => !r.EndsWith(":completed", StringComparison.Ordinal))) return ("pending", "CI has not finished on the tip");
        var ended = new List<string>();
        foreach (var run in before.Select(r => r.Split(':')))
        {
            // The gate jobs of that attempt, "name=status=conclusion", after the count of all its jobs.
            var jobs = new List<string>();
            for (int page = 1, total = 1; (page - 1) * Page < total; page++)
            {
                if (page > Pages || read($"actions/runs/{run[0]}/attempts/{run[1]}/jobs?per_page={Page}&page={page}",
                        $"\"\\(.total_count) \" + ([.jobs[] | select({string.Join(" or ", Gates.Select(g => $".name == \"{g}\""))}) | .name + \"=\" + .status + \"=\" + (.conclusion // \"none\")] | join(\" \"))") is not { } text
                    || text.Split(' ', StringSplitOptions.RemoveEmptyEntries) is not { Length: > 0 } listed || !int.TryParse(listed[0], NumberStyles.None, CultureInfo.InvariantCulture, out total)
                    || listed.Skip(1).Any(j => !Regex.IsMatch(j, @"\A[a-z-]+=[a-z_]+=[a-z_]+\z")))
                    return null;
                jobs.AddRange(listed.Skip(1));
            }
            foreach (var name in Gates)
            {
                var mine = jobs.Where(j => j.StartsWith(name + "=", StringComparison.Ordinal)).Select(j => j[(name.Length + 1)..]).ToArray();
                if (mine.Any(j => !j.StartsWith("completed=", StringComparison.Ordinal))) return ("pending", $"{name} has not finished on the tip");
                // No such gate in the attempt (it never started its jobs, or a fast ring named its gate otherwise): it tested
                // less than landing needs, and no other attempt's or run's gate stands in for it.
                if (mine.Length == 0) ended.Add($"no {name} in run {run[0]}");
                ended.AddRange(mine.Select(j => j.Split('=')[1]).Where(c => c != "success").Distinct(StringComparer.Ordinal).Select(c => $"{name} {c}"));
            }
        }
        if (Runs() is not { } after) return null;
        if (!after.SequenceEqual(before, StringComparer.Ordinal)) return ("pending", "CI was run again on the tip while its result was read");
        return ended.Count == 0 ? ("green", $"{string.Join(" and ", Gates)} succeeded on the tip")
            : ("red", "CI on the tip ended " + string.Join(", ", ended.Distinct(StringComparer.Ordinal)));
    }
}
