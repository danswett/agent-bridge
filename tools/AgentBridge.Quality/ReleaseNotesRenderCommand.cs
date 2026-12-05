using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Quality;

static class ReleaseNotesRenderCommand
{
    internal const string Usage = """
          release-notes gather --repository OWNER/REPO --commit COMMIT --snapshot FILE
              Read gh's latest non-draft tag, compare subjects and commit fallback.
              Uses inherited GH_TOKEN/login; failed reads become null, never fatal.
          release-notes render --snapshot FILE --commit COMMIT --out FILE [--most N]
              Offline package Markdown, newest first; --most defaults to 15.
              JSON: required latestTag (string/null), compareSubjects (string array/null,
              oldest first); optional commitSubject (string/null). Null means unavailable.
              Fallbacks are reported as degraded; malformed input and I/O errors exit 2.

        """;

    [QualityCommand("release-notes", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run([.. args], output);

    public static int Run(string[] args, TextWriter output)
    {
        if (args.Length > 0 && args[0] == "gather")
            return ReleaseNotesGatherCommand.Run(args[1..], output);
        try
        {
            if (args is ["--help"] or ["-h"] or ["render", "--help"] or ["render", "-h"])
            {
                output.WriteLine(Usage);
                return 0;
            }
            if (args.Length == 0 || args[0] != "render")
                throw new FormatException("Expected release-notes render; use --help.");
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 1; i < args.Length; i++)
            {
                if (args[i] is not ("--snapshot" or "--commit" or "--out" or "--most"))
                    throw new FormatException("Unknown render option.");
                var name = args[i];
                if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(args[i]))
                    throw new FormatException("Render options require nonempty values.");
                if (!options.TryAdd(name, args[i]))
                    throw new FormatException("Duplicate render option.");
            }
            string Need(string name) => options.GetValueOrDefault(name) ??
                throw new FormatException("Render requires --snapshot, --commit and --out.");
            var snapshot = Path.GetFullPath(Need("--snapshot"));
            var destination = Path.GetFullPath(Need("--out"));
            var commit = Need("--commit");
            if (commit.Contains('\n') || commit.Contains('\r'))
                throw new FormatException("--commit must be a single line.");
            if (string.Equals(snapshot, destination, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new FormatException("Snapshot and notes output must be different files.");
            var most = 15;
            if (options.TryGetValue("--most", out var value) &&
                (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out most) || most <= 0))
                throw new FormatException("--most must be a positive integer.");

            var utf8 = new UTF8Encoding(false, true);
            using var document = JsonDocument.Parse(File.ReadAllText(snapshot, utf8));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new FormatException("Snapshot must be a JSON object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
                if (property.Name is not ("latestTag" or "compareSubjects" or "commitSubject") || !seen.Add(property.Name))
                    throw new FormatException("Snapshot has an unknown or duplicate field.");
            if (!seen.Contains("latestTag") || !seen.Contains("compareSubjects"))
                throw new FormatException("Snapshot requires explicit latestTag and compareSubjects fields.");
            string? Text(string name)
            {
                if (!root.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null) return null;
                if (item.ValueKind != JsonValueKind.String)
                    throw new FormatException("Snapshot text fields must be strings or null.");
                return item.GetString();
            }
            var latest = Text("latestTag");
            if (latest?.Contains('\n') == true || latest?.Contains('\r') == true)
                throw new FormatException("Snapshot latestTag must be a single line.");
            var subject = Text("commitSubject");
            var compare = root.GetProperty("compareSubjects");
            if (compare.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
                throw new FormatException("Snapshot compareSubjects must be a string array or null.");
            var subjects = new List<string>();
            if (compare.ValueKind == JsonValueKind.Array)
                foreach (var item in compare.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        throw new FormatException("Snapshot compareSubjects must contain only strings.");
                    var line = FirstLine(item.GetString()!);
                    if (line.Length > 0) subjects.Add(line);
                }
            subjects.Reverse();
            string? degradation = null;
            if (string.IsNullOrEmpty(latest) || subjects.Count == 0)
            {
                var reason = string.IsNullOrEmpty(latest) ? "latest tag unavailable" :
                    compare.ValueKind == JsonValueKind.Null ? "compare unavailable" : "compare empty";
                var line = FirstLine(subject ?? "");
                subjects = [line.Length > 0 ? line : $"Built from {commit}."];
                degradation = $"degraded ({reason}; using {(line.Length > 0 ? "commit subject" : "Built from commit")}).";
            }
            var lines = subjects.Take(most).Select(s => "- " + s).ToList();
            if (subjects.Count > most) lines.Add($"- and {subjects.Count - most} more since {latest}");
            // Set-Content joins the bullets with LF, then appends the platform newline.
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllText(destination, string.Join("\n", lines) + Environment.NewLine, utf8);
            output.WriteLine($"release-notes render: {degradation ?? $"rendered {subjects.Count} change(s)."}");
            return 0;
        }
        catch (FormatException e)
        {
            output.WriteLine($"release-notes render: {e.Message}");
        }
        catch (JsonException)
        {
            output.WriteLine("release-notes render: Invalid snapshot JSON.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            output.WriteLine("release-notes render: Cannot read snapshot or write notes output; check paths, access and UTF-8 input.");
        }
        return 2;
    }

    static string FirstLine(string value) => value.Split('\n', 2)[0].TrimEnd('\r');
}
