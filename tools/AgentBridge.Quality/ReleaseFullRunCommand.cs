using System.Text.Json;

namespace AgentBridge.Quality;

static class ReleaseFullRunCommand
{
    internal const string Usage = """
          release-full-run --sha SHA [--repository OWNER/REPO] [--rows JSON]
              Without rows, prints the bounded FULL-run API path scoped to repository and SHA.
              With a JSON array of TSV rows, prints the first exact-SHA main push, workflow_run
              or workflow_dispatch row that was not skipped as JSON (Id, Conclusion), or null.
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
                output.WriteLine($"repos/{repository}/actions/workflows/full.yml/runs?head_sha={sha}&per_page=20");
                return 0;
            }
            var rows = JsonSerializer.Deserialize<string?[]>(json) ?? throw new JsonException();
            foreach (var row in rows)
            {
                var fields = (row ?? "").Split('\t');
                if (fields.Length < 5 || (fields.Length > 5 && fields[5].Length != 0 && fields[5] != repository))
                    continue;
                // A skipped run tested nothing: full.yml skips every job for a CI completion that wasn't a push (#2567).
                if (fields[1] == "skipped")
                    continue;
                if (fields[2] == sha && fields[3] is "push" or "workflow_run" or "workflow_dispatch" && fields[4] == "main")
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
}
