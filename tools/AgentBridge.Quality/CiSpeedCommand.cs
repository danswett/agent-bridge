using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class CiSpeedCommand
{
    const string Usage = """
          ci-speed (--repo OWNER/REPO | --runs-file FILE --jobs-file FILE)
                   [--runs N] [--gate-pattern REGEX]
                   [--format json|summary] [--csv FILE] [--days-csv FILE]
              Read-only main CI timings through gh or offline snapshots; JSON, summary and CSV.
        """;

    [QualityCommand("ci-speed", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
        => Run(args, output, path => GhCli.Instance.RestHeaders(path, null, TimeSpan.FromSeconds(30)));

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<string, string> readApi)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name is not ("--repo" or "--runs-file" or "--jobs-file" or "--runs" or "--gate-pattern"
                or "--format" or "--csv" or "--days-csv")
                || ++i == args.Count || args[i].StartsWith("--", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(args[i]) || !options.TryAdd(name, args[i]))
                throw new ArgumentException("Expected unique ci-speed options with values.");
        }
        string Need(string name) => options.GetValueOrDefault(name)
            ?? throw new ArgumentException("--runs-file and --jobs-file are required.");
        var online = options.TryGetValue("--repo", out var repo);
        if (online && (options.ContainsKey("--runs-file") || options.ContainsKey("--jobs-file")))
            throw new ArgumentException("--repo cannot be combined with snapshots.");
        if (online && (!Regex.IsMatch(repo!, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*/[A-Za-z0-9_.-]+\z",
                RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))
            || repo!.Split('/').Any(part => part is "." or "..")))
            throw new ArgumentException("--repo must be OWNER/REPO.");
        var runsFile = online ? null : Need("--runs-file");
        var jobsFile = online ? null : Need("--jobs-file");
        var format = options.GetValueOrDefault("--format") ?? "json";
        if (format is not ("json" or "summary"))
            throw new ArgumentException("--format must be json or summary.");
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (!online) { paths.Add(Path.GetFullPath(runsFile!)); paths.Add(Path.GetFullPath(jobsFile!)); }
        foreach (var name in new[] { "--csv", "--days-csv" })
            if (options.TryGetValue(name, out var path) && !paths.Add(Path.GetFullPath(path)))
                throw new ArgumentException("CSV paths must differ from snapshots and each other.");
        if (!int.TryParse(options.GetValueOrDefault("--runs") ?? "100", NumberStyles.None,
                CultureInfo.InvariantCulture, out var count) || count <= 0)
            throw new ArgumentException("--runs must be a positive integer.");
        if (online && count > 1000) throw new ArgumentException("Online --runs must be at most 1000.");
        var pattern = options.GetValueOrDefault("--gate-pattern") ?? @"^(product|quality-gate)( \(|$)";
        _ = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        try
        {
            var snapshots = online ? CiSpeedCollection.Read(repo!, count, readApi)
                : (Runs: ReadSnapshot(runsFile!), Jobs: ReadSnapshot(jobsFile!));
            using var runDocument = JsonDocument.Parse(snapshots.Runs, new JsonDocumentOptions { AllowDuplicateProperties = false });
            using var jobDocument = JsonDocument.Parse(snapshots.Jobs, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = runDocument.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("workflow_runs", out var array)
                || array.ValueKind != JsonValueKind.Array || jobDocument.RootElement.ValueKind != JsonValueKind.Object)
                throw new FormatException("Expected workflow_runs array and a jobs object keyed by run ID.");
            var runs = array.EnumerateArray().Select(ReadRun).ToArray();
            var ids = new HashSet<long>();
            foreach (var run in runs)
                if (!ids.Add(run.Id)) throw new FormatException($"Duplicate run id: {run.Id}.");
            var jobs = new Dictionary<long, IReadOnlyList<CiSpeed.Job>>();
            foreach (var entry in jobDocument.RootElement.EnumerateObject())
            {
                if (!long.TryParse(entry.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0
                    || entry.Name != id.ToString(CultureInfo.InvariantCulture))
                    throw new FormatException("Each jobs key must be a positive numeric run ID.");
                var value = entry.Value;
                if (value.ValueKind == JsonValueKind.Null) continue;
                if (value.ValueKind != JsonValueKind.Array) throw new FormatException("Each known jobs entry must be an array.");
                jobs[id] = value.EnumerateArray().Select(ReadJob).ToArray();
            }
            var result = CiSpeed.Evaluate(runs, jobs, count, pattern);
            CiSpeedOutput.WriteCsv(result, options.GetValueOrDefault("--csv"), options.GetValueOrDefault("--days-csv"));
            if (format == "summary")
            {
                output.WriteLine(CiSpeedOutput.Summary(result, pattern));
                return 0;
            }
            output.WriteLine(JsonSerializer.Serialize(new
            {
                result.SampledRuns,
                result.Cancelled,
                result.Running,
                result.Unread,
                result.Success,
                result.Red,
                result.Other,
                result.Reruns,
                result.RedPercent,
                result.Rows,
                result.Days,
                result.GateNames,
                result.GateFromCreated,
                result.GateFromStarted,
                result.Full,
                result.Queue
            }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return 0;
        }
        catch (JsonException e) { throw new FormatException("Invalid CI-speed snapshot JSON.", e); }
        catch (RegexMatchTimeoutException e) { throw new ArgumentException("--gate-pattern exceeded its match timeout.", e); }
        catch (TimeoutException e) { throw new InvalidOperationException("CI-speed GitHub read timed out.", e); }
    }

    internal static string ReadSnapshot(string path, string kind = "CI-speed")
    {
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Cannot read {kind} snapshot '{path}': {e.Message}", e);
        }
    }

    internal static CiSpeed.Run ReadRun(JsonElement run)
    {
        if (run.ValueKind != JsonValueKind.Object || !run.TryGetProperty("id", out var id)
            || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var number) || number <= 0)
            throw new FormatException("Each run requires a positive numeric id.");
        var status = Text(run, "status", required: true)!;
        var conclusion = Text(run, "conclusion");
        var created = Clock(run, "created_at", required: true)!.Value;
        var measured = status.Equals("completed", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(conclusion, "cancelled", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(conclusion, "skipped", StringComparison.OrdinalIgnoreCase);
        var started = Clock(run, "run_started_at", required: measured);
        var updated = Clock(run, "updated_at", required: measured);
        var attempt = 1;
        if (run.TryGetProperty("run_attempt", out var raw)
            && (raw.ValueKind != JsonValueKind.Number || !raw.TryGetInt32(out attempt) || attempt < 1))
            throw new FormatException("run_attempt must be a positive integer when supplied.");
        // Excluded runs need only their creation clock for window ordering.
        return new(number, status, conclusion, created, started ?? created, updated ?? created, attempt);
    }

    static CiSpeed.Job ReadJob(JsonElement job)
        => new(Text(job, "name", required: true)!, Clock(job, "created_at"),
            Clock(job, "started_at"), Clock(job, "completed_at"));

    internal static string? Text(JsonElement item, string field, bool required = false)
    {
        if (item.ValueKind != JsonValueKind.Object) throw new FormatException("Snapshot entries must be objects.");
        if (!item.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null)
            return required ? throw new FormatException($"Missing {field}.") : null;
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new FormatException($"{field} must be a nonempty string.");
        return value.GetString();
    }

    internal static DateTimeOffset? Clock(JsonElement item, string field, bool required = false)
    {
        var text = Text(item, field, required);
        if (text is null) return null;
        var zone = text.EndsWith('Z') || (text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':');
        if (!zone || !item.GetProperty(field).TryGetDateTimeOffset(out var at))
            throw new FormatException($"{field} must be an ISO8601 timestamp with UTC or an offset.");
        return at;
    }
}
