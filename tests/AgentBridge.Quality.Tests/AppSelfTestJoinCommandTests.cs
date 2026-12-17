using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public sealed class AppSelfTestJoinCommandTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), "self-test-join-" + Guid.NewGuid().ToString("N"));
    int sequence;

    public AppSelfTestJoinCommandTests() => Directory.CreateDirectory(directory);

    string Write(string text)
    {
        var path = Path.Combine(directory, $"result,{++sequence}.json");
        File.WriteAllText(path, text);
        return path;
    }

    static JsonObject Result(string shard = "1/1", string[]? stages = null, string[]? all = null) => new()
    {
        ["shard"] = shard,
        ["stages"] = new JsonArray((stages ?? ["layout"]).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
        ["stagesAll"] = new JsonArray((all ?? ["layout"]).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
        ["passed"] = new JsonArray("check one", "check two"),
        ["failed"] = new JsonArray(),
        ["unfinished"] = null,
        ["stageChecks"] = PerStage(stages ?? ["layout"], 2),
        ["stageMs"] = PerStage(stages ?? ["layout"], 60000),
    };

    static JsonObject PerStage(string[] stages, long value) => new(stages.Select(s => KeyValuePair.Create(s, (JsonNode?)JsonValue.Create(value))));

    static (int Code, string Text) Run(int count, params string[] paths)
    {
        using var output = new StringWriter();
        var args = new[] { "app-self-test-join", "--count", count.ToString(System.Globalization.CultureInfo.InvariantCulture) }
            .Concat(paths.SelectMany(p => new[] { "--results", p })).ToArray();
        return (Program.Run(args, output), output.ToString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Complete_shards_route_without_catalog_and_preserve_success_counts(int count)
    {
        var all = Enumerable.Range(1, count).Select(i => $"stage{i}").ToArray();
        var paths = Enumerable.Range(1, count).Select(i => Write(Result($"{i}/{count}", [all[i - 1]], all).ToJsonString())).ToArray();
        var (code, text) = Run(count, paths);
        Assert.Equal(0, code);
        Assert.Equal($"self-test shards: {count} of {count} joined, {count} stages, {2 * count} checks passed{Environment.NewLine}", text);
    }

    [Theory]
    [InlineData("missing", "is missing")]
    [InlineData("duplicate", "twice")]
    [InlineData("count", "not 2")]
    [InlineData("extra", "outside")]
    public void Incomplete_or_inconsistent_shard_sets_are_refused(string fault, string diagnostic)
    {
        string[] all = ["layout", "launch"];
        var first = Write(Result("1/2", ["layout"], all).ToJsonString());
        var second = Write(Result("2/2", ["launch"], all).ToJsonString());
        var paths = fault switch
        {
            "missing" => new[] { first },
            "duplicate" => [first, second, second],
            "count" => [first, Write(Result("2/3", ["launch"], all).ToJsonString())],
            _ => [first, second, Write(Result("3/2", ["extra"], all).ToJsonString())]
        };
        var (code, text) = Run(2, paths);
        Assert.Equal(1, code);
        Assert.Contains(diagnostic, text);
        Assert.DoesNotContain("checks passed", text);
    }

    [Theory]
    [InlineData("empty-all", "no stagesAll")]
    [InlineData("empty-stages", "ran no stage")]
    [InlineData("missing", "ran in no shard")]
    [InlineData("duplicate", "ran more than once")]
    [InlineData("unexpected", "not in stagesAll")]
    [InlineData("failed", "failed check")]
    [InlineData("unfinished", "did not finish")]
    [InlineData("duplicate-all", "invalid")]
    public void Invalid_stage_coverage_or_check_results_never_join(string fault, string diagnostic)
    {
        var result = Result();
        switch (fault)
        {
            case "empty-all": result["stagesAll"] = new JsonArray(); break;
            case "empty-stages": result["stages"] = new JsonArray(); break;
            case "missing": result["stagesAll"] = new JsonArray("layout", "launch"); break;
            case "duplicate": result["stages"] = new JsonArray("layout", "LAYOUT"); break;
            case "unexpected": result["stages"] = new JsonArray("launch"); break;
            case "failed": result["failed"] = new JsonArray("secret failure"); break;
            case "unfinished": result["unfinished"] = "secret stage"; break;
            case "duplicate-all": result["stagesAll"] = new JsonArray("layout", "layout"); break;
        }
        var (code, text) = Run(1, Write(result.ToJsonString()));
        Assert.Equal(1, code);
        Assert.Contains(diagnostic, text);
        Assert.DoesNotContain("secret", text);
    }

    [Fact]
    public void Shards_require_identical_ordered_stage_lists_and_no_cross_shard_duplicates()
    {
        var first = Write(Result("1/2", ["layout"], ["layout", "launch"]).ToJsonString());
        var second = Write(Result("2/2", ["layout"], ["launch", "layout"]).ToJsonString());
        var (code, text) = Run(2, first, second);
        Assert.Equal(1, code);
        Assert.Contains("other stages", text);
        Assert.Contains("ran more than once", text);
        Assert.Contains("ran in no shard", text);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{secret")]
    [InlineData("{\"shard\":2}")]
    [InlineData("{\"shard\":\"4/3\"}")]
    [InlineData("{\"shard\":\"1/1\\n\"}")]
    [InlineData("{\"shard\":\"1/3\",\"stages\":[null]}")]
    public void Malformed_files_aggregate_with_missing_files_without_echoing_input(string json)
    {
        var (code, text) = Run(3, Write(json), Path.Combine(directory, "secret-missing.json"));
        Assert.Equal(1, code);
        Assert.Contains("result 1", text);
        Assert.Contains("result 2", text);
        Assert.Contains("shard 3/3 is missing", text);
        Assert.All(text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries),
            line => Assert.StartsWith("::error::self-test shards: ", line));
        Assert.DoesNotContain("secret", text);
    }

    [Fact]
    public void Unreadable_files_are_explicit_failures()
    {
        var path = Write(Result().ToJsonString());
        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var (code, text) = Run(1, path, directory);
        Assert.Equal(1, code);
        Assert.Contains("result 1 cannot be read", text);
        Assert.Contains("result 2 cannot be read", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Invalid_utf8_is_not_replaced_with_a_passing_stage_name(bool bom)
    {
        var path = Write(Result().ToJsonString());
        var bytes = File.ReadAllBytes(path);
        for (var i = 0; i < bytes.Length; i++)
            if (bytes[i] == (byte)'l' && i + 1 < bytes.Length && bytes[i + 1] == (byte)'a') bytes[i] = 0xff;
        File.WriteAllBytes(path, bom ? [.. System.Text.Encoding.UTF8.Preamble, .. bytes] : bytes);
        var (code, text) = Run(1, path);
        Assert.Equal(1, code);
        Assert.Contains("result 1 cannot be read", text);
    }

    [Fact]
    public void Valid_utf8_with_a_bom_preserves_success_counts()
    {
        var path = Write(Result().ToJsonString());
        File.WriteAllBytes(path, [.. System.Text.Encoding.UTF8.Preamble, .. File.ReadAllBytes(path)]);
        var (code, text) = Run(1, path);
        Assert.Equal(0, code);
        Assert.Equal($"self-test shards: 1 of 1 joined, 1 stages, 2 checks passed{Environment.NewLine}", text);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Non_utf8_boms_cannot_select_another_decoder(bool bigEndian, bool utf32)
    {
        System.Text.Encoding encoding = utf32
            ? new System.Text.UTF32Encoding(bigEndian, true, true)
            : new System.Text.UnicodeEncoding(bigEndian, true, true);
        var path = Write(Result().ToJsonString());
        File.WriteAllBytes(path, [.. encoding.Preamble, .. encoding.GetBytes(Result().ToJsonString())]);
        var (code, text) = Run(1, path);
        Assert.Equal(1, code);
        Assert.Contains("result 1 cannot be read", text);
    }

    [Theory]
    [InlineData("stages", "null")]
    [InlineData("stages", "[null]")]
    [InlineData("stages", "[\"\\ud800\"]")]
    [InlineData("stagesAll", "[\"\"]")]
    [InlineData("passed", "\"secret\"")]
    [InlineData("failed", "null")]
    [InlineData("unfinished", "{}")]
    public void Malformed_result_fields_are_not_treated_as_empty_success(string field, string json)
    {
        var result = Result();
        result[field] = "placeholder";
        var (code, text) = Run(1, Write(result.ToJsonString().Replace("\"placeholder\"", json, StringComparison.Ordinal)));
        Assert.Equal(1, code);
        Assert.Contains("invalid JSON or shard/stage metadata", text);
        Assert.DoesNotContain("secret", text);
    }

    [Theory]
    [InlineData("failed", "[\"private-failure\"]")]
    [InlineData("unfinished", "\"private-stage\"")]
    [InlineData("shard", "\"2/1\"")]
    [InlineData("stages", "[\"private-stage\"]")]
    [InlineData("stagesAll", "[\"private-stage\"]")]
    [InlineData("passed", "null")]
    [InlineData("fa\\u0069led", "[\"private-failure\"]")]
    public void Duplicate_metadata_cannot_hide_a_failure_behind_a_later_green_value(string field, string earlier)
    {
        var json = "{\"" + field + "\":" + earlier + "," + Result().ToJsonString()[1..];
        var (code, text) = Run(1, Write(json));
        Assert.Equal(1, code);
        Assert.Contains("result 1 has invalid JSON or shard/stage metadata", text);
        Assert.DoesNotContain("checks passed", text);
        Assert.DoesNotContain("private", text);
    }

    [Fact]
    public void Ambiguous_results_do_not_prevent_other_shard_failures_from_being_reported()
    {
        var ambiguous = "{\"failed\":[],\"failed\":[],\"shard\":\"1/2\","
            + "\"stages\":[\"layout\"],\"stagesAll\":[\"layout\",\"launch\"],\"passed\":[]}";
        var failed = Result("2/2", ["launch"], ["layout", "launch"]);
        failed["failed"] = new JsonArray("private-failure");
        var (code, text) = Run(2, Write(ambiguous), Write(failed.ToJsonString()));
        Assert.Equal(1, code);
        Assert.Contains("result 1 has invalid JSON or shard/stage metadata", text);
        Assert.Contains("shard 2/2: failed check(s)", text);
        Assert.DoesNotContain("private", text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("--count")]
    [InlineData("--count 0 --results secret")]
    [InlineData("--count 4 --results secret")]
    [InlineData("--count 1,2 --results secret")]
    [InlineData("--count 1 --count 2 --results secret")]
    [InlineData("--count 1 --results")]
    [InlineData("--count 1 --repo secret")]
    public void Dedicated_parser_refuses_invalid_arguments_without_global_option_merging(string arguments)
    {
        using var output = new StringWriter();
        var args = new[] { "app-self-test-join" }.Concat(arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        Assert.Equal(2, Program.Run(args, output));
        Assert.StartsWith("::error::self-test shards: ", output.ToString());
        Assert.DoesNotContain("secret", output.ToString());
    }

    [Fact]
    public void Standalone_help_documents_explicit_repeated_paths()
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["app-self-test-join", "--help"], output));
        Assert.Contains("--results FILE [--results FILE ...] --count N", output.ToString());
    }

    static readonly string[] AllStages = ["layout", "launch", "approve", "themes", "signin", "progress", "contrast", "resize"];

    (int Code, string Text) Stage(string source, string destination)
    {
        using var output = new StringWriter();
        var code = Program.Run(["app-self-test-join", "--count", "3", "--results", source, "--stage-out", destination], output);
        return (code, output.ToString());
    }

    [Fact]
    public void Staged_shards_join_without_publishing_check_names_or_other_private_fields()
    {
        string[][] stages = [["layout", "launch", "approve"], ["themes", "signin", "progress"], ["contrast", "resize"]];
        var paths = Enumerable.Range(1, 3).Select(index =>
        {
            var result = Result($"{index}/3", stages[index - 1], AllStages);
            result["passed"] = new JsonArray("private check one", "private check two");
            result["private"] = "private path";
            var destination = Path.Combine(directory, $"shard-{index}.json");
            Assert.Equal(0, Stage(Write(result.ToJsonString()), destination).Code);
            Assert.DoesNotContain("private", File.ReadAllText(destination));
            return destination;
        }).ToArray();
        var (code, text) = Run(3, paths);
        Assert.Equal(0, code);
        Assert.Contains("8 stages, 6 checks passed", text);
        Assert.Equal(1, Run(3, paths[..2]).Code);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("unfinished")]
    [InlineData("stages")]
    [InlineData("stagesAll")]
    [InlineData("passed")]
    [InlineData("duplicate")]
    [InlineData("stageChecks")]
    [InlineData("stageMs")]
    public void Staging_refuses_failed_incomplete_or_forged_stage_coverage(string fault)
    {
        var result = Result("1/3", ["layout", "launch", "approve"], AllStages);
        switch (fault)
        {
            case "failed": result["failed"] = new JsonArray("private failure"); break;
            case "unfinished": result["unfinished"] = "private stage"; break;
            case "stages": result["stages"] = new JsonArray("layout"); break;
            case "stagesAll": result["stagesAll"] = new JsonArray("layout"); break;
            case "passed": result["passed"] = new JsonArray(); break;
            case "stageChecks": result.Remove("stageChecks"); break;
            case "stageMs": result["stageMs"] = PerStage(["layout", "launch"], 1); break;
        }
        var json = result.ToJsonString();
        if (fault == "duplicate") json = "{\"failed\":[\"private failure\"]," + json[1..];
        var destination = Path.Combine(directory, "refused.json");
        var (code, text) = Stage(Write(json), destination);
        Assert.Equal(1, code);
        Assert.False(File.Exists(destination));
        Assert.DoesNotContain("private", text);
    }

    [Fact]
    public void Staging_never_overwrites_an_existing_result()
    {
        var destination = Write("existing");
        var (code, _) = Stage(Write(Result("1/3", ["layout", "launch", "approve"], AllStages).ToJsonString()), destination);
        Assert.Equal(1, code);
        Assert.Equal("existing", File.ReadAllText(destination));
    }

    [Fact]
    public void The_whole_baseline_is_staged_with_the_same_privacy_and_complete_stage_contract()
    {
        var destination = Path.Combine(directory, "whole.json");
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["app-self-test-join", "--count", "1",
            "--results", Write(Result("1/1", AllStages, AllStages).ToJsonString()), "--stage-out", destination], output));
        Assert.Equal(0, Run(1, destination).Code);
    }

    // #6369's promotion bar: each stage makes as many checks in its shard as in the whole run, so a shard that misses
    // state an earlier stage leaves behind shows here even when every check it made passed.
    [Fact]
    public void The_shards_are_held_stage_by_stage_to_the_whole_runs_check_counts()
    {
        string[][] plan = [["layout", "launch", "approve"], ["themes", "signin", "progress"], ["contrast", "resize"]];
        string Staged(JsonObject result, string name)
        {
            var destination = Path.Combine(directory, name);
            using var output = new StringWriter();
            Assert.Equal(0, Program.Run(["app-self-test-join", "--count", result["shard"]!.ToString()[2..], "--results", Write(result.ToJsonString()), "--stage-out", destination], output));
            return destination;
        }
        var whole = Staged(Result("1/1", AllStages, AllStages), "whole.json");
        string[] Shards(long contrastChecks, string tag) => [.. Enumerable.Range(1, 3).Select(index =>
        {
            var result = Result($"{index}/3", plan[index - 1], AllStages);
            if (index == 3) result["stageChecks"]!["contrast"] = contrastChecks;
            return Staged(result, $"{tag}-{index}.json");
        })];
        (int Code, string Text) Join(string[] shards)
        {
            using var output = new StringWriter();
            var args = new List<string> { "app-self-test-join", "--count", "3", "--whole", whole };
            foreach (var shard in shards) args.AddRange(["--results", shard]);
            return (Program.Run([.. args], output), output.ToString());
        }
        var (code, text) = Join(Shards(2, "same"));
        Assert.Equal(0, code);
        Assert.Contains("every stage made as many checks as in the whole run", text);
        Assert.Contains("contrast 60/60", text);
        Assert.Contains("slowest shard's stages 180 s, the whole run's 480 s", text);
        (code, text) = Join(Shards(1, "fewer"));
        Assert.Equal(1, code);
        Assert.Contains("stage contrast: 1 check(s) in its shard, 2 in the whole run", text);
        Assert.Equal(2, Program.Run(["app-self-test-join", "--count", "1", "--results", whole, "--stage-out", Path.Combine(directory, "x.json"), "--whole", whole], TextWriter.Null));
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
