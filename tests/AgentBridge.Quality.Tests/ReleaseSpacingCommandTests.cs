using System.Globalization;
using System.Text.Json;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class ReleaseSpacingCommandTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), "release-spacing-" + Guid.NewGuid().ToString("N"));
    const string Now = "2026-12-01T15:00:00-08:00";

    public ReleaseSpacingCommandTests() => Directory.CreateDirectory(directory);
    public void Dispose() => Directory.Delete(directory, recursive: true);

    string Snapshot(string json)
    {
        var path = Path.Combine(directory, "releases,offline.json");
        File.WriteAllText(path, json);
        return path;
    }

    static (int Code, string Text) Run(params string[] args)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        var code = Program.Run(["release-spacing", .. args], output);
        return (code, output.ToString());
    }

    [Theory]
    [InlineData(899, 1, "hold")]
    [InlineData(899.999, 1, "hold")]
    [InlineData(900, 0, "clear")]
    [InlineData(901, 0, "clear")]
    public void Fifteen_minutes_is_the_exact_spacing_boundary(double seconds, int expectedCode, string decision)
    {
        var at = DateTimeOffset.Parse(Now, CultureInfo.InvariantCulture).AddSeconds(-seconds).ToString("O");
        var (code, text) = Run("--releases", Snapshot($$"""[{"tag_name":"v1","published_at":"{{at}}"}]"""), "--now", Now);
        Assert.Equal(expectedCode, code);
        using var result = JsonDocument.Parse(text);
        Assert.Equal(decision, result.RootElement.GetProperty("spacingDecision").GetString());
        Assert.Equal("spacing-only", result.RootElement.GetProperty("scope").GetString());
        Assert.Equal(seconds, result.RootElement.GetProperty("newestRelease").GetProperty("ageSeconds").GetDouble(), precision: 3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Publication_time_not_version_kind_or_input_order_selects_the_newest(bool prerelease)
    {
        var releases = new[]
        {
            $$"""{"tag_name":"v1","prerelease":{{prerelease.ToString().ToLowerInvariant()}},"published_at":"2026-12-01T22:59:00Z"}""",
            """{"tag_name":"v999","prerelease":false,"published_at":"2026-12-01T20:00:00Z"}""",
            """{"tag_name":"draft","draft":true,"published_at":"not-a-time"}"""
        };
        foreach (var ordered in new[] { releases, releases.Reverse().ToArray() })
        {
            var (code, text) = Run("--releases", Snapshot("[" + string.Join(",", ordered) + "]"), "--now", Now);
            Assert.Equal(1, code);
            using var result = JsonDocument.Parse(text);
            Assert.Equal("v1", result.RootElement.GetProperty("newestRelease").GetProperty("tag").GetString());
        }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[null,{"draft":true}]""")]
    public void Complete_empty_or_draft_only_lists_explicitly_report_no_published_release(string json)
    {
        var (code, text) = Run("--releases", Snapshot(json), "--now", Now);
        Assert.Equal(0, code);
        using var result = JsonDocument.Parse(text);
        Assert.Equal("no-published-release", result.RootElement.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("newestRelease").ValueKind);
    }

    [Theory]
    [InlineData("not-json-secret-sentinel")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[42]")]
    [InlineData("""[{"tag_name":"secret-sentinel"}]""")]
    [InlineData("""[{"published_at":null}]""")]
    [InlineData("""[{"published_at":123}]""")]
    [InlineData("""[{"published_at":"secret-sentinel"}]""")]
    [InlineData("""[{"published_at":"2026-12-01T23:00:00.001Z"}]""")]
    [InlineData("""[{"draft":"false","published_at":"2026-12-01T20:00:00Z"}]""")]
    [InlineData("""[{"published_at":"2026-12-01T20:00:00Z"},{"published_at":"secret-sentinel"}]""")]
    public void Invalid_or_future_publication_data_fails_visibly_without_echoing_input(string json)
    {
        var (code, text) = Run("--releases", Snapshot(json), "--now", Now);
        Assert.Equal(2, code);
        Assert.Contains("spacing undetermined", text);
        Assert.DoesNotContain("secret-sentinel", text);
        Assert.DoesNotContain("\"spacingDecision\"", text);
    }

    [Theory]
    [InlineData("missing-snapshot")]
    [InlineData("missing-clock")]
    [InlineData("invalid-clock")]
    [InlineData("clock-without-date")]
    [InlineData("unreadable")]
    [InlineData("directory")]
    [InlineData("duplicate")]
    [InlineData("missing-value")]
    [InlineData("unknown")]
    public void Required_inputs_and_standalone_options_fail_closed(string scenario)
    {
        var path = Snapshot("[]");
        string[] args = scenario switch
        {
            "missing-snapshot" => ["--now", Now],
            "missing-clock" => ["--releases", path],
            "invalid-clock" => ["--releases", path, "--now", "secret-sentinel"],
            "clock-without-date" => ["--releases", path, "--now", "15:00:00"],
            "unreadable" => ["--releases", Path.Combine(directory, "missing-secret-sentinel"), "--now", Now],
            "directory" => ["--releases", directory, "--now", Now],
            "duplicate" => ["--releases", path, "--now", Now, "--now", Now],
            "missing-value" => ["--releases", "--now", Now],
            _ => ["--releases", path, "--now", Now, "--secret-sentinel"]
        };
        var (code, text) = Run(args);
        Assert.Equal(2, code);
        Assert.Contains("spacing undetermined", text);
        Assert.DoesNotContain("secret-sentinel", text);
    }

    [Fact]
    public void Help_is_reachable_without_a_catalog()
    {
        var (code, text) = Run("--help");
        Assert.Equal(0, code);
        Assert.Contains("never grants publish permission", text);
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["--help"], output));
        Assert.Contains("release-spacing --releases FILE --now TIMESTAMP", output.ToString());
    }
}
