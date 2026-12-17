using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Quality;

static class RedMinutesCommand
{
    internal const string Usage = """
          red-minutes --runs-file FILE --now ISO8601 --hours N
              Offline JSON report of main's red spells and hourly 10/3/30 targets.
              Requires a local run array (or single run), explicit UTC/offset clock and positive window.
              No GitHub reads, cache updates or Pacific-time text formatter; existing callers unchanged.
        """;
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    internal sealed record Spell(DateTimeOffset From, DateTimeOffset To, string? Sha, string? Url);

    internal static IReadOnlyList<Spell> GetSpells(
        IEnumerable<(DateTimeOffset At, string Conclusion, string? Sha, string? Url)> runs, DateTimeOffset now)
    {
        var spells = new List<Spell>();
        (DateTimeOffset At, string Conclusion, string? Sha, string? Url)? open = null;
        foreach (var run in runs.OrderBy(r => r.At))
        {
            if (run.At > now) continue;
            if (!string.Equals(run.Conclusion, "success", StringComparison.InvariantCultureIgnoreCase)) open ??= run;
            else if (open is { } first)
            {
                spells.Add(new(first.At, run.At, first.Sha, first.Url));
                open = null;
            }
        }
        if (open is { } last) spells.Add(new(last.At, now, last.Sha, last.Url));
        return spells;
    }

    [QualityCommand("red-minutes", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args.ToArray(), output);

    internal static int Run(string[] args, TextWriter output)
    {
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i++)
            {
                var name = args[i];
                if (name is not ("--runs-file" or "--now" or "--hours") || i + 1 == args.Length ||
                    args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(name, args[++i]))
                    throw new ArgumentException("Expected unique --runs-file, --now and --hours values.");
            }
            string Need(string name) => options.GetValueOrDefault(name) ??
                throw new ArgumentException("Requires --runs-file, --now and --hours.");
            var now = Clock(JsonSerializer.SerializeToElement(Need("--now")));
            if (!int.TryParse(Need("--hours"), NumberStyles.Integer, Inv, out var hours) || hours <= 0 ||
                hours > (now - DateTimeOffset.MinValue).TotalHours)
                throw new ArgumentException("--hours must be positive and within the clock range.");
            using var snapshot = JsonDocument.Parse(File.ReadAllText(Need("--runs-file")));
            var root = snapshot.RootElement;
            var runs = root.ValueKind switch
            {
                JsonValueKind.Array => root.EnumerateArray().ToArray(),
                JsonValueKind.Object => [root],
                _ => throw new FormatException("Run snapshot must be an array or run object.")
            };
            var done = new List<(DateTimeOffset At, string Conclusion, string? Sha, string? Url)>();
            var ids = new List<long?>();
            foreach (var run in runs)
            {
                if (run.ValueKind != JsonValueKind.Object || !run.TryGetProperty("conclusion", out _))
                    throw new FormatException("Each run requires a conclusion (null for in-progress).");
                var conclusion = Text(run, "conclusion")?.ToLowerInvariant();
                if (conclusion is not ("success" or "failure" or "timed_out" or "startup_failure")) continue;
                if (!run.TryGetProperty("updated_at", out var at))
                    throw new FormatException("Finished red/success runs require updated_at.");
                done.Add((Clock(at), conclusion, Text(run, "head_sha"), Text(run, "html_url")));
                ids.Add(run.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var n) ? n : null);
            }
            // Main's CI runs finish in any order: a run that finished after a newer one (by id) never set main's state (as RevertCulprit).
            done = done.Where((r, i) => ids[i] is not { } mine || !done.Where((_, j) => ids[j] > mine).Any(newer => newer.At <= r.At)).ToList();
            var spells = GetSpells(done, now);
            var start = now.AddHours(-hours);
            var hourly = new double[hours];
            for (var i = 0; i < hours; i++)
            {
                var a = start.AddHours(i);
                var b = a.AddHours(1);
                double minutes = 0;
                foreach (var spell in spells)
                {
                    var lo = spell.From > a ? spell.From : a;
                    var hi = spell.To < b ? spell.To : b;
                    if (hi > lo) minutes += (hi - lo).TotalMinutes;
                }
                hourly[i] = Math.Round(minutes, 1);
            }
            var p90 = hourly.Order().ElementAt((int)Math.Ceiling(0.9 * hours) - 1);
            var total = Math.Round(hourly.Sum(), 1);
            var mean = Math.Round(total / hours, 1);
            var inWindow = spells.Where(s => s.To > start).ToArray();
            // Legacy longest/list durations include the pre-window part; only hourly totals clip it.
            var longest = inWindow.Length == 0 ? 0 : Math.Round(inWindow.Max(s => (s.To - s.From).TotalMinutes));
            var over = new List<string>();
            if (p90 > 10) over.Add("p90");
            if (mean > 3) over.Add("mean");
            if (longest > 30) over.Add("longest spell");
            var line = FormattableString.Invariant($"Main red, last {hours} h: {Math.Round(total)} of {(long)hours * 60} min ({Math.Round(100 * total / (hours * 60d))}%); per hour p90 {p90} min (target 10), mean {mean} (target 3); longest spell {longest} min (target 30); {inWindow.Length} spell(s). ") +
                (over.Count == 0 ? "Within target." : "Over target: " + string.Join(", ", over) + ".");
            output.WriteLine(JsonSerializer.Serialize(new
            {
                hours,
                red_minutes = total,
                p90_per_hour = p90,
                mean_per_hour = mean,
                longest_spell_min = longest,
                spells = inWindow.Length,
                over_target = over,
                line,
                spell_list = inWindow.Select(s => new
                {
                    from = s.From.UtcDateTime.ToString("o", Inv),
                    to = s.To.UtcDateTime.ToString("o", Inv),
                    minutes = Math.Round((s.To - s.From).TotalMinutes),
                    first_red_sha = s.Sha,
                    run = s.Url
                })
            }));
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or JsonException or IOException or UnauthorizedAccessException)
        {
            output.WriteLine(e switch
            {
                JsonException => "red-minutes: malformed run snapshot JSON.",
                IOException or UnauthorizedAccessException => "red-minutes: cannot read run snapshot.",
                FormatException => "red-minutes: invalid run fields or clock; expected ISO8601 timestamps.",
                _ => "red-minutes: requires unique --runs-file, --now and positive --hours within clock range."
            });
            return 2;
        }
    }

    static DateTimeOffset Clock(JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        var zone = text.EndsWith('Z') || (text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':');
        if (!zone || !value.TryGetDateTimeOffset(out var time))
            throw new FormatException("Clock and updated_at must be ISO8601 timestamps.");
        return time.ToUniversalTime();
    }

    static string? Text(JsonElement run, string name)
    {
        if (!run.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw new FormatException("Run fields must be strings or null.");
        return value.GetString();
    }
}
