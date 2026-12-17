using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class CiSpeedCollection
{
    internal static (string Runs, string Jobs) Read(string repo, int count, Func<string, string> readApi)
    {
        int? remaining = null;
        var floor = 0;
        JsonElement Get(string path)
        {
            if (remaining <= floor) throw new InvalidOperationException("CI-speed stopped at the 10% core API budget floor.");
            var raw = readApi(path).Replace("\r\n", "\n", StringComparison.Ordinal);
            var parts = raw.Split("\n\n", 2, StringSplitOptions.None);
            if (parts.Length != 2 || !Regex.IsMatch(parts[0], @"\AHTTP/\S+ 200\b",
                    RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                throw new InvalidOperationException("CI-speed GitHub read did not return HTTP 200.");
            string Header(string name)
            {
                var matches = Regex.Matches(parts[0], $@"(?mi)^{name}:[ \t]*([^\n]+)",
                    RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                return matches.Count == 1 ? matches[0].Groups[1].Value.Trim() : "";
            }
            if (Header("x-ratelimit-resource") != "core"
                || !int.TryParse(Header("x-ratelimit-limit"), NumberStyles.None, CultureInfo.InvariantCulture, out var limit) || limit <= 0
                || !int.TryParse(Header("x-ratelimit-remaining"), NumberStyles.None, CultureInfo.InvariantCulture, out var left)
                || left < 0 || left > limit)
                throw new InvalidOperationException("CI-speed requires readable core rate-limit headers.");
            remaining = left;
            floor = (int)Math.Ceiling(limit / 10d);
            using var document = JsonDocument.Parse(parts[1], new JsonDocumentOptions { AllowDuplicateProperties = false });
            return document.RootElement.Clone();
        }
        JsonElement[] Pages(string path, string field, int take)
        {
            var all = new List<JsonElement>();
            int? expectedTotal = null;
            for (var page = 1; page <= 10; page++)
            {
                var root = Get($"{path}{(path.Contains('?') ? '&' : '?')}per_page=100&page={page.ToString(CultureInfo.InvariantCulture)}");
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("total_count", out var rawTotal) || rawTotal.ValueKind != JsonValueKind.Number
                    || !rawTotal.TryGetInt32(out var total) || total < 0
                    || !root.TryGetProperty(field, out var array) || array.ValueKind != JsonValueKind.Array)
                    throw new FormatException($"CI-speed requires {field} and total_count.");
                var batch = array.EnumerateArray().ToArray();
                all.AddRange(batch);
                expectedTotal ??= total;
                if (total != expectedTotal || batch.Length > 100 || all.Count > total)
                    throw new FormatException($"CI-speed received inconsistent {field} pagination.");
                if (batch.Length < 100 && all.Count < total)
                    throw new FormatException($"CI-speed received incomplete {field}.");
                if (all.Count >= Math.Min(total, take)) return all.ToArray();
            }
            throw new FormatException($"CI-speed {field} exceeds the ten-page collection limit.");
        }

        _ = Get("rate_limit");
        var prefix = $"repos/{repo}/actions";
        var rawRuns = Pages($"{prefix}/workflows/ci.yml/runs?branch=main&event=push", "workflow_runs", count);
        var runs = rawRuns.Select(CiSpeedCommand.ReadRun).ToArray();
        if (runs.Select(r => r.Id).Distinct().Count() != runs.Length)
            throw new FormatException("CI-speed received duplicate run IDs.");
        var jobs = new Dictionary<string, JsonElement[]>();
        foreach (var run in runs.OrderByDescending(r => r.Created).Take(count).Where(r =>
                     r.Status.Equals("completed", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(r.Conclusion, "cancelled", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(r.Conclusion, "skipped", StringComparison.OrdinalIgnoreCase)))
        {
            // Pin jobs to the observed latest attempt, not a moving /jobs?filter=latest view.
            if (!rawRuns.Single(r => r.GetProperty("id").GetInt64() == run.Id).TryGetProperty("run_attempt", out _))
                throw new FormatException("Online measured runs require run_attempt.");
            var id = run.Id.ToString(CultureInfo.InvariantCulture);
            jobs[id] = Pages($"{prefix}/runs/{id}/attempts/{run.Attempt.ToString(CultureInfo.InvariantCulture)}/jobs",
                "jobs", int.MaxValue);
        }
        return (JsonSerializer.Serialize(new { workflow_runs = rawRuns }), JsonSerializer.Serialize(jobs));
    }
}
