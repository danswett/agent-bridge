using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// The daily whole ring's alarm (#2567): a red scheduled ci.yml run on main is one comment on the standing ring-drift
// issue, naming the run, each failed job and the runner image it ran on. A green run writes nothing.
static class RingDriftCommand
{
    internal const string Usage = """
          ring-drift --run-id N --attempt N --issue N [--repository OWNER/REPO]
              Comment once on the ring-drift issue, through gh, when a scheduled main CI run has a failed job:
              the run, each failed job and its runner image. Writes nothing when no job failed.
        """;
    static readonly Regex Stamp = new(@"^\S+Z ");

    [QualityCommand("ring-drift", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, FullRedCommand.ExecuteGh);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, string> gh)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
            if (args[i] is not ("--run-id" or "--attempt" or "--issue" or "--repository") || i + 1 == args.Count || !options.TryAdd(args[i], args[++i]))
                throw new ArgumentException("ring-drift: invalid options.");
        long Number(string name) => long.TryParse(options.GetValueOrDefault(name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n : throw new ArgumentException($"ring-drift needs {name} N.");
        var (runId, attempt, issue) = (Number("--run-id"), Number("--attempt"), Number("--issue"));
        var repository = options.GetValueOrDefault("--repository") ?? Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "";
        var prefix = $"repos/{repository}";
        var run = Json(gh(["api", $"{prefix}/actions/runs/{runId}"]));
        if (Text(run, "event") != "schedule" || Text(run, "head_branch") != "main")
        {
            output.WriteLine($"Passed over: run {runId} is a {Text(run, "event")} run on {Text(run, "head_branch")}, not the scheduled main run.");
            return 0;
        }
        var failed = Json(gh(["api", $"{prefix}/actions/runs/{runId}/attempts/{attempt}/jobs?per_page=100", "--paginate", "--slurp"]))
            .EnumerateArray().SelectMany(page => page.GetProperty("jobs").EnumerateArray())
            // Cancelled too: this runs only when the run was not, so a cancelled leg timed out or lost its runner.
            .Where(job => Text(job, "conclusion") is "failure" or "timed_out" or "cancelled" && Text(job, "name") != "ring-drift").ToArray();
        if (failed.Length == 0)
        {
            output.WriteLine($"No failed job in run {runId}: nothing written.");
            return 0;
        }
        var sha = Text(run, "head_sha");
        var lines = new List<string>
        {
            $"<!-- ring-drift-run:{runId}/{attempt} -->",
            $"Daily whole-ring run [{runId}]({Text(run, "html_url")}) on main at [{sha[..Math.Min(7, sha.Length)]}](https://github.com/{repository}/commit/{sha}) is red: {failed.Length} failed job(s).",
            "", "| Job | Result | Runner | Image | Image version |", "|---|---|---|---|---|",
        };
        foreach (var job in failed)
        {
            string log;
            try { log = gh(["api", $"{prefix}/actions/jobs/{job.GetProperty("id").GetInt64()}/logs"]); }
            catch (InvalidOperationException) { log = ""; }
            var (image, version) = Image(log);
            var labels = job.TryGetProperty("labels", out var l) && l.ValueKind == JsonValueKind.Array
                ? string.Join(", ", l.EnumerateArray().Select(label => label.GetString())) : "";
            lines.Add($"| [{Cell(Text(job, "name"))}]({Text(job, "html_url")}) | {Text(job, "conclusion")} | {Cell(labels)} | {Cell(image)} | {Cell(version)} |");
        }
        lines.AddRange(["", "Each app job's \"SDK and runner image\" step logs the image and `dotnet --info`."]);
        gh(["api", "-X", "POST", $"{prefix}/issues/{issue}/comments", "-f", "body=" + string.Join("\n", lines)]);
        output.WriteLine($"Commented on #{issue}: {failed.Length} failed job(s) in run {runId}.");
        return 0;
    }

    // The runner's own "Runner Image" group at the top of every hosted job's log.
    internal static (string Image, string Version) Image(string log)
    {
        string image = "not recorded", version = "not recorded";
        var inGroup = false;
        foreach (var raw in log.Split('\n'))
        {
            var line = Stamp.Replace(raw.TrimEnd('\r'), "");
            if (line == "##[group]Runner Image") { inGroup = true; continue; }
            if (!inGroup) continue;
            if (line.StartsWith("##[endgroup]", StringComparison.Ordinal)) break;
            if (line.StartsWith("Image: ", StringComparison.Ordinal)) image = line["Image: ".Length..].Trim();
            if (line.StartsWith("Version: ", StringComparison.Ordinal)) version = line["Version: ".Length..].Trim();
        }
        return (image, version);
    }

    static JsonElement Json(string text)
    {
        try { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }
        catch (JsonException e) { throw new InvalidOperationException("ring-drift: gh returned invalid JSON.", e); }
    }
    static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    static string Cell(string text) => text.Length == 0 ? "-" : text.Replace("|", "\\|", StringComparison.Ordinal);
}
