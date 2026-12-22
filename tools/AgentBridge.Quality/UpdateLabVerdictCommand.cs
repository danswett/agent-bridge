using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Quality;

// The update lab's judge as a command: what the harness recorded (run.json) and what the outside
// probe saw (its readings), turned into result.json and a summary for the job. A run record or
// readings that cannot be read are the harness's failure, so the verdict is invalid, never a
// fail and never an exception: the lab always ends in a verdict.
internal static class UpdateLabVerdictCommand
{
    internal const string Usage = """
          update-lab-verdict --run FILE --samples FILE --mode record|gate --out FILE [--limit-ms 5000] [--summary FILE] [--attempt 1|2]
              The update lab's verdict: pass, fail or invalid, from the harness's run record and the
              outside probe's readings, written to --out and appended to --summary. Exits 1 only for a fail
              under gate; an invalid run is reported as "lab not run" and never fails the job. --attempt 2 is
              the retry of an invalid run on a fresh runner: invalid again is "lab not run twice", a warning.
        """;

    [QualityCommand("update-lab-verdict", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        var options = UpdateLabProbe.Options("update-lab-verdict", args, ["run", "samples", "mode", "out"], ["limit-ms", "summary", "attempt"]);
        var mode = options["mode"];
        _ = UpdateLabVerdict.ExitCode(UpdateLabVerdict.Pass, mode);
        var limit = UpdateLabProbe.Number(options, "limit-ms", (int)UpdateLabVerdict.LimitMs);
        var attempt = options.GetValueOrDefault("attempt", "1") is "1" or "2" ? options.GetValueOrDefault("attempt", "1")[0] - '0'
            : throw new ArgumentException("--attempt must be 1 or 2.");
        var result = Judge(options["run"], options["samples"], limit, out var record);
        var headline = UpdateLabVerdict.Headline(result.Verdict, mode, attempt);
        var final = UpdateLabVerdict.Final(result.Verdict, attempt);
        File.WriteAllText(options["out"], JsonSerializer.Serialize(new
        {
            schemaVersion = 1, verdict = result.Verdict, headline, mode, attempt, final, limitMs = limit, reasons = result.Reasons,
            samples = result.Samples, longestSpacingMs = result.LongestSpacingMs, updates = result.Updates, run = record,
        }, new JsonSerializerOptions(UpdateLabProbe.Json) { WriteIndented = true }));
        var summary = Summary(result, headline, limit, record) + (final ? attempt > 1 ? "This is the retry on a fresh runner: its verdict is the final one.\n" : ""
            : "Not final: the lab is run once more on a fresh runner, and that run's verdict is the final one.\n");
        output.Write(summary);
        if (options.TryGetValue("summary", out var path)) File.AppendAllText(path, summary);
        // Seen on the run's own page, where a green job would otherwise say nothing: the candidate was not judged.
        if (final && result.Verdict == UpdateLabVerdict.Invalid)
            output.WriteLine("::warning title=Update lab not run twice::The update lab was invalid on two fresh runners, so this candidate was not judged. It is not blocked and it has not passed.");
        return UpdateLabVerdict.ExitCode(result.Verdict, mode);
    }

    static UpdateLabResult Judge(string runFile, string samplesFile, long limit, out JsonElement? record)
    {
        record = null;
        UpdateLabRun run;
        try
        {
            var text = File.ReadAllText(runFile);
            using (var document = JsonDocument.Parse(text)) record = document.RootElement.Clone();
            run = JsonSerializer.Deserialize<UpdateLabRun>(text, UpdateLabProbe.Json) ?? throw new JsonException();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(UpdateLabVerdict.Invalid, ["the harness left no run record that can be read"], [], 0, 0);
        }
        try
        {
            var samples = File.Exists(samplesFile) ? UpdateLabProbe.ReadSamples(File.ReadLines(samplesFile)) : [];
            return UpdateLabVerdict.Judge(run, samples, limit);
        }
        // Both messages are this tool's own (a line that is not a reading, a clock that went back): no system text.
        catch (InvalidDataException e) { return new(UpdateLabVerdict.Invalid, [e.Message], [], 0, 0); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(UpdateLabVerdict.Invalid, ["the outside probe's readings cannot be read"], [], 0, 0);
        }
    }

    internal static string Summary(UpdateLabResult result, string headline, long limit, JsonElement? record)
    {
        string Text(params string[] path)
        {
            var at = record ?? default;
            foreach (var name in path)
                if (at.ValueKind != JsonValueKind.Object || !at.TryGetProperty(name, out at)) return "";
            return at.ValueKind == JsonValueKind.String ? at.GetString()! : "";
        }
        static string Ms(long ms) => (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";
        var text = new StringBuilder($"### Update lab, {Text("arch")}: {headline}\n\n");
        if (Text("versions", "published") is { Length: > 0 } published)
            text.Append(CultureInfo.InvariantCulture, $"Installed {published} from its published Setup; the candidate is {Text("versions", "candidate")}.\n\n");
        if (result.Updates.Count > 0)
        {
            text.Append("| Update | Target | Reached | Took | Longest host away | Longest window gone |\n|---|---|---|---|---|---|\n");
            foreach (var u in result.Updates)
                text.Append(CultureInfo.InvariantCulture, $"| {u.Name} | {u.Target} | {(u.Reached ? "yes" : "no")} | {(u.TookMs is { } took ? Ms(took) : "")} | {Ms(u.LongestHostAwayMs)} | {Ms(u.LongestWindowGoneMs)} |\n");
            text.Append('\n');
        }
        foreach (var reason in result.Reasons) text.Append(CultureInfo.InvariantCulture, $"- {reason}\n");
        text.Append(CultureInfo.InvariantCulture, $"\n{result.Samples} readings by the outside probe, at most {result.LongestSpacingMs} ms apart; the limit judged is {Ms(limit)} for the host and for the window, each on its own.\n");
        if (Text("notes", "sessions") is { Length: > 0 } sessions) text.Append(CultureInfo.InvariantCulture, $"Sessions: {sessions}.\n");
        return text.ToString();
    }
}
