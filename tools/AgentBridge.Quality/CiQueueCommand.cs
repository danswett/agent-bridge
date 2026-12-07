using System.Text.Json;
using static AgentBridge.Quality.CiSpeedCommand;

namespace AgentBridge.Quality;

static class CiQueueCommand
{
    const string Usage = """
          ci-queue (--snapshot FILE | --repository OWNER/REPO --from TIME --until TIME
                    [--capacity FILE])
              Main queue p95 and PR Windows waits; collection is read-only, capacity explicit.
        """;
    sealed record Capacity(DateTimeOffset From, DateTimeOffset Until, bool? Idle);
    sealed record Wait(long RunId, int? RunAttempt, string Job, DateTimeOffset Created, DateTimeOffset Started)
    {
        public double Minutes => (Started - Created).TotalMinutes;
    }

    [QualityCommand("ci-queue", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
        => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output,
        Func<IReadOnlyList<string>, string>? read = null)
    {
        try
        {
            var snapshot = args.Count == 2 && args[0] == "--snapshot"
                && !string.IsNullOrWhiteSpace(args[1]) && !args[1].StartsWith("--", StringComparison.Ordinal)
                ? ReadSnapshot(args[1], "CI queue") : CiQueueCollection.Read(args, read);
            using var document = JsonDocument.Parse(snapshot,
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            var from = Clock(root, "from", true)!.Value;
            var until = Clock(root, "until", true)!.Value;
            if (until <= from) throw new FormatException("The run window must have from < until.");
            var capacity = root.TryGetProperty("hosted_capacity", out var raw)
                ? Array(raw).Select(c =>
                {
                    var start = Clock(c, "from", true)!.Value;
                    var end = Clock(c, "until", true)!.Value;
                    if (end <= start || !c.TryGetProperty("idle", out var idle)
                        || idle.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
                        throw new FormatException("Capacity needs from < until and boolean or null idle.");
                    return new Capacity(start, end, idle.ValueKind == JsonValueKind.Null ? null : idle.GetBoolean());
                }).OrderBy(c => c.From).ToArray() : [];
            for (var i = 1; i < capacity.Length; i++)
                if (capacity[i].From < capacity[i - 1].Until)
                    throw new FormatException("Hosted capacity intervals must not overlap.");

            var main = new List<double>();
            var prs = new List<Wait>();
            var unknown = new List<string>();
            var runs = Array(root.GetProperty("workflow_runs")).ToArray();
            var mainUnknown = Count(root, "total_count") != runs.Length;
            var prUnknown = mainUnknown;
            if (mainUnknown) unknown.Add("Incomplete run list.");
            var ids = new HashSet<long>();
            foreach (var run in runs)
            {
                if (!run.TryGetProperty("id", out var id) || !id.TryGetInt64(out var number)
                    || number <= 0 || !ids.Add(number))
                    throw new FormatException("Run IDs must be positive unique integers.");
                var created = Clock(run, "created_at", true)!.Value;
                var path = Text(run, "path", true);
                var kind = Text(run, "event", true);
                var branch = Text(run, "head_branch", true);
                var isMain = kind == "push" && branch == "main";
                var selected = created >= from && created < until
                    && path is "ci.yml" or ".github/workflows/ci.yml"
                    && (isMain || kind == "pull_request");
                var waits = new List<Wait>();
                var unread = false;
                if (!run.TryGetProperty("jobs", out var jobs) || jobs.ValueKind == JsonValueKind.Null)
                    unread = true;
                else
                {
                    var entries = Array(jobs).ToArray();
                    unread = Count(run, "jobs_total_count") != entries.Length;
                    foreach (var job in entries)
                    {
                        var name = Text(job, "name", true)!;
                        var start = Clock(job, "started_at");
                        var ready = Clock(job, "created_at");
                        if (start < ready) throw new FormatException("Job start must not precede job creation.");
                        if (Text(job, "conclusion") is "skipped" or "cancelled") continue;
                        if (!job.TryGetProperty("labels", out var labels) || labels.ValueKind == JsonValueKind.Null)
                        {
                            unread = true;
                            continue;
                        }
                        var names = Array(labels).Select(l => l.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(l.GetString()) ? l.GetString()!
                            : throw new FormatException("Job labels must be nonempty strings.")).ToArray();
                        if (names.Length == 0) unread = true;
                        if (!names.Any(l => l.Equals("windows", StringComparison.OrdinalIgnoreCase)
                            || l.StartsWith("windows-", StringComparison.OrdinalIgnoreCase))) continue;
                        if (start is null || ready is null) unread = true;
                        else
                        {
                            int? attempt = job.TryGetProperty("run_attempt", out _) ? Count(job, "run_attempt") : null;
                            if (attempt == 0) throw new FormatException("run_attempt must be positive.");
                            waits.Add(new(number, attempt, name, ready.Value, start.Value));
                        }
                    }
                }
                if (!selected) continue;
                if (unread)
                {
                    unknown.Add($"Run {number}: incomplete jobs, labels or queue clocks.");
                    if (isMain) mainUnknown = true;
                    else prUnknown = true;
                }
                if (isMain && waits.Count > 0) main.Add(waits.Max(w => w.Minutes));
                else if (!isMain) prs.AddRange(waits);
            }
            if (main.Count == 0)
            {
                unknown.Add("No measured main Windows queues.");
                mainUnknown = true;
            }
            main.Sort();
            double? p95 = main.Count == 0 ? null : main[(int)Math.Ceiling(.95 * main.Count) - 1];
            bool? mainBreach = mainUnknown ? null : p95 >= 2;
            var longWaits = prs.Where(w => w.Minutes > 10).Select(w => (Wait: w, Idle: IdleDuring(w, capacity))).ToArray();
            foreach (var item in longWaits.Where(w => w.Idle is null))
                unknown.Add($"Run {item.Wait.RunId}: hosted Windows capacity coverage is unknown.");
            bool? prBreach = longWaits.Any(w => w.Idle == true) ? true
                : prUnknown || longWaits.Any(w => w.Idle is null) ? null : false;
            output.WriteLine(JsonSerializer.Serialize(new
            {
                from,
                until,
                measuredMainRuns = main.Count,
                mainQueueP95Minutes = p95,
                longestPrWindowsWaitMinutes = prs.Count == 0 ? (double?)null : prs.Max(w => w.Minutes),
                mainQueueBreach = mainBreach,
                prIdleCapacityBreach = prBreach,
                unknown,
                prWindowsWaits = prs
            }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return unknown.Count > 0 ? 2 : mainBreach == true || prBreach == true ? 1 : 0;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new FormatException("Invalid CI queue snapshot JSON or field types.", e);
        }
    }

    static IEnumerable<JsonElement> Array(JsonElement value) => value.ValueKind == JsonValueKind.Array
        ? value.EnumerateArray() : throw new FormatException("Expected a snapshot array.");

    static int Count(JsonElement item, string field) => item.TryGetProperty(field, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0
        ? count : throw new FormatException($"{field} must be a nonnegative integer.");

    static bool? IdleDuring(Wait wait, IReadOnlyList<Capacity> capacity)
    {
        var cursor = wait.Created;
        var unknown = false;
        foreach (var interval in capacity.Where(c => c.From < wait.Started && c.Until > wait.Created))
        {
            if (interval.Idle == true) return true;
            if (interval.From > cursor || interval.Idle is null) unknown = true;
            if (interval.Until > cursor) cursor = interval.Until;
        }
        return unknown || cursor < wait.Started ? null : false;
    }
}
