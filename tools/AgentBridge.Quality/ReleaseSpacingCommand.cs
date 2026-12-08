using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Quality;

static class ReleaseSpacingCommand
{
    internal const string Usage = """
          release-spacing --releases FILE --now TIMESTAMP
              Reads a complete JSON releases array and an explicit ISO-8601 clock, offline.
              Reports the newest non-draft publication of any version/kind and its age.
              Exits 0 when spacing is clear (or no published release exists), 1 for an age
              under 15 minutes, 2 for invalid/unreadable input. This spacing-only query
              never grants publish permission and never fetches or publishes anything.
        """;

    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    sealed record PublishedRelease(string? Tag, DateTimeOffset At, double AgeSeconds);

    [QualityCommand("release-spacing", Usage, 11)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            output.WriteLine(Usage);
            return 0;
        }
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var name = args[i];
                if (name is not ("--releases" or "--now") || i + 1 >= args.Count
                    || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal)
                    || !options.TryAdd(name, args[++i]))
                    throw new ArgumentException();
            }
            if (!options.TryGetValue("--releases", out var file) || !options.TryGetValue("--now", out var clock))
                throw new ArgumentException();
            var now = ParseTime(clock);
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new FormatException();
            PublishedRelease? newest = null;
            foreach (var release in document.RootElement.EnumerateArray())
            {
                if (release.ValueKind == JsonValueKind.Null)
                    continue;
                if (release.ValueKind != JsonValueKind.Object)
                    throw new FormatException();
                if (release.TryGetProperty("draft", out var draft))
                {
                    if (draft.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new FormatException();
                    if (draft.GetBoolean())
                        continue;
                }
                if (!release.TryGetProperty("published_at", out var published) || published.ValueKind != JsonValueKind.String)
                    throw new FormatException();
                var at = ParseTime(published.GetString()!);
                // Validate every publication, including entries older than the current candidate.
                if (at > now)
                    throw new FormatException();
                if (newest is null || at > newest.At)
                    newest = new PublishedRelease(
                        release.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String ? tag.GetString() : null,
                        at, (now - at).TotalSeconds);
            }
            var hold = newest is not null && newest.AgeSeconds < TimeSpan.FromMinutes(15).TotalSeconds;
            output.WriteLine(JsonSerializer.Serialize(new
            {
                scope = "spacing-only",
                spacingDecision = hold ? "hold" : "clear",
                reason = newest is null ? "no-published-release" : "publication-age",
                newestRelease = newest
            }, Json));
            return hold ? 1 : 0;
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException
            or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Exception messages can contain a supplied path, timestamp or JSON fragment.
            output.WriteLine("release-spacing: invalid arguments, clock or releases snapshot; spacing undetermined (no publish permission).");
            return 2;
        }
    }

    static DateTimeOffset ParseTime(string value)
    {
        if (!DateTimeOffset.TryParseExact(value,
            ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
            throw new FormatException();
        return time;
    }
}
