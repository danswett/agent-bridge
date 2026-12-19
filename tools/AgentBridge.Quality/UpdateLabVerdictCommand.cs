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
          update-lab-verdict --run FILE --samples FILE --mode record|gate --out FILE [--limit-ms 5000] [--summary FILE] [--attempt 1|2] [--case NAME]
                             [--baseline-readings 20] [--settle-ms 30000]
              The update lab's verdict: pass, fail or invalid, from the harness's run record and the
              outside probe's readings, written to --out and appended to --summary. Exits 1 only for a fail
              under gate; an invalid run is reported as "lab not run" and never fails the job. --attempt 2 is
              the retry of an invalid run on a fresh runner: invalid again is "lab not run twice", a warning.
              --case judges the run as that case (update-lab-plan): a failure the case expects of today's
              product is a known gap, which never fails the job; any other failure is a fail.
              A pass needs the probe to have watched the whole update: --baseline-readings before the first
              offer, readings until --settle-ms after the last arrival, and the probe alive at the end.
        """;

    internal const string PlanUsage = """
          update-lab-plan --case NAME
              One case of the update lab as JSON for its harness: what is staged, each offer (the feed, what
              must then be true, what is judged), the failures expected of today's product and the target.
        """;

    [QualityCommand("update-lab-plan", PlanUsage)]
    static int Plan(IReadOnlyList<string> args, TextWriter output)
    {
        var @case = UpdateLabCases.Find(UpdateLabProbe.Options("update-lab-plan", args, ["case"], [])["case"]);
        output.WriteLine(JsonSerializer.Serialize(@case, UpdateLabProbe.Json));
        return 0;
    }

    [QualityCommand("update-lab-verdict", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        var options = UpdateLabProbe.Options("update-lab-verdict", args, ["run", "samples", "mode", "out"], ["limit-ms", "summary", "attempt", "case", "baseline-readings", "settle-ms"]);
        var mode = options["mode"];
        _ = UpdateLabVerdict.ExitCode(UpdateLabVerdict.Pass, mode);
        var limit = UpdateLabProbe.Number(options, "limit-ms", (int)UpdateLabVerdict.LimitMs);
        var attempt = options.GetValueOrDefault("attempt", "1") is "1" or "2" ? options.GetValueOrDefault("attempt", "1")[0] - '0'
            : throw new ArgumentException("--attempt must be 1 or 2.");
        var @case = options.TryGetValue("case", out var name) ? UpdateLabCases.Find(name) : null;
        var coverage = new UpdateLabCoverage(UpdateLabProbe.Number(options, "baseline-readings", 20), UpdateLabProbe.Number(options, "settle-ms", 30000));
        var result = Judge(options["run"], options["samples"], limit, @case, coverage, out var record);
        // Judged against the target either way; a case adds where that stands against today's product.
        var standing = @case is null ? result.Verdict : UpdateLabCases.Standing(@case, result);
        var headline = UpdateLabVerdict.Headline(standing, mode, attempt);
        var final = UpdateLabVerdict.Final(result.Verdict, attempt);
        File.WriteAllText(options["out"], JsonSerializer.Serialize(new
        {
            schemaVersion = 1, verdict = result.Verdict, standing, headline, mode, attempt, final, limitMs = limit, reasons = result.Reasons,
            kinds = result.Kinds, stalled = result.Stalled, beside = result.Beside, @case = @case?.Name, today = @case?.Today, target = @case?.Target, knownGaps = @case?.KnownGaps,
            samples = result.Samples, longestSpacingMs = result.LongestSpacingMs, updates = result.Updates, run = record,
        }, new JsonSerializerOptions(UpdateLabProbe.Json) { WriteIndented = true }));
        var summary = Summary(result, headline, limit, record, @case) + (final ? attempt > 1 ? "This is the retry on a fresh runner: its verdict is the final one.\n" : ""
            : "Not final: the lab is run once more on a fresh runner, and that run's verdict is the final one.\n");
        output.Write(summary);
        if (options.TryGetValue("summary", out var path)) File.AppendAllText(path, summary);
        // Seen on the run's own page, where a green job would otherwise say nothing: the candidate was not judged.
        if (final && result.Verdict == UpdateLabVerdict.Invalid)
            output.WriteLine("::warning title=Update lab not run twice::The update lab was invalid on two fresh runners, so this candidate was not judged. It is not blocked and it has not passed.");
        return UpdateLabVerdict.ExitCode(standing, mode);
    }

    static UpdateLabResult Judge(string runFile, string samplesFile, long limit, UpdateLabCase? @case, UpdateLabCoverage coverage, out JsonElement? record)
    {
        record = null;
        UpdateLabRun run;
        try
        {
            var text = File.ReadAllText(runFile);
            using (var document = JsonDocument.Parse(text)) record = document.RootElement.Clone();
            run = JsonSerializer.Deserialize<UpdateLabRun>(text, UpdateLabProbe.Json) ?? throw new JsonException();
            // JSON may say null where the record has a list or a text: such a record is as unreadable as a torn one.
            if (!Whole(run)) throw new JsonException();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(UpdateLabVerdict.Invalid, ["the harness left no run record that can be read"], [], 0, 0);
        }
        try
        {
            var samples = File.Exists(samplesFile) ? UpdateLabProbe.ReadSamples(File.ReadLines(samplesFile)) : [];
            return UpdateLabVerdict.Judge(run, samples, limit, @case: @case, coverage: coverage);
        }
        // Both messages are this tool's own (a line that is not a reading, a clock that went back): no system text.
        catch (InvalidDataException e) { return new(UpdateLabVerdict.Invalid, [e.Message], [], 0, 0); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(UpdateLabVerdict.Invalid, ["the outside probe's readings cannot be read"], [], 0, 0);
        }
    }

    static bool Whole(UpdateLabRun run)
    {
        static bool Phases(IReadOnlyList<UpdateLabPhase>? phases) => phases is not null && phases.All(p => p is { Name: not null, Outcome: not null, Detail: not null });
        return Phases(run.Setup) && Phases(run.After) && Phases(run.Lab ?? []) && run.Updates is not null
            && run.Updates.All(u => u is { Name: not null, Target: not null, AppAfter: not null, HostAfter: not null, From: not null });
    }

    internal static string Summary(UpdateLabResult result, string headline, long limit, JsonElement? record, UpdateLabCase? @case = null)
    {
        string Text(params string[] path)
        {
            var at = record ?? default;
            foreach (var name in path)
                if (at.ValueKind != JsonValueKind.Object || !at.TryGetProperty(name, out at)) return "";
            return at.ValueKind == JsonValueKind.String ? at.GetString()! : "";
        }
        static string Ms(long ms) => (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";
        var text = new StringBuilder($"### Update lab, {Text("arch")}{(@case is null ? "" : $", case {@case.Name}")}: {headline}\n\n");
        if (@case is not null)
            text.Append(CultureInfo.InvariantCulture, $"Staged: {@case.Stages}\nExpected today: {@case.Today}\nTarget (#8397): {@case.Target}\n\n");
        if (Text("versions", "published") is { Length: > 0 } published)
            text.Append(CultureInfo.InvariantCulture, $"Installed {published} from its published Setup; the candidate is {Text("versions", "candidate")}.\n\n");
        if (result.Updates.Count > 0)
        {
            text.Append("| Update | Target | Reached | Took | Longest host away | Longest window gone |\n|---|---|---|---|---|---|\n");
            foreach (var u in result.Updates)
                text.Append(CultureInfo.InvariantCulture, $"| {u.Name} | {u.Target} | {(u.Expect == UpdateLabOffer.Stay ? "not to be taken" : u.Reached ? "yes" : "no")} | {(u.TookMs is { } took ? Ms(took) : "")} | {Ms(u.LongestHostAwayMs)} | {Ms(u.LongestWindowGoneMs)} |\n");
            text.Append('\n');
        }
        for (var i = 0; i < result.Reasons.Count; i++)
        {
            // Beside each failure of a case: whether today's product was expected to fail this way.
            var known = @case is null || i >= result.Kinds.Count ? "" : @case.KnownGaps.Contains(result.Kinds[i]) ? " (known gap)" : " (NOT expected)";
            text.Append(CultureInfo.InvariantCulture, $"- {result.Reasons[i]}{known}\n");
        }
        if (result.Stalled is { } stalled) text.Append(CultureInfo.InvariantCulture, $"\nAlso: {stalled}. What it could not see is not judged; the failures above did not depend on it.\n");
        foreach (var also in result.Beside) text.Append(CultureInfo.InvariantCulture, $"\nBeside the verdict, the lab's own: {also}.\n");
        if (@case is not null && UpdateLabCases.Unseen(@case, result) is { Count: > 0 } unseen)
            text.Append(CultureInfo.InvariantCulture, $"\nKnown gaps this run did not show (closed, or not reached): {string.Join(", ", unseen)}.\n");
        text.Append(CultureInfo.InvariantCulture, $"\n{result.Samples} readings by the outside probe, at most {result.LongestSpacingMs} ms apart; the limit judged is {Ms(limit)} for the host and for the window, each on its own.\n");
        if (Text("notes", "sessions") is { Length: > 0 } sessions) text.Append(CultureInfo.InvariantCulture, $"Sessions: {sessions}.\n");
        return text.ToString();
    }
}
