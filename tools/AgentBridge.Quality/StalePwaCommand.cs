using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

internal static class StalePwaCommand
{
    const string Usage = """
          stale-pwa --config-path FILE --newest-path FILE [--max-age-hours 24]
              Check the served config.js against {sha,date} for main's newest PWA
              change, offline. Exit 1 for stale/unreadable inputs, 0 when fresh.
        """;
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    [QualityCommand("stale-pwa", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY"));

    internal static int Run(IReadOnlyList<string> args, TextWriter output, string? summaryPath = null)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            output.WriteLine(Usage);
            return 0;
        }
        var configPath = "";
        var newestPath = "";
        double maxAge = 24;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
        {
            if (i + 1 == args.Count || !seen.Add(args[i]) ||
                args[i] is not ("--config-path" or "--newest-path" or "--max-age-hours") ||
                (args[i] == "--max-age-hours" && !double.TryParse(args[i + 1], NumberStyles.Float, Invariant, out maxAge)))
            {
                output.WriteLine("stale-pwa: expected --config-path FILE --newest-path FILE [--max-age-hours NUMBER]");
                return 2;
            }
            if (args[i] == "--config-path") configPath = args[i + 1];
            if (args[i] == "--newest-path") newestPath = args[i + 1];
        }
        try
        {
            var config = ReadText(configPath, "config.js");
            var servedSha = Stamp(config, "APP_VERSION");
            if (!IsSha(servedSha))
                throw new Unread("config.js has no APP_VERSION that is a 40-hex commit (an unstamped or foreign build)");
            var builtAt = Instant(Stamp(config, "BUILT_AT")) ??
                throw new Unread("config.js has no BUILT_AT that is an ISO 8601 time");
            var json = ReadText(newestPath, "main's newest PWA-changing commit");
            using var document = ParseNewest(json);
            var newest = document.RootElement;
            if (newest.ValueKind != JsonValueKind.Object)
                throw new Unread("main has no newest PWA-changing commit to compare with");
            var newestSha = Property(newest, "sha");
            if (!IsSha(newestSha))
                throw new Unread("main's newest PWA-changing commit has no 40-hex sha");
            var newestAt = NewestInstant(Property(newest, "date")) ??
                throw new Unread("main's newest PWA-changing commit has no ISO 8601 date");
            var lag = (newestAt - builtAt).TotalHours;
            var lagText = lag.ToString("0.0", Invariant);
            var served = servedSha[..8];
            var main = newestSha[..8];
            var limit = maxAge.ToString(Invariant);
            var line = $"app.slipgates.com serves {served}";
            if (servedSha == newestSha)
                return Emit(output, summaryPath, 0, "ok", $"{line}, main's newest PWA change");
            line += $" (built {builtAt.ToString("u", Invariant)}), {lagText} h";
            if (lag <= maxAge)
                return Emit(output, summaryPath, 0, "ok", $"{line} behind main's newest PWA change {main}: within the {limit} h limit");
            return Emit(output, summaryPath, 1, "**STALE**",
                $"{line} older than main's newest PWA change {main} (committed {newestAt.ToString("u", Invariant)}); the limit is {limit} h. Pages may be held or failing: see the Pages workflow's gate and #4369");
        }
        catch (Unread e)
        {
            return Emit(output, summaryPath, 1, "**unreadable**", e.Message,
                "; failing closed, because an unreadable site or history must never read as fresh (#4369)");
        }
    }

    sealed class Unread(string message) : Exception(message);

    static string ReadText(string path, string what)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new Unread($"{what} was not read (no file)");
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new Unread($"{what} was not read");
        }
        return string.IsNullOrWhiteSpace(text) ? throw new Unread($"{what} was empty") : text;
    }

    static string Stamp(string config, string name) =>
        Regex.Match(config, $"^export const {name} = \"([^\"\\r\\n]*)\";\\s*$",
            RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Groups[1].Value;

    static bool IsSha(string text) => Regex.IsMatch(text, "^[0-9a-f]{40}$");

    static DateTimeOffset? Instant(string text) =>
        Regex.IsMatch(text, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$", RegexOptions.IgnoreCase) &&
        DateTimeOffset.TryParse(text, Invariant, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    static DateTimeOffset? NewestInstant(string text)
    {
        // ConvertFrom-Json first auto-converts these ISO strings to DateTime, including local time without a zone.
        if (Regex.IsMatch(text, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}(:?\d{2})?)?$") &&
            DateTime.TryParse(text, Invariant, DateTimeStyles.RoundtripKind, out var date))
            return new DateTimeOffset(date);
        return Instant(text);
    }

    static JsonDocument ParseNewest(string json)
    {
        try
        {
            return JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException) { throw new Unread("main's newest PWA-changing commit was not JSON"); }
    }

    static string Property(JsonElement root, string name)
    {
        var property = root.EnumerateObject().LastOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString()! : "";
    }

    static int Emit(TextWriter output, string? summaryPath, int code, string state, string line, string suffix = "")
    {
        output.WriteLine($"::{(code == 0 ? "notice" : "error")} title=stale-PWA alarm::{line}{suffix}");
        if (!string.IsNullOrEmpty(summaryPath))
        {
            try { File.AppendAllText(summaryPath, $"stale-PWA alarm: {state}, {line}{Environment.NewLine}"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                output.WriteLine("::error title=stale-PWA alarm::step summary could not be written");
                return 1;
            }
        }
        return code;
    }
}
