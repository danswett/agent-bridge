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
              not built the test merge of this main and tip yet, or quality-gate has not finished on the tip.
              green: every latest quality-gate check run GitHub Actions made on the tip succeeded. red: one did
              not. Prints "landing: verdict <green|red|pending|void> pr=#N tip=<commit>" and the reason; FILE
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

        return Gate(Read, tip) is { } gate ? Say(gate.Verdict, gate.Reason) : Unread("quality-gate's check runs");
    }

    // What quality-gate said on a candidate's tip: green, red or pending, or null when it can't be read. The tip is a commit
    // the train wrote, so the only runs on it are its pull request's. Latest attempt of each. landing-train reads a closed
    // candidate's result through it too.
    internal static (string Verdict, string Reason)? Gate(Func<string, string, string?> read, string tip)
    {
        if (read($"commits/{tip}/check-runs?check_name=quality-gate&filter=latest&per_page=100",
                "[.check_runs[] | select(.app.slug == \"github-actions\") | .status + \"=\" + (.conclusion // \"none\")] | join(\" \")") is not { } runs)
            return null;
        var gates = runs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (gates.Any(g => !Regex.IsMatch(g, @"\A[a-z_]+=[a-z_]+\z"))) return null;
        if (gates.Length == 0) return ("pending", "quality-gate has not started on the tip");
        if (gates.Any(g => !g.StartsWith("completed=", StringComparison.Ordinal))) return ("pending", "quality-gate has not finished on the tip");
        return gates.All(g => g == "completed=success") ? ("green", "quality-gate succeeded on the tip")
            : ("red", $"quality-gate ended {string.Join(", ", gates.Select(g => g.Split('=')[1]).Where(c => c != "success").Distinct(StringComparer.Ordinal))}");
    }
}
