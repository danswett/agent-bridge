using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public sealed class AppSelfTestTraceSummaryCommandTests
{
    static JsonObject Frame(int ms) => new()
    {
        ["ms"] = ms,
        ["surfaceValid"] = true,
        ["invalidSurface"] = false,
        ["phase"] = "tail",
        ["kind"] = "render",
        ["viewport"] = 700,
        ["width"] = 900,
        ["extent"] = 63000,
        ["extentFloor"] = 60000,
        ["growthFloor"] = 61000,
        ["offset"] = 100,
        ["rows"] = 364,
        ["storedRows"] = 364,
        ["requiredRows"] = 364,
        ["drawnHistory"] = 9,
        ["visibleHistory"] = 2,
        ["visibleResponse"] = 0,
        ["arrived"] = false
    };

    static JsonNode Run(string? json, params string[] options)
    {
        var path = Path.Combine(Path.GetTempPath(), $"trace-summary-{Guid.NewGuid():N}.json");
        try
        {
            if (json is not null) File.WriteAllText(path, json);
            using var output = new StringWriter();
            Assert.Equal(0, Program.Run(["app-self-test-trace-summary", "--path", path, .. options], output));
            return JsonNode.Parse(output.ToString())!;
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(null, "missing")]
    [InlineData("{secret", "malformed-json")]
    [InlineData("[]", "no-surface-frames")]
    [InlineData("[{\"kind\":\"request\"},null,7]", "no-surface-frames")]
    [InlineData("null", "invalid-trace")]
    [InlineData("42", "invalid-trace")]
    [InlineData("{\"surfaceValid\":null}", "invalid-frame")]
    [InlineData("{\"surfaceValid\":true,\"viewport\":\"secret\"}", "invalid-frame")]
    [InlineData("{\"surfaceValid\":true,\"viewport\":1e999}", "invalid-frame")]
    [InlineData("""{"surfaceValid":true,"phase":"\ud800"}""", "invalid-frame")]
    [InlineData("""{"surfaceValid":true,"surfaceVali\uD800":0}""", "malformed-json")]
    [InlineData("""{"surfaceValid":true,"surfaceVali\uDC00":0}""", "malformed-json")]
    [InlineData("""{"surfaceValid":true,"viewpor\uD800":0}""", "malformed-json")]
    [InlineData("""{"surfaceValid":true,"invalidSurface":"true"}""", "invalid-frame")]
    [InlineData("""{"surfaceValid":true,"arrived":0}""", "invalid-frame")]
    [InlineData("""{"surfaceValid":true,"phase":5}""", "invalid-frame")]
    public void Optional_missing_or_malformed_data_never_becomes_a_healthy_summary(string? json, string reason)
    {
        var result = Run(json);
        Assert.Null(result["summary"]);
        Assert.Equal(reason, (string?)result["reason"]);
        Assert.DoesNotContain("secret", result.ToJsonString());
    }

    [Fact]
    public void An_unreadable_directory_is_an_explicit_optional_diagnostic()
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["app-self-test-trace-summary", "--path", Path.GetTempPath()], output));
        var result = JsonNode.Parse(output.ToString())!;
        Assert.Null(result["summary"]);
        Assert.Equal("unreadable", (string?)result["reason"]);
    }

    [Fact]
    public void A_single_frame_and_short_arrays_keep_independent_overlapping_windows()
    {
        var frame = Frame(16);
        var single = Run(frame.ToJsonString())["summary"]!;
        var array = Run(new JsonArray(new JsonObject { ["kind"] = "request" }, frame).ToJsonString())["summary"]!;
        Assert.True(JsonNode.DeepEquals(single, array));
        Assert.Equal(1, (int)single["frames"]!);
        Assert.Null(single["firstInvalid"]);
        Assert.Empty(single["why"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(single["head"]![0], single["tail"]![0]));
        Assert.Equal(60000, (int)single["head"]![0]!["floor"]!);
        Assert.Null(single["head"]![0]!["storedRows"]);
    }

    [Fact]
    public void Filtering_latching_and_windows_are_bounded_without_deduplicating_frames()
    {
        var frames = Enumerable.Range(1, 80).Select(Frame).ToArray();
        frames[49]["invalidSurface"] = true;
        frames[49]["drawnHistory"] = 0;
        frames[50]["invalidSurface"] = true;
        frames[50]["drawnHistory"] = -1;
        frames[79]["surfaceValid"] = false;
        frames[0]["phase"] = new string('x', 10000);
        var summary = Run(new JsonArray(frames.Select(f => (JsonNode?)f).ToArray()).ToJsonString())["summary"]!;
        Assert.Equal(80, (int)summary["frames"]!);
        Assert.Equal(50, (int)summary["firstInvalid"]!["ms"]!);
        Assert.Equal("drawn history 0 (no history row drawn)", (string?)Assert.Single(summary["why"]!.AsArray()));
        Assert.Equal(12, summary["head"]!.AsArray().Count);
        Assert.Equal(6, summary["tail"]!.AsArray().Count);
        Assert.Equal(75, (int)summary["tail"]![0]!["ms"]!);
        Assert.Equal(80, (int)summary["tail"]![5]!["ms"]!);
        Assert.False((bool)summary["tail"]![5]!["valid"]!);
        Assert.Equal(160, ((string)summary["head"]![0]!["phase"]!).Length);
        Assert.True(summary.ToJsonString().Length < 10000);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 2)]
    [InlineData(5, 6)]
    public void Custom_windows_keep_the_first_and_last_frames_independently(int head, int tail)
    {
        var frames = Enumerable.Range(1, 4).Select(Frame).ToArray();
        var summary = Run(new JsonArray(frames.Select(f => (JsonNode?)f).ToArray()).ToJsonString(),
            "--head", head.ToString(), "--tail", tail.ToString())["summary"]!;
        Assert.Equal(Enumerable.Range(1, Math.Min(head, 4)),
            summary["head"]!.AsArray().Select(f => (int)f!["ms"]!));
        Assert.Equal(Enumerable.Range(5 - Math.Min(tail, 4), Math.Min(tail, 4)),
            summary["tail"]!.AsArray().Select(f => (int)f!["ms"]!));
    }

    [Theory]
    [InlineData("""{"viewport":0,"width":0,"extent":0,"extentFloor":1,"growthFloor":0,"offset":-1,"drawnHistory":0,"visibleHistory":0,"visibleResponse":0}""",
        "viewport height 0 is not positive|viewport width 0 is not positive|extent 0 is not over twice the viewport 0|extent 0 is below its floor 1|extent 0 is not above the growth floor 0|offset -1 is negative|drawn history 0 (no history row drawn)|nothing in view (history 0, response 0)")]
    [InlineData("""{"offset":12,"extent":10,"requiredRows":3}""", "offset 12 is past the extent 10|rows  / stored  are not the 3 required")]
    [InlineData("""{"requiredRows":3,"rows":3,"storedRows":2}""", "rows 3 / stored 2 are not the 3 required")]
    [InlineData("""{"requiredRows":3,"storedRows":3}""", "rows  / stored 3 are not the 3 required")]
    [InlineData("""{"requiredRows":3,"rows":3,"storedRows":null}""", "rows 3 / stored  are not the 3 required")]
    [InlineData("""{"requiredRows":3,"rows":3,"storedRows":3,"visibleHistory":1,"visibleResponse":-1}""", "nothing in view (history 1, response -1)")]
    [InlineData("""{"offset":11.5,"extent":10,"visibleHistory":0}""", "no single term named: the frame read as valid when the latch was set")]
    [InlineData("""{"requiredRows":null,"drawnHistory":null}""", "no single term named: the frame read as valid when the latch was set")]
    public void Only_known_failing_terms_are_named_but_required_rows_blames_absent_counts(string fields, string expected)
    {
        var frame = JsonNode.Parse(fields)!.AsObject();
        frame["surfaceValid"] = false;
        frame["invalidSurface"] = true;
        var why = Run(frame.ToJsonString())["summary"]!["why"]!.AsArray();
        Assert.Equal(expected.Split('|'), why.Select(n => (string)n!));
    }

    [Theory]
    [InlineData()]
    [InlineData("--path")]
    [InlineData("--path", "a", "--path", "b")]
    [InlineData("--repo", "secret")]
    [InlineData("--path", "--help")]
    [InlineData("--path", "a", "--head", "-1")]
    [InlineData("--path", "a", "--tail", "2147483648")]
    [InlineData("--path", "a", "--head", "1", "--head", "2")]
    [InlineData("--path", "a", "--tail")]
    [InlineData("--head", "1")]
    public void The_dedicated_parser_refuses_bad_arguments_without_echoing_input(params string[] args)
    {
        var error = Assert.Throws<ArgumentException>(() =>
            Program.Run(["app-self-test-trace-summary", .. args], TextWriter.Null));
        Assert.DoesNotContain("secret", error.Message);
    }

    [Fact]
    public void Help_routes_without_a_catalog()
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["app-self-test-trace-summary", "--help"], output));
        Assert.Contains("--path", output.ToString());
        output.GetStringBuilder().Clear();
        Assert.Equal(0, Program.Run(["--help"], output));
        Assert.Contains("app-self-test-trace-summary", output.ToString());
    }
}
