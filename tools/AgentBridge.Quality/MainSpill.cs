using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// The burst valve for <c>ab-ci-main</c> (docs/design/ci-runners.md, "Burst spill"). A main push puts plan, the
/// <c>AB_CI_MAIN_PUSH_SHARDS</c> shards and product-complete on that pool, and GitHub hands a pool's queued jobs out in
/// no promised order, so in a merge burst every run's jobs interleave and none finishes (Dec 15: 17 merges in two
/// minutes, the oldest run's product-complete queued 74 minutes behind newer runs' shards). The plan job counts the
/// earlier main-push CI runs still unfinished; at <c>AB_CI_MAIN_SPILL_AHEAD</c> or more, this run's shards and
/// product-complete go hosted. Any failure writes nothing, which leaves the run on the pool as before.
/// </summary>
static class MainSpill
{
    const string Usage = """
          main-spill [--repository OWNER/REPO]
              Write the plan job's main-spill output: 'true' when AB_CI_MAIN_SPILL_AHEAD
              or more earlier main-push ci.yml runs are unfinished, so this run's
              product shards and product-complete run hosted, not on ab-ci-main.
        """;
    public const string Variable = "AB_CI_MAIN_SPILL_AHEAD";
    // One page of the newest 100 runs, which holds this run and any newer ones too: a threshold up to 20 leaves room for 79 newer.
    const int Page = 100;
    const int MaxAhead = 20;

    [QualityCommand("main-spill", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, RerunKnownFlakesCommand.ExecuteGh, Environment.GetEnvironmentVariable);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, string> gh, Func<string, string?> env)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        try
        {
            var repository = args switch { [] => env("GITHUB_REPOSITORY") ?? "", ["--repository", var value] => value,
                _ => throw new ArgumentException("Expected only --repository OWNER/REPO.") };
            if (!Regex.IsMatch(repository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z"))
                throw new ArgumentException("Give --repository OWNER/REPO (or GITHUB_REPOSITORY).");
            if (!int.TryParse(env(Variable), NumberStyles.None, CultureInfo.InvariantCulture, out var ahead) || ahead is < 1 or > MaxAhead)
                throw new ArgumentException($"{Variable} must be a whole number from 1 to {MaxAhead}.");
            if (!long.TryParse(env("GITHUB_RUN_ID"), NumberStyles.None, CultureInfo.InvariantCulture, out var runId) || runId <= 0)
                throw new ArgumentException("GITHUB_RUN_ID is required.");
            var destination = env("GITHUB_OUTPUT");
            if (string.IsNullOrEmpty(destination)) throw new ArgumentException("GITHUB_OUTPUT is required.");
            var unfinished = Earlier(gh(["api", $"repos/{repository}/actions/workflows/ci.yml/runs?branch=main&event=push&per_page={Page}"]), runId);
            var spill = unfinished >= ahead;
            File.AppendAllText(destination, $"main-spill={(spill ? "true" : "false")}\n");
            output.WriteLine($"{unfinished} earlier main-push run(s) unfinished (spill at {ahead}): "
                + (spill ? "product shards and product-complete run hosted." : "this run keeps ab-ci-main."));
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or JsonException or IOException or
            UnauthorizedAccessException or InvalidDataException or KeyNotFoundException or FormatException or System.ComponentModel.Win32Exception)
        { output.WriteLine($"main-spill: {e.Message} This run keeps ab-ci-main."); return 1; }
    }

    /// <summary>Main-push runs on the page older than <paramref name="runId"/> (a lower id) that haven't completed.</summary>
    internal static int Earlier(string json, long runId)
    {
        using var page = JsonDocument.Parse(json);
        var runs = page.RootElement.GetProperty("workflow_runs");
        if (runs.ValueKind != JsonValueKind.Array) throw new InvalidDataException("workflow_runs isn't a list.");
        return runs.EnumerateArray().Count(r => r.GetProperty("id").GetInt64() < runId
            && r.GetProperty("event").GetString() == "push" && r.GetProperty("head_branch").GetString() == "main"
            && r.GetProperty("status").GetString() != "completed");
    }
}
