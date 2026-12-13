using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class ReleaseFullRunCommand
{
    internal const string Usage = """
          release-full-run --sha SHA [--repository OWNER/REPO] [--rows JSON]
              Without rows, prints the bounded API path of the repository's newest 100 FULL runs on main.
              With a JSON array of TSV rows, prints the first main push, workflow_run or
              workflow_dispatch row that tested SHA and was not skipped or cancelled as JSON
              (Id, Conclusion), or null. A run's title names the commit it tested.
              No network or publish.
        """;

    [QualityCommand("release-full-run", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            output.WriteLine(Usage);
            return 0;
        }
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var name = args[i];
                if (name is not ("--sha" or "--repository" or "--rows") || i + 1 >= args.Count
                    || args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(name, args[++i]))
                    throw new ArgumentException();
            }
            if (!options.TryGetValue("--sha", out var sha) || string.IsNullOrWhiteSpace(sha))
                throw new ArgumentException();
            var repository = options.GetValueOrDefault("--repository", "");
            if (!options.TryGetValue("--rows", out var json))
            {
                if (string.IsNullOrWhiteSpace(repository))
                    throw new ArgumentException();
                // By the commit a run TESTED (its title), not its head_sha, so one page of main's newest runs, past skipped ones.
                output.WriteLine($"repos/{repository}/actions/workflows/full.yml/runs?branch=main&per_page=100");
                return 0;
            }
            var rows = JsonSerializer.Deserialize<string?[]>(json) ?? throw new JsonException();
            foreach (var row in rows)
            {
                var fields = (row ?? "").Split('\t');
                if (fields.Length < 5 || (fields.Length > 5 && fields[5].Length != 0 && fields[5] != repository))
                    continue;
                // A skipped or cancelled run tested nothing to the end: full.yml skips every job for a CI completion that wasn't a push (#2567).
                if (fields[1] is "skipped" or "cancelled")
                    continue;
                // A workflow_run's head_sha is main's tip when it started, not the commit it tested: only its title (full.yml's run-name) says that.
                var tested = Tested(fields.Length > 6 ? fields[6] : null) ?? (fields[3] == "workflow_run" ? null : fields[2]);
                if (tested == sha && fields[3] is "push" or "workflow_run" or "workflow_dispatch" && fields[4] == "main")
                {
                    output.WriteLine(JsonSerializer.Serialize(new { Id = fields[0], Conclusion = fields[1] }));
                    return 0;
                }
            }
            output.WriteLine("null");
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or JsonException)
        {
            output.WriteLine("release-full-run: invalid arguments or rows; selection undetermined.");
            return 2;
        }
    }

    internal static string? Tested(string? title) => Regex.Match(title ?? "", @"\AFull ([0-9a-f]{40})\z") is { Success: true } m ? m.Groups[1].Value : null;
}
