using System.Text.Json;
using AgentBridge.App.Core;

namespace AgentBridge.Quality;

static class AppSelfTestJoinCommand
{
    internal const string Usage = """
          app-self-test-join --results FILE [--results FILE ...] --count N
              Offline join of explicit published-app self-test JSON results; N is 1..3.
              Paths are literal (including commas). No app, catalog, or network is used.
              --stage-out FILE instead validates ONE shard against the app's stage plan,
              then creates a join input containing only stage IDs and anonymous check counts.
        """;
    const string Prefix = "::error::self-test shards: ";
    static readonly StringComparer StageComparer = StringComparer.OrdinalIgnoreCase;

    [QualityCommand("app-self-test-join", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            output.WriteLine(Usage);
            return 0;
        }
        var paths = new List<string>();
        var count = 0;
        string? stageOut = null;
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name is not ("--count" or "--results" or "--stage-out") || i + 1 == args.Count ||
                string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                return BadArguments(output);
            var value = args[++i];
            if (name == "--results") paths.Add(value);
            else if (name == "--stage-out")
            {
                if (stageOut is not null) return BadArguments(output);
                stageOut = value;
            }
            else if (count != 0 || value.Length != 1 || value[0] is < '1' or > '3') return BadArguments(output);
            else count = value[0] - '0';
        }
        if (count == 0 || paths.Count == 0 || stageOut is not null && paths.Count != 1) return BadArguments(output);

        var problems = new List<string>();
        var shards = new HashSet<int>();
        var stages = new HashSet<string>(StageComparer);
        string[]? all = null;
        long passed = 0;
        for (var file = 0; file < paths.Count; file++)
        {
            var source = $"result {file + 1}";
            try
            {
                var bytes = File.ReadAllBytes(paths[file]);
                var offset = bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? System.Text.Encoding.UTF8.Preamble.Length : 0;
                using var document = JsonDocument.Parse(new System.Text.UTF8Encoding(false, true).GetString(bytes.AsSpan(offset)));
                var result = document.RootElement;
                var propertyNames = new HashSet<string>(StringComparer.Ordinal);
                if (result.ValueKind != JsonValueKind.Object ||
                    result.EnumerateObject().Any(property => !propertyNames.Add(property.Name)) ||
                    !result.TryGetProperty("shard", out var shard) || shard.ValueKind != JsonValueKind.String)
                    throw new FormatException();
                var label = shard.GetString()!;
                if (label.Length != 3 || label[1] != '/' || label[0] is < '1' or > '3' || label[2] is < '1' or > '3')
                    throw new FormatException();
                var index = label[0] - '0';
                var of = label[2] - '0';
                if (of != count) { problems.Add($"shard {label} is of {of}, not {count}"); continue; }
                if (index > count) { problems.Add($"shard {label} is outside the expected 1..{count}"); continue; }
                if (!shards.Add(index)) { problems.Add($"shard {label} is there twice"); continue; }
                var mine = Strings(result, "stages");
                var theirAll = Strings(result, "stagesAll");
                var checks = Strings(result, "passed");
                var failures = Strings(result, "failed");
                if (stageOut is not null && (!theirAll.SequenceEqual(SelfTestStages.All, StringComparer.Ordinal) ||
                    !mine.SequenceEqual(SelfTestStages.All.Where(new SelfTestShard(index, count).Runs), StringComparer.Ordinal) ||
                    checks.Length == 0))
                    throw new FormatException();
                if (theirAll.Distinct(StageComparer).Count() != theirAll.Length) throw new FormatException();
                var unfinished = result.TryGetProperty("unfinished", out var pending) && pending.ValueKind != JsonValueKind.Null
                    ? pending.ValueKind == JsonValueKind.String ? pending.GetString() : throw new FormatException()
                    : null;
                if (theirAll.Length == 0) { problems.Add($"shard {label} lists no stagesAll: it proves nothing"); continue; }
                if (mine.Length == 0) { problems.Add($"shard {label} ran no stage"); continue; }
                if (all is null) all = theirAll;
                else if (!all.SequenceEqual(theirAll, StageComparer)) problems.Add($"shard {label} lists other stages than the rest");
                foreach (var stage in mine)
                    if (!stages.Add(stage)) problems.Add($"a stage ran more than once (shard {label})");
                if (failures.Length != 0) problems.Add($"shard {label}: failed check(s)");
                if (!string.IsNullOrEmpty(unfinished)) problems.Add($"shard {label} did not finish");
                passed += checks.Length;
            }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
            {
                problems.Add($"{source} has invalid JSON or shard/stage metadata");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                problems.Add($"{source} cannot be read");
            }
        }
        if (stageOut is null)
        {
            for (var index = 1; index <= count; index++)
                if (!shards.Contains(index)) problems.Add($"shard {index}/{count} is missing");
            if (all is not null)
            {
                foreach (var stage in all)
                    if (!stages.Contains(stage)) problems.Add("an expected stage ran in no shard");
                foreach (var stage in stages)
                    if (!all.Contains(stage, StageComparer)) problems.Add("a stage is not in stagesAll");
            }
        }
        foreach (var problem in problems) output.WriteLine(Prefix + problem);
        if (problems.Count != 0) return 1;
        if (stageOut is not null)
        {
            try
            {
                using var file = new FileStream(stageOut, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                JsonSerializer.Serialize(file, new { shard = $"{shards.Single()}/{count}", stages = all!.Where(stages.Contains),
                    stagesAll = all, passed = Enumerable.Repeat("check", checked((int)passed)), failed = Array.Empty<string>(), unfinished = (string?)null });
                output.WriteLine("self-test shards: validated join input staged; original fields are not published");
                return 0;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                output.WriteLine(Prefix + "join input cannot be created");
                return 1;
            }
        }
        output.WriteLine($"self-test shards: {count} of {count} joined, {stages.Count} stages, {passed} checks passed");
        return 0;
    }

    static string[] Strings(JsonElement result, string name)
    {
        if (!result.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            throw new FormatException();
        return value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString())
            ? item.GetString()! : throw new FormatException()).ToArray();
    }

    static int BadArguments(TextWriter output)
    {
        output.WriteLine(Prefix + "expected --results FILE (repeatable) and one --count in 1..3.");
        return 2;
    }
}
