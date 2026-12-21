using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class RedMinutesCommand
{
    internal const string Usage = """
          red-minutes --runs-file FILE --now ISO8601 --hours N [--text]
              or: red-minutes --repository OWNER/REPO [--now ISO8601] [--hours N] [--cache-file FILE] [--text]
              JSON report of main's red spells and hourly 10/3/30 targets; --text prints Pacific spell details.
              Local snapshots stay offline. Repository reads use an ETag cache and default to UTC now / 24 hours.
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

    internal static int Run(string[] args, TextWriter output, Func<string, string?, string>? read = null, TimeProvider? clock = null,
        Action<string, string>? writeCache = null)
    {
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            var text = false;
            for (var i = 0; i < args.Length; i++)
            {
                var name = args[i];
                if (name == "--text" && !text) { text = true; continue; }
                if (name is not ("--runs-file" or "--now" or "--hours" or "--repository" or "--cache-file") || i + 1 == args.Length ||
                    args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(name, args[++i]))
                    throw new ArgumentException("Expected unique --runs-file, --now and --hours values.");
            }
            string Need(string name) => options.GetValueOrDefault(name) ??
                throw new ArgumentException("Requires --runs-file, --now and --hours.");
            var online = options.TryGetValue("--repository", out var repository);
            if (online)
            {
                if (options.ContainsKey("--runs-file") || !Regex.IsMatch(repository!, @"\A(?!\.{1,2}/)[\w.-]+/(?!\.{1,2}\z)[\w.-]+\z"))
                    throw new ArgumentException("Use one run source and a valid repository.");
                options.TryAdd("--now", DateTimeOffset.UtcNow.ToString("o", Inv));
                options.TryAdd("--hours", "24");
            }
            else if (options.ContainsKey("--cache-file")) throw new ArgumentException("Cache requires a repository.");
            var now = Clock(JsonSerializer.SerializeToElement(Need("--now")));
            if (!int.TryParse(Need("--hours"), NumberStyles.Integer, Inv, out var hours) || hours <= 0 ||
                hours > (now - DateTimeOffset.MinValue).TotalHours)
                throw new ArgumentException("--hours must be positive and within the clock range.");
            Action? saveCache = null;
            using var snapshot = JsonDocument.Parse(online
                ? ReadRuns(repository!, options.GetValueOrDefault("--cache-file") ??
                    Path.Combine(Path.GetTempPath(), "red-minutes-cache.json"), now, read, clock ?? TimeProvider.System, writeCache, out saveCache)
                : File.ReadAllText(Need("--runs-file")));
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
            saveCache?.Invoke();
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
            if (text)
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "Pacific Standard Time" : "America/Los_Angeles");
                string Pacific(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).ToString("MM-dd HH:mm", Inv) + " PT";
                output.WriteLine(line);
                foreach (var spell in inWindow)
                    output.WriteLine(FormattableString.Invariant($"  {Pacific(spell.From)} to {Pacific(spell.To)}  {Math.Round((spell.To - spell.From).TotalMinutes),4} min  first red {spell.Sha?[..Math.Min(8, spell.Sha.Length)]}  cause: (name it)  {spell.Url}"));
            }
            else output.WriteLine(JsonSerializer.Serialize(new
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
        catch (Exception e) when (e is ArgumentException or FormatException or JsonException or IOException or UnauthorizedAccessException
            or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            output.WriteLine(e switch
            {
                JsonException => "red-minutes: malformed run snapshot JSON.",
                IOException or UnauthorizedAccessException => "red-minutes: cannot read or persist run snapshot.",
                AcquisitionBudgetException => "red-minutes: run history exceeds the 10-minute acquisition budget; use --runs-file.",
                InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception =>
                    "red-minutes: cannot acquire a complete run snapshot; check GitHub access, quota and cache.",
                TimeZoneNotFoundException or InvalidTimeZoneException => "red-minutes: cannot format spell details without Pacific time-zone data.",
                FormatException => "red-minutes: invalid run fields or clock; expected ISO8601 timestamps.",
                _ => "red-minutes: requires unique --runs-file, --now and positive --hours within clock range."
            });
            return 2;
        }
    }

    sealed record Cached(string? etag, string body);
    sealed class AcquisitionBudgetException : InvalidOperationException { }
    internal static StreamReader OpenCache(string path) => new(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    internal static string ReadRuns(string repository, string cacheFile, DateTimeOffset now, Func<string, string?, string>? read, TimeProvider clock,
        Action<string, string>? writeCache, out Action saveCache)
    {
        using var reader = File.Exists(cacheFile) ? OpenCache(cacheFile) : null;
        var cache = reader is null ? [] : JsonSerializer.Deserialize<Dictionary<string, Cached>>(reader.ReadToEnd()) ??
            throw new FormatException("Invalid run cache.");
        var fresh = new Dictionary<string, Cached>();
        var runs = new List<JsonElement>();
        var started = clock.GetTimestamp();
        var cutoff = now < DateTimeOffset.UnixEpoch ? throw new ArgumentException("Repository clock precedes Unix epoch.") : now.ToUnixTimeSeconds();
        var day = cutoff - cutoff % 86400;
        var pending = new Stack<(long From, long To)>();
        pending.Push((0, DateTimeOffset.MaxValue.ToUnixTimeSeconds()));
        void Split((long From, long To) range)
        {
            if (range.From >= range.To) throw new InvalidOperationException("Run creation range exceeds GitHub's search cap.");
            var middle = range.From + (range.To - range.From) / 2;
            pending.Push((middle + 1, range.To));
            pending.Push((range.From, middle));
        }
        while (pending.TryPop(out var range))
        {
            if (range.From > cutoff) continue;
            if (range.From < day && range.To >= day) { Split(range); continue; }
            int? expectedTotal = null;
            var collected = 0;
            for (var page = 1; ; page++)
            {
                var remaining = TimeSpan.FromMinutes(10) - clock.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero) throw new AcquisitionBudgetException();
                string Stamp(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("yyyy-MM-ddTHH:mm:ssZ", Inv);
                var path = $"repos/{repository}/actions/workflows/ci.yml/runs?branch=main&event=push&created={Stamp(range.From)}..{Stamp(Math.Min(range.To, cutoff))}&per_page=100&page={page}";
                cache.TryGetValue(path, out var saved);
                var response = read is null
                    ? GhCli.Instance.RestHeaders(path, saved?.etag, remaining < TimeSpan.FromSeconds(30) ? remaining : TimeSpan.FromSeconds(30))
                    : read(path, saved?.etag);
                if (clock.GetElapsedTime(started) >= TimeSpan.FromMinutes(10)) throw new AcquisitionBudgetException();
                var parts = response.Replace("\r\n", "\n").Split("\n\n", 2);
                var status = Regex.Match(parts[0], @"\AHTTP/\S+\s+(200|304)\b").Groups[1].Value;
                int Budget(string name) => int.TryParse(Regex.Match(parts[0], $@"(?im)^{name}:\s*(\d+)").Groups[1].Value,
                    NumberStyles.None, Inv, out var value) ? value : 0;
                var limit = Budget("X-RateLimit-Limit");
                if (status != "304" && (limit <= 0 || Budget("X-RateLimit-Remaining") <= limit * .1))
                    throw new InvalidOperationException("Run read quota unavailable.");
                string body;
                if (status == "304" && saved is not null) body = saved.body;
                else if (status == "200" && parts.Length == 2)
                {
                    body = parts[1];
                    var etag = Regex.Match(parts[0], @"(?im)^etag:\s*([^\r\n]+)").Groups[1].Value.Trim();
                    saved = new(etag.Length == 0 ? null : etag, body);
                }
                else throw new InvalidOperationException("Run page unavailable.");
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("total_count", out var count) ||
                    !count.TryGetInt32(out var total) || total < 0 ||
                    !root.TryGetProperty("workflow_runs", out var items) || items.ValueKind != JsonValueKind.Array)
                    throw new FormatException("Run page requires total_count and workflow_runs.");
                // Fixed, disjoint creation ranges exclude arriving runs without losing old reruns.
                expectedTotal ??= total;
                var got = items.EnumerateArray().Select(r => JsonSerializer.SerializeToElement(
                    r.EnumerateObject().Where(p => p.Name is "conclusion" or "updated_at" or "head_sha" or "html_url" or "head_branch" or "event")
                        .ToDictionary(p => p.Name, p => p.Value))).ToArray();
                if (got.Any(r => !r.TryGetProperty("head_branch", out _) || Text(r, "event") is null))
                    throw new FormatException("Run source fields are missing.");
                fresh[path] = new(saved!.etag, JsonSerializer.Serialize(new { total_count = total, workflow_runs = got }));
                if (total >= 1000 && page == 1) { Split(range); break; }
                runs.AddRange(got);
                collected += got.Length;
                if (total != expectedTotal || got.Length > 100 || collected > total ||
                    (got.Length < 100 && collected < total))
                    throw new InvalidOperationException("Run pagination is incomplete or inconsistent.");
                if (collected == total) break;
            }
        }
        saveCache = () =>
        {
            var temporary = $"{cacheFile}.{Guid.NewGuid():N}.tmp";
            try
            {
                (writeCache ?? File.WriteAllText)(temporary, JsonSerializer.Serialize(fresh));
                try { File.Move(temporary, cacheFile); }
                catch (IOException) when (File.Exists(cacheFile)) { File.Replace(temporary, cacheFile, null); }
            }
            finally { File.Delete(temporary); }
        };
        return JsonSerializer.Serialize(runs.Where(r => Text(r, "head_branch") == "main" && Text(r, "event") == "push"));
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
