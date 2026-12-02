using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

internal static class PagesRollbackCommand
{
    internal const string Usage = """
          pages-rollback --history FILE
              Evaluate a local GitHub-shaped {total_count, workflow_runs} snapshot; optional
              unreadable:true refuses it. No GitHub reads, deployment or catalog loading.
              JSON: held, fence, reason, loud. Exit 0 is a decision (possibly held);
              exit 2 is a loud input/history refusal. --help shows this help.

        """;

    [QualityCommand("pages-rollback", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal sealed record Decision(bool Held, string Fence, string Reason, bool Loud);
    static readonly Decision Unavailable = new(true, "", "rollback-history-unavailable", true);
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            output.WriteLine(Usage);
            return 0;
        }
        var state = Unavailable;
        if (args.Count == 2 && args[0] == "--history" &&
            !string.IsNullOrWhiteSpace(args[1]) && !args[1].StartsWith("--", StringComparison.Ordinal))
        {
            try
            {
                using var file = File.OpenRead(args[1]);
                using var document = JsonDocument.Parse(file);
                state = Evaluate(document.RootElement);
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Paths and parser exceptions can contain supplied secrets; only emit a fixed refusal.
                state = Unavailable;
            }
        }
        output.WriteLine(JsonSerializer.Serialize(state, Json));
        return state.Loud ? 2 : 0;
    }

    static Decision Evaluate(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || DuplicateProperties(root) ||
            (root.TryGetProperty("unreadable", out var unreadable) && unreadable.ValueKind != JsonValueKind.False) ||
            !root.TryGetProperty("total_count", out var count) || count.ValueKind != JsonValueKind.Number ||
            !count.TryGetInt64(out var total) || total < 0 ||
            !root.TryGetProperty("workflow_runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
            return Unavailable;

        var history = new List<(JsonElement Run, DateTimeOffset Created)>();
        foreach (var run in runs.EnumerateArray())
        {
            if (run.ValueKind != JsonValueKind.Object || DuplicateProperties(run) ||
                Text(run, "event") is null || Text(run, "head_branch") is null || Text(run, "display_title") is null ||
                !run.TryGetProperty("created_at", out var created) || created.ValueKind != JsonValueKind.String ||
                !created.TryGetDateTimeOffset(out var timestamp))
                return Unavailable;
            history.Add((run, timestamp));
        }
        // Validate every timestamp first; a conclusive boundary must not hide malformed input.
        foreach (var (run, _) in history.OrderByDescending(item => item.Created)
            .ThenByDescending(item => Text(item.Run, "display_title") == "Pages rollback"))
        {
            if (Text(run, "event") != "workflow_dispatch" || Text(run, "head_branch") != "main")
                continue;
            if (Text(run, "display_title") == "Pages rollback")
            {
                var sha = Text(run, "head_sha") ?? "";
                return new(true, Regex.IsMatch(sha, @"\A[0-9a-fA-F]{40}\z") ? sha : "", "rollback-active", false);
            }
            if (Text(run, "display_title") == "Pages resume" && Text(run, "status") == "completed" &&
                Text(run, "conclusion") == "success")
                return new(false, "", "rollback-resumed", false);
        }
        return total > history.Count
            ? new(true, "", "rollback-history-truncated", true)
            : new(false, "", "no-rollback", false);
    }

    static bool DuplicateProperties(JsonElement element)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return element.EnumerateObject().Any(property => !names.Add(property.Name));
    }

    static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
