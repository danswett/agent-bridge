using System.Globalization;
using System.Text;

namespace AgentBridge.Quality;

static class CiSpeedOutput
{
    static string Number(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
    static string Percent(double? value) => value.HasValue ? Number(value.Value) + "%" : "no data";
    static string Stat(string label, CiSpeed.Stats? value) => value is null ? $"{label} no data"
        : $"{label} median {Number(value.Median)} p90 {Number(value.P90)} min";

    internal static string Summary(CiSpeed.Result result, string pattern)
    {
        var notes = new List<string> { $"{result.Success} success", $"{result.Red} red",
            $"{result.Cancelled} cancelled left out", $"{result.Running} running left out" };
        if (result.Other > 0) notes.Add($"{result.Other} other");
        if (result.Reruns > 0) notes.Add($"{result.Reruns} re-run(s): their gate-from-created includes the earlier attempt");
        if (result.Unread > 0) notes.Add($"{result.Unread} unread");
        var days = result.Days.Count == 0 ? "no data"
            : string.Join(", ", result.Days.Select(d => $"{d.Date} {Percent(d.RedPercent)}"));
        var gates = result.GateNames.Count == 0 ? $"none matched {pattern}" : string.Join(", ", result.GateNames);
        // The script prints the raw overall ratio, unlike its pre-rounded daily values.
        var red = result.Red + result.Success == 0 ? null : (double?)(100d * result.Red / (result.Red + result.Success));
        return $"ci-speed main push, last {result.SampledRuns} runs ({string.Join(", ", notes)}): "
            + $"{Stat("merge gate from created", result.GateFromCreated)}; {Stat("from started", result.GateFromStarted)}; "
            + $"{Stat("full run", result.Full)}; {Stat("gate queue", result.Queue)}; "
            + $"red {Percent(red)}; red per PT day: {days}; gate jobs: {gates}";
    }

    internal static void WriteCsv(CiSpeed.Result result, string? runsPath, string? daysPath)
    {
        if (runsPath is not null)
            Write(runsPath, ["run_id", "created_at", "day", "conclusion", "attempt", "gate_jobs", "gate_names",
                "gate_from_created_min", "gate_from_started_min", "full_min", "queue_min"],
                result.Rows.Select(r => new string?[] { r.RunId.ToString(CultureInfo.InvariantCulture), r.CreatedAt,
                    r.Day, r.Conclusion ?? "", r.Attempt.ToString(CultureInfo.InvariantCulture),
                    r.GateJobs.ToString(CultureInfo.InvariantCulture), r.GateNames, Cell(r.GateFromCreated),
                    Cell(r.GateFromStarted), Cell(r.Full), Cell(r.Queue) }));
        if (daysPath is not null)
            Write(daysPath, ["day", "success", "red", "red_pct"], result.Days.Select(d => new string?[] { d.Date,
                d.Success.ToString(CultureInfo.InvariantCulture), d.Red.ToString(CultureInfo.InvariantCulture), Cell(d.RedPercent) }));
    }

    static string? Cell(double? value) => value?.ToString(CultureInfo.InvariantCulture);
    // Export-Csv quotes strings but leaves null cells bare.
    static string Quote(string? value) => value is null ? "" : "\"" + value.Replace("\"", "\"\"") + "\"";

    static void Write(string path, string[] header, IEnumerable<string?[]> rows)
    {
        try
        {
            // CreateNew refuses any existing path, so links or aliases to snapshots or the other CSV are never overwritten.
            using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(false));
            var first = true;
            foreach (var row in rows)
            {
                // Export-Csv writes an empty file, without a header, when there are no records.
                if (first) writer.WriteLine(string.Join(",", header.Select(Quote)));
                first = false;
                writer.WriteLine(string.Join(",", row.Select(Quote)));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Cannot write CI-speed CSV '{path}': {e.Message}", e);
        }
    }
}
