using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using static AgentBridge.Quality.RevertCulprit;

namespace AgentBridge.Quality;

static class RevertCulpritCommand
{
    const string Usage = """
          revert-culprit [--repository OWNER/REPO] [--minutes 15] [--now TIME]
              Propose one proven culprit revert or one explanatory issue per red spell.
              Requires GH_TOKEN before proof reads or writes; never arms or merges.
        """;

    [QualityCommand("revert-culprit", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
        var repository = Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "";
        var minutes = 15;
        var now = DateTimeOffset.UtcNow;
        var seen = new HashSet<string>();
        for (var i = 0; i < args.Count; i += 2)
        {
            if (i + 1 == args.Count || !seen.Add(args[i]))
                throw new ArgumentException("Expected --repository OWNER/REPO, --minutes INTEGER or --now TIME.");
            switch (args[i])
            {
                case "--repository": repository = args[i + 1]; break;
                case "--minutes": minutes = int.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
                case "--now": now = DateTimeOffset.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
                default: throw new ArgumentException($"Unknown revert-culprit option: {args[i]}");
            }
        }
        var directory = Directory.GetCurrentDirectory();
        output.WriteLine(Execute(repository, minutes, now, Gh, Git,
            branch => GitPush.Push(directory, branch, Environment.GetEnvironmentVariable("GH_TOKEN")),
            Environment.GetEnvironmentVariable("GH_TOKEN")));
        return 0;
    }

    internal static string Execute(string repository, int minutes, DateTimeOffset now,
        Func<string[], string> gh, Func<string[], (int Code, string Text)> git, Action<string> push, string? token, string? root = null)
    {
        if (!Regex.IsMatch(repository, @"^[\w.-]+/[\w.-]+$")) throw new ArgumentException("Give owner/repository.");
        JsonElement Read(params string[] args)
        {
            using var doc = JsonDocument.Parse(gh(args));
            return doc.RootElement.Clone();
        }
        Issue[] Issues(JsonElement items) => items.EnumerateArray().Select(i => new Issue(
            i.TryGetProperty("number", out var n) ? n.GetInt32() : 0, i.GetProperty("author").GetProperty("login").GetString()!,
            i.GetProperty("body").GetString() ?? "", i.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "")).ToArray();
        Issue[] List(string kind, string label, string state, string limit, string fields) =>
            Issues(Read(kind, "list", "--repo", repository, "--state", state, "--label", label, "--limit", limit, "--json", fields));
        Pull[] PullsOf(string commit) => Read("api", $"repos/{repository}/commits/{commit}/pulls").EnumerateArray().Select(p =>
            new Pull(p.GetProperty("number").GetInt32(), !string.IsNullOrEmpty(p.GetProperty("merged_at").GetString()),
                p.GetProperty("base").GetProperty("ref").GetString()!, p.GetProperty("merge_commit_sha").GetString() ?? "",
                p.GetProperty("html_url").GetString()!)).ToArray();
        string GitChecked(params string[] args)
        {
            var result = git(args);
            return result.Code == 0 ? result.Text : throw new InvalidOperationException($"git {args[0]} failed ({result.Code}).");
        }
        var runs = Read("api", $"repos/{repository}/actions/workflows/ci.yml/runs?branch=main&event=push&status=completed&per_page=100")
            .GetProperty("workflow_runs").EnumerateArray().Select(r => new Run(r.GetProperty("id").GetInt64(),
                r.GetProperty("run_attempt").GetInt32(), r.GetProperty("conclusion").GetString(),
                r.GetProperty("updated_at").GetDateTimeOffset(), r.GetProperty("head_sha").GetString()!)).ToArray();
        var evidence = new Evidence();
        Result verdict;
        while (true)
        {
            verdict = Evaluate(runs, now, minutes, repository, evidence);
            if (verdict.Step == Step.Done) return verdict.Reason!;
            // Dedup may finish without a token; neither proof reads nor either effect may start without one.
            if (evidence.CulpritIssues is not null && string.IsNullOrEmpty(token))
                throw new InvalidOperationException("GH_TOKEN is not set, so no revert branch can be pushed; nothing was opened.");
            var sha = verdict.FirstRed!.Sha;
            switch (verdict.Step)
            {
                case Step.MainIssues: evidence = evidence with { MainIssues = List("issue", "main-red", "open", "100", "number,body,author,title") }; break;
                case Step.Comments:
                    evidence = evidence with { Comments = Issues(Read("issue", "view", $"{verdict.MainIssue!.Number}", "--repo", repository, "--json", "comments").GetProperty("comments")) };
                    break;
                case Step.Quarantines: evidence = evidence with { Quarantines = List("issue", "quarantined", "open", "200", "number,title,body,author") }; break;
                case Step.HeadPull:
                    evidence = evidence with { HeadPullExists = Read("pr", "list", "--repo", repository, "--head", $"revert-culprit/{sha[..12]}", "--state", "all", "--limit", "1", "--json", "number").GetArrayLength() > 0 };
                    break;
                case Step.RevertPulls: evidence = evidence with { RevertPulls = List("pr", "revert-culprit", "all", "100", "body,author") }; break;
                case Step.CulpritIssues: evidence = evidence with { CulpritIssues = List("issue", "revert-culprit", "all", "100", "number,body,author") }; break;
                case Step.Commits:
                    var compared = Read("api", $"repos/{repository}/compare/{verdict.Green!.Sha}...{sha}").GetProperty("commits").EnumerateArray().ToArray();
                    evidence = evidence with { CommitParentCounts = compared.Select(c => c.GetProperty("parents").GetArrayLength()).ToArray(),
                        CommitShas = compared.Select(c => c.TryGetProperty("sha", out var s) ? s.GetString() ?? "" : "").ToArray() };
                    break;
                case Step.Pulls: evidence = evidence with { Pulls = PullsOf(sha) }; break;
                case Step.BatchPulls: evidence = evidence with { BatchPulls = evidence.CommitShas!.Select(PullsOf).ToArray() }; break;
                case Step.Suites: evidence = evidence with { Suites = Catalog.Load(Path.Combine(root ?? Directory.GetCurrentDirectory(), "quality", "catalog.yml")).Suites }; break;
                case Step.PullFiles:
                    evidence = evidence with { PullFiles = evidence.BatchPulls!.SelectMany(p => p).Select(p => p.Number).Distinct().ToDictionary(n => n, n =>
                        (IReadOnlyList<string>)Read("api", "--paginate", "--slurp", $"repos/{repository}/pulls/{n}/files?per_page=100").EnumerateArray()
                            .SelectMany(page => page.EnumerateArray()).Select(f => f.GetProperty("filename").GetString()!).ToArray()) };
                    break;
                default: goto Effect;
            }
        }
    Effect:
        var red = verdict.FirstRed!.Sha;
        var shortSha = red[..12];
        var branch = $"revert-culprit/{shortSha}";
        var mainRed = $"https://github.com/{repository}/issues/{verdict.MainIssue!.Number}";
        var why = verdict.Reason;
        if (why is null)
        {
            var originPattern = @"\A(?:https://github\.com(?::443)?/|ssh://git@github\.com(?::22)?/|git@github\.com:)" +
                Regex.Escape(repository) + @"(?:\.git)?\z";
            foreach (var args in new[] { new[] { "remote", "get-url", "--all", "origin" }, ["remote", "get-url", "--push", "--all", "origin"] })
            {
                var urls = GitChecked(args).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                if (urls.Length != 1 || !Regex.IsMatch(urls[0], originPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    throw new InvalidOperationException($"origin fetch and push URLs must both name github.com/{repository}; nothing was changed.");
            }
            GitChecked("fetch", "--quiet", "origin", "+refs/heads/main:refs/remotes/origin/main");
            var parent = git(["rev-parse", "--verify", "--quiet", verdict.CulpritSha + "^1"]);
            if (parent.Code != 0 || !StringComparer.InvariantCultureIgnoreCase.Equals(parent.Text.Trim(), verdict.CulpritParent))
                why = "the culprit's parent is not in the local history, so the checkout holds too little of main to revert it";
            else if (git(["ls-remote", "--exit-code", "--heads", "origin", branch]).Code == 0)
                why = $"branch {branch} exists without a pull request";
        }
        if (why is null)
        {
            GitChecked("switch", "--quiet", "-C", branch, "origin/main");
            if (git(["-c", "user.name=github-actions[bot]", "-c", "user.email=41898282+github-actions[bot]@users.noreply.github.com", "revert", "--no-edit", verdict.CulpritSha!]).Code != 0)
            {
                why = "the revert does not apply cleanly to main";
                git(["revert", "--abort"]);
            }
        }
        var tests = string.Join('\n', verdict.Tests.Take(10).Select(t => $"- `{t}`"));
        gh(["label", "create", "revert-culprit", "--repo", repository, "--color", "B60205", "--description", "Main red: an automatic revert or why none was opened", "--force"]);
        if (why is null)
        {
            try { push(branch); }
            catch (InvalidOperationException e) { why = $"the revert branch could not be pushed ({e.Message})"; }
        }
        if (why is null)
        {
            var pr = verdict.Culprit!;
            var body = $"Reverts {pr.Url} (commit {verdict.CulpritSha![..12]}), the single culprit of main red: {mainRed}\n\n" +
                FormattableString.Invariant($"Main has been red for {Math.Floor(verdict.RedMinutes)} minutes with these failed tests:\n{tests}\n\n") +
                "Opened by quality/revert-culprit.ps1, which never arms or merges it; Quality gates and lands it.\n\n" +
                "Builder: quality/revert-culprit.ps1 (F5 guardian C4, #3211)\nAuthor-model: none (deterministic script)";
            gh(["pr", "create", "--repo", repository, "--base", "main", "--head", branch, "--label", "revert-culprit", "--title", $"Revert #{pr.Number}: culprit of main red", "--body", body]);
            return $"opened a revert PR for #{pr.Number}";
        }
        var issueBody = $"revert-culprit: first-red={red}\nMain red: {mainRed}\n\nNo revert PR was opened: {why}. Failed tests:\n{tests}";
        gh(["issue", "create", "--repo", repository, "--title", $"Main red: no single culprit to revert ({shortSha})", "--label", "revert-culprit", "--body", issueBody]);
        return $"opened an issue: {why}";
    }

    static string Gh(string[] args)
    {
        var result = GhCli.RunProcess(args, null);
        return result.Exit == 0 ? result.Out : throw new InvalidOperationException($"gh {string.Join(' ', args.Take(2))} failed ({result.Exit}): {result.Err.Trim()}");
    }

    static (int Code, string Text) Git(string[] args)
    {
        var start = new ProcessStartInfo("git") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start.");
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        stderr.GetAwaiter().GetResult();
        return (process.ExitCode, stdout);
    }
}
