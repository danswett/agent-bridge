using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class LabNightlyVerdict
{
    internal static int Run(Dictionary<string, string> options, TextWriter output)
    {
        if (!Regex.IsMatch(options["ci-run"], @"\A[1-9][0-9]{0,15}\z", RegexOptions.CultureInvariant) ||
            new[] { "x64-digest", "arm64-digest" }.Any(name =>
                !Regex.IsMatch(options[name], @"\Asha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant)))
            throw new ArgumentException("Verdict needs the verified CI run id and both sha256 installer digests.");
        var invalid = new List<string>();
        var failed = new List<string>();
        var roles = new Dictionary<string, string>(StringComparer.Ordinal);
        var digests = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (role, architecture, digestOption) in new[]
        {
            ("win-x64", "x64", "x64-digest"), ("win-arm64", "arm64", "arm64-digest")
        })
        {
            roles[role] = "missing";
            var path = Path.Combine(options["results-dir"], "lab-result-" + role, "result.json");
            if (!File.Exists(path))
            {
                invalid.Add($"{role} has no result.json: its run or VM was lost");
                continue;
            }
            JsonDocument document;
            try { document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { MaxDepth = 32 }); }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                invalid.Add($"{role}'s result.json isn't JSON or cannot be read");
                continue;
            }
            using (document)
            {
                var result = document.RootElement;
                var mismatch = false;
                foreach (var (field, expected) in new[]
                {
                    ("schemaVersion", "1"), ("runId", options["run-id"]), ("cutId", options["cut-id"]),
                    ("role", role), ("architecture", architecture), ("build.sha", options["sha"]),
                    ("source.run.id", options["ci-run"]), ("coverageVersion", "v1"),
                    ("agentMode", "simulated"), ("relay.target", options["relay"])
                })
                {
                    var value = Text(Field(result, field));
                    if (value == expected) continue;
                    invalid.Add($"{role}'s {field} is '{value}', not '{expected}'");
                    mismatch = true;
                }
                if (!Elements(Field(result, "build.digests")).Any(d =>
                    d.ValueKind == JsonValueKind.String && d.GetString() == options[digestOption]))
                {
                    invalid.Add($"{role}'s build.digests don't include the installer the cut verified, {options[digestOption]}");
                    mismatch = true;
                }
                var outcome = Text(Field(result, "outcome"));
                roles[role] = outcome is "pass" or "fail" or "invalid" ? outcome : "unknown";
                if (mismatch) continue;
                var start = Text(Field(result, "relay.digestAtStart"));
                var end = Text(Field(result, "relay.digestAtEnd"));
                if (string.IsNullOrEmpty(start) || start != end)
                    invalid.Add($"{role}'s relay digest changed during the run, or wasn't recorded ({start}, {end})");
                else digests[role] = start;
                var steps = Elements(Field(result, "steps")).ToArray();
                var notPassed = steps.Where(s => Text(Field(s, "outcome")) != "pass")
                    .Select(s => Text(Field(s, "name"))).ToArray();
                switch (roles[role])
                {
                    case "invalid": invalid.Add($"{role}'s run is invalid"); break;
                    case "fail": failed.Add($"{role} failed ({string.Join(", ", notPassed)})"); break;
                    case "pass":
                        var wrongCount = new[] { "launch", "reply", "answer", "stop", "update" }
                            .Where(name => steps.Count(s => Text(Field(s, "name")) == name) != 1).ToArray();
                        var from = Text(Field(result, "updatePair.from.version"));
                        var to = Text(Field(result, "updatePair.to.version"));
                        if (wrongCount.Length > 0)
                            invalid.Add($"{role} claims pass without each mandatory v1 step exactly once ({string.Join(", ", wrongCount)})");
                        else if (notPassed.Length > 0)
                            invalid.Add($"{role} claims pass, but not every step passed ({string.Join(", ", notPassed)})");
                        else if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to) || from == to)
                            invalid.Add($"{role} claims pass without an update between two versions ({from} to {to})");
                        break;
                    default: invalid.Add($"{role}'s outcome is '{outcome}', not pass, fail or invalid"); break;
                }
            }
        }
        if (digests.Count == 2 && digests["win-x64"] != digests["win-arm64"])
            invalid.Add($"the roles ran against different relay digests ({digests["win-x64"]}, {digests["win-arm64"]}), not one");
        var cutOutcome = invalid.Count > 0 ? "invalid" : failed.Count > 0 ? "fail" : "pass";
        output.WriteLine(JsonSerializer.Serialize(new
        {
            schemaVersion = 1, runId = options["run-id"], cutId = options["cut-id"],
            outcome = cutOutcome, roles, reasons = invalid.Concat(failed).ToArray()
        }));
        return cutOutcome == "pass" ? 0 : 1;
    }

    static JsonElement Field(JsonElement value, string path)
    {
        foreach (var name in path.Split('.'))
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out value)) return default;
        return value;
    }

    static string Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number => value.GetRawText(),
        _ => ""
    };

    static IEnumerable<JsonElement> Elements(JsonElement value) => value.ValueKind == JsonValueKind.Array
        ? value.EnumerateArray() : value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? [] : [value];
}
