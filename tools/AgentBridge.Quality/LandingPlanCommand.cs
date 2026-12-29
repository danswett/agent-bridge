using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// The landing train's picker (docs/design/landing-train.md, section 4 step 1; slice T2). It reads what merge-step reads,
// through merge-step's own snapshot and arm-check, and says which pull requests one batch would hold. It changes nothing
// on GitHub: it never disarms, merges, comments or writes a ref, and no workflow runs it yet.
static class LandingPlanCommand
{
    internal const string Usage = """
          landing-plan --repository OWNER/REPO --repo DIR [--max K] [--except N@HEAD[,N@HEAD...]]
                       [--summary FILE]
              The batch a landing train would take now, and nothing else: no merge, disarm, comment or ref.
              Candidates are merge-step's (open, same repository, into main, armed or ready with merge-rule
              green), oldest first. A member needs arm-check's yes, a CLEAN or UNSTABLE merge state, and a
              snapshot that read the main commit and merge-rule-generation checkpoint the first member's read.
              At most K members (default 8, 1 to 50); a pull request named by --except at that head is left
              out and takes no place in the batch. Prints "landing: batch main=<commit> generation=<16 hex>
              members=#N@<head>,..." or "landing: no batch", and one line for each candidate left out; FILE
              (--summary) gets the batch line. Exit 1 if a candidate or the GraphQL budget couldn't be read.
        """;
    internal const int DefaultMax = 8, MaxMax = 50;

    internal sealed record Candidate(string Pr, string Head, string State, string Main, string Generation, string? No);
    internal sealed record Batch(string Main, string Generation, IReadOnlyList<Candidate> Members, IReadOnlyList<(Candidate Candidate, string Reason)> Out);

    // Pure: candidates in landing order to one batch. The first member fixes the main and generation the batch is built
    // on; a later candidate whose snapshot read another main is left for the next batch, not mixed in.
    internal static Batch Pick(IEnumerable<Candidate> candidates, int max)
    {
        var members = new List<Candidate>();
        var left = new List<(Candidate, string)>();
        foreach (var c in candidates)
        {
            var reason = c.No ?? (c.State is not ("CLEAN" or "UNSTABLE") ? $"GitHub's merge state is {(c.State.Length == 0 ? "unread" : c.State)}"
                : !Regex.IsMatch(c.Head, @"\A[0-9a-f]{40}\z") || !Regex.IsMatch(c.Main, @"\A[0-9a-f]{40}\z") || !Regex.IsMatch(c.Generation, @"\A[0-9a-f]{64}\z") ? "the snapshot names no head, main commit or generation"
                : members.Count > 0 && (c.Main, c.Generation) != (members[0].Main, members[0].Generation) ? "its snapshot read another main or generation than the batch's"
                : members.Count >= max ? "the batch is full"
                : null);
            if (reason is null) members.Add(c);
            else left.Add((c, reason));
        }
        return new(members.Count == 0 ? "" : members[0].Main, members.Count == 0 ? "" : members[0].Generation, members, left);
    }

    [QualityCommand("landing-plan", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, a => GhCli.RunProcess(a, null));

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < args.Count && args[i] is "--repository" or "--repo" or "--max" or "--except" or "--summary"; i += 2)
            options.TryAdd(args[i], args[i + 1]);
        var max = DefaultMax;
        if (args.Count != options.Count * 2 || !options.TryGetValue("--repo", out var dir)
            || !options.TryGetValue("--repository", out var repository) || !Regex.IsMatch(repository, @"\A[\w.-]+/[\w.-]+\z")
            || options.TryGetValue("--max", out var k) && !(int.TryParse(k, NumberStyles.None, CultureInfo.InvariantCulture, out max) && max is >= 1 and <= MaxMax)
            || options.TryGetValue("--except", out var named) && !Regex.IsMatch(named, @"\A[1-9][0-9]*@[0-9a-f]{40}(,[1-9][0-9]*@[0-9a-f]{40})*\z"))
        {
            output.WriteLine("landing-plan: usage: landing-plan --repository OWNER/REPO --repo DIR [--max K] [--except N@HEAD[,N@HEAD...]] [--summary FILE]");
            return 2;
        }
        var rate = gh(["api", "rate_limit", "--jq", ".resources.graphql.remaining"]);
        if (rate.Exit != 0 || !int.TryParse(rate.Out.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var left))
        {
            output.WriteLine("::error::landing-plan: the GraphQL budget could not be read; nothing was judged");
            return 1;
        }
        if (left < MergeStepCommand.MinRate)
        {
            output.WriteLine($"::warning::landing-plan: only {left} GraphQL points left this hour (under {MergeStepCommand.MinRate}); nothing was judged");
            return 0;
        }
        var open = gh(["api", "graphql", "--paginate", "-F", "owner=" + repository.Split('/')[0], "-F", "name=" + repository.Split('/')[1],
            "-f", "query=" + MergeStepCommand.Open, "--jq", MergeStepCommand.OpenJq]);
        if (open.Exit != 0) return 1;
        var candidates = new List<Candidate>();
        var except = new HashSet<string>(options.TryGetValue("--except", out var list) ? list.Split(',') : [], StringComparer.Ordinal);
        var failed = 0;
        foreach (var pr in open.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Regex.IsMatch(pr, @"\A[0-9]+\z"))
            {
                output.WriteLine($"::error::not a pull request number: {pr}");
                return 1;
            }
            // A full batch needs no more snapshots: each costs GraphQL points, and the rest are the next batch's to read.
            // They are still named as left out, unread.
            if (Pick(candidates, max).Members.Count >= max) { candidates.Add(new(pr, "", "", "", "", "the batch is full")); continue; }
            if (MergeStepCommand.Judge(gh, repository, dir, pr, output) is not { } j)
            {
                output.WriteLine($"landing: #{pr} left out: it could not be read");
                failed = 1;
                continue;
            }
            var head = Regex.Match(j.Said, @"^arm: yes head=([0-9a-f]{40})$", RegexOptions.Multiline).Groups[1].Value;
            candidates.Add(new(pr, head, j.State, j.Main, j.Generation, j.Rc != 0 || head.Length == 0 ? "arm-check did not say yes" : except.Contains($"{pr}@{head}") ? "it is excepted at this head" : null));
        }
        var batch = Pick(candidates, max);
        foreach (var (c, reason) in batch.Out) output.WriteLine($"landing: #{c.Pr} left out: {reason}");
        var line = batch.Members.Count == 0 ? "landing: no batch"
            : $"landing: batch main={batch.Main} generation={batch.Generation[..16]} members={string.Join(',', batch.Members.Select(m => $"#{m.Pr}@{m.Head}"))}";
        output.WriteLine(line);
        if (options.TryGetValue("--summary", out var summary) && summary.Length > 0) File.AppendAllText(summary, $"- {line}\n");
        return failed;
    }
}
