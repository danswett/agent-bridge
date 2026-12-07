using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class ReadingStampCommand
{
    internal const string Usage = """
          reading-stamp --path FILE --id ID --clock TIME --limit-minutes N
              Checks one archived JSON reading's host and timestamp with an explicit clock.
              Clock and since must include a complete ISO date (yyyy-MM-dd).
              N is 0..60. Exit 0 = matching host and ok stamp, 1 = not valid, 2 = error.
              Primitive only: not identity, provenance, a full gate or retirement permission.
        """;
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const DateTimeStyles Utc = DateTimeStyles.AssumeUniversal;

    [QualityCommand("reading-stamp", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
        {
            if (args[i] is not ("--path" or "--id" or "--clock" or "--limit-minutes") ||
                i + 1 == args.Count || string.IsNullOrEmpty(args[i + 1]) ||
                args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                !options.TryAdd(args[i], args[i + 1]))
                return Error(output, "expected --path FILE --id ID --clock TIME --limit-minutes N; use --help.");
        }
        if (options.Count != 4)
            return Error(output, "expected --path FILE --id ID --clock TIME --limit-minutes N; use --help.");
        if (!int.TryParse(options["--limit-minutes"], NumberStyles.Integer, Inv, out var limit) || limit is < 0 or > 60)
            return Error(output, "limit-minutes must be an integer from 0 through 60.");
        if (!TryTime(options["--clock"], out var clock))
            return Error(output, "clock must be a parseable time including a complete ISO date.");
        try
        {
            var bytes = File.ReadAllBytes(options["--path"]);
            var offset = bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? System.Text.Encoding.UTF8.Preamble.Length : 0;
            using var document = JsonDocument.Parse(bytes.AsMemory(offset));
            var reading = document.RootElement;
            if (reading.ValueKind != JsonValueKind.Object ||
                reading.EnumerateObject().Select(JsonName).Distinct(StringComparer.Ordinal).Count() !=
                reading.EnumerateObject().Count())
                return Error(output, "reading must be an object without duplicate properties.");
            var id = options["--id"];
            var hostMatches = reading.TryGetProperty("host", out var host) && host.ValueKind == JsonValueKind.String &&
                string.Equals(JsonString(host), id, StringComparison.Ordinal);
            var stamp = CheckStamp(reading, SafeName(id), clock, limit);
            output.WriteLine(JsonSerializer.Serialize(new
            {
                hostMatches, code = stamp.Code, message = stamp.Message, readAt = stamp.ReadAt
            }));
            return hostMatches && stamp.Code == "ok" ? 0 : 1;
        }
        catch (JsonException) { return Error(output, "invalid reading JSON."); }
        catch (IOException) { return Error(output, "cannot read input."); }
        catch (UnauthorizedAccessException) { return Error(output, "cannot access input."); }
        catch (ArgumentException) { return Error(output, "invalid path or clock bounds."); }
        catch (NotSupportedException) { return Error(output, "unsupported input path."); }
        catch (FormatException) { return Error(output, "since must include a complete ISO date after a valid readAt."); }
    }

    static bool TryTime(string? text, out DateTimeOffset time)
    {
        time = default;
        return text is not null && Regex.IsMatch(text, @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}(?:[T ]|\z)") &&
            DateTimeOffset.TryParse(text, Inv, Utc, out time);
    }

    static string? JsonString(JsonElement value)
    {
        try { return value.GetString(); }
        catch (InvalidOperationException) { throw new JsonException(); }
    }

    static string JsonName(JsonProperty value)
    {
        try { return value.Name; }
        catch (InvalidOperationException) { throw new JsonException(); }
    }

    static int Error(TextWriter output, string message)
    {
        output.WriteLine("reading-stamp: error: " + message);
        return 2;
    }

    static string SafeName(string text)
    {
        var safe = Regex.Replace(text, "[^A-Za-z0-9._-]", "?");
        return safe[..Math.Min(64, safe.Length)];
    }

    sealed record Stamp(string Code, string? Message, DateTimeOffset? ReadAt);

    static Stamp CheckStamp(JsonElement reading, string id, DateTimeOffset clock, int limit)
    {
        if (!reading.TryGetProperty("readAt", out var value))
            return new("missing-readAt", $"host {id}: reading has no readAt (missing-readAt)", null);
        var why = "is not a UTC time of whole seconds such as 2026-11-20T12:00:00Z";
        var at = default(DateTimeOffset);
        var valid = value.ValueKind == JsonValueKind.String &&
            Regex.IsMatch(JsonString(value)!, @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z\z") &&
            DateTimeOffset.TryParseExact(JsonString(value), "yyyy-MM-dd'T'HH:mm:ss'Z'", Inv, Utc, out at);
        if (valid)
        {
            if (!reading.TryGetProperty("since", out var since) || since.ValueKind != JsonValueKind.String ||
                !TryTime(JsonString(since), out var start))
                throw new FormatException();
            if (start > at) { valid = false; why = "is before since"; }
        }
        if (!valid)
            return new("bad-readAt", $"host {id}: bad-readAt (readAt {why})", null);
        // Compute both bounds before classifying, as the archived PowerShell primitive does.
        var upper = clock.AddMinutes(limit);
        var lower = clock.AddMinutes(-limit);
        var shown = at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv);
        var nowShown = clock.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv);
        var code = at > upper ? "future-readAt" : at < lower ? "stale-reading" : "ok";
        return new(code, code == "ok" ? null :
            $"host {id}: {code} (readAt {shown}, now {nowShown}, limit {limit} min)", at);
    }
}
