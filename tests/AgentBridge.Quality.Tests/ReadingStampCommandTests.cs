using System.Text;
using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class ReadingStampCommandTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "reading-stamp-" + Guid.NewGuid().ToString("N"));
    const string Now = "2026-11-20T12:00:00Z";
    const string Since = "2026-11-20T10:00:00Z";

    public ReadingStampCommandTests() => Directory.CreateDirectory(root);

    (int Exit, string Text) Run(string json, string id = "opaque-ID", string clock = Now, string limit = "5", bool bom = false)
    {
        var path = Path.Combine(root, "reading, fixture.json");
        File.WriteAllText(path, json, new UTF8Encoding(bom));
        using var output = new StringWriter();
        var exit = Program.Run(["reading-stamp", "--clock", clock, "--path", path,
            "--limit-minutes", limit, "--id", id], output);
        return (exit, output.ToString());
    }

    static string Reading(string readAt = Now, string since = Since) =>
        JsonSerializer.Serialize(new { host = "opaque-ID", readAt, since });

    [Fact]
    public void A_valid_UTF8_archive_with_a_BOM_succeeds()
    {
        var result = Run(Reading(), bom: true);
        Assert.Equal(0, result.Exit);
        using var parsed = JsonDocument.Parse(result.Text);
        Assert.True(parsed.RootElement.GetProperty("hostMatches").GetBoolean());
        Assert.Equal("ok", parsed.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("\"opaque-ID\"", true)]
    [InlineData("\"opaque-id\"", false)]
    [InlineData("\"opaque-ID \"", false)]
    [InlineData("null", false)]
    [InlineData("42", false)]
    [InlineData("[]", false)]
    [InlineData("true", false)]
    [InlineData(null, false)]
    public void Host_equality_is_exact_and_incomplete_hosts_never_succeed(string? host, bool matches)
    {
        var json = "{" + (host is null ? "" : "\"host\":" + host + ",") +
            $"\"readAt\":\"{Now}\",\"since\":\"{Since}\"" + "}";
        var result = Run(json);
        Assert.Equal(matches ? 0 : 1, result.Exit);
        using var parsed = JsonDocument.Parse(result.Text);
        Assert.Equal(matches, parsed.RootElement.GetProperty("hostMatches").GetBoolean());
        Assert.Equal("ok", parsed.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("{}", "missing-readAt")]
    [InlineData("{\"readAt\":null}", "bad-readAt")]
    [InlineData("{\"readAt\":42}", "bad-readAt")]
    [InlineData("{\"readAt\":\"2026-02-30T12:00:00Z\"}", "bad-readAt")]
    [InlineData("{\"readAt\":\"2026-11-20T12:00:00.0Z\"}", "bad-readAt")]
    [InlineData("{\"readAt\":\"2026-11-20T12:00:00+00:00\"}", "bad-readAt")]
    [InlineData("{\"readAt\":\"2026-11-20T12:00:00z\"}", "bad-readAt")]
    [InlineData("{\"readAt\":\"2026-11-20T12:00:00Z\\n\"}", "bad-readAt")]
    public void Missing_or_bad_readAt_is_classified_before_since_is_parsed(string json, string code)
    {
        var result = Run(json);
        Assert.Equal(1, result.Exit);
        using var parsed = JsonDocument.Parse(result.Text);
        Assert.Equal(code, parsed.RootElement.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, parsed.RootElement.GetProperty("readAt").ValueKind);
    }

    [Fact]
    public void A_valid_since_after_readAt_is_bad_readAt_but_malformed_since_is_an_error()
    {
        var result = Run(Reading(since: "2026-11-20T12:00:01Z"));
        Assert.Equal(1, result.Exit);
        Assert.Contains("is before since", result.Text);
        foreach (var json in new[] { Reading(since: "fixture-secret"), $"{{\"readAt\":\"{Now}\"}}",
            $"{{\"readAt\":\"{Now}\",\"since\":null}}", $"{{\"readAt\":\"{Now}\",\"since\":12}}" })
        {
            var error = Run(json);
            Assert.Equal(2, error.Exit);
            Assert.StartsWith("reading-stamp: error:", error.Text);
            Assert.DoesNotContain("fixture-secret", error.Text);
        }
    }

    [Theory]
    [InlineData("2026-11-20T11:55:00Z", "5", Now, "ok")]
    [InlineData("2026-11-20T12:05:00Z", "5", Now, "ok")]
    [InlineData("2026-11-20T11:54:59Z", "5", Now, "stale-reading")]
    [InlineData("2026-11-20T12:05:01Z", "5", Now, "future-readAt")]
    [InlineData(Now, "0", Now, "ok")]
    [InlineData("2026-11-20T11:59:59Z", "0", Now, "stale-reading")]
    [InlineData("2026-11-20T12:00:01Z", "0", Now, "future-readAt")]
    [InlineData("2026-11-20T11:00:00Z", "60", Now, "ok")]
    [InlineData("2026-11-20T13:00:00Z", "60", Now, "ok")]
    [InlineData("2026-11-20T10:59:59Z", "60", Now, "stale-reading")]
    [InlineData("2026-11-20T13:00:01Z", "60", Now, "future-readAt")]
    [InlineData("2026-11-20T11:55:00Z", "5", "2026-11-20T12:00:00.001Z", "stale-reading")]
    [InlineData("2026-11-20T12:05:00Z", "5", "2026-11-20T11:59:59.999Z", "future-readAt")]
    [InlineData(Now, "0", "2026-11-20T04:00:00-08:00", "ok")]
    public void Bounds_are_inclusive_and_timestamp_comparisons_are_not_rounded(
        string at, string limit, string clock, string code)
    {
        var result = Run(Reading(at), clock: clock, limit: limit);
        Assert.Equal(code == "ok" ? 0 : 1, result.Exit);
        using var parsed = JsonDocument.Parse(result.Text);
        Assert.Equal(code, parsed.RootElement.GetProperty("code").GetString());
        Assert.NotEqual(JsonValueKind.Null, parsed.RootElement.GetProperty("readAt").ValueKind);
    }

    [Theory]
    [InlineData("-1", Now)]
    [InlineData("61", Now)]
    [InlineData("1.5", Now)]
    [InlineData("2147483648", Now)]
    [InlineData("5", "fixture-secret")]
    [InlineData("1", "0001-01-01T00:00:00Z")]
    [InlineData("1", "9999-12-31T23:59:59Z")]
    public void Invalid_limits_clocks_and_either_overflow_bound_are_errors(string limit, string clock)
    {
        var result = Run(Reading(), clock: clock, limit: limit);
        Assert.Equal(2, result.Exit);
        Assert.StartsWith("reading-stamp: error:", result.Text);
        Assert.DoesNotContain("fixture-secret", result.Text);
    }

    [Theory]
    [InlineData("0001-01-01T00:00:00Z")]
    [InlineData("9999-12-31T23:59:59Z")]
    public void Zero_limit_accepts_both_clock_extremes_without_overflow(string clock)
    {
        Assert.Equal(0, Run(Reading(clock, clock), clock: clock, limit: "0").Exit);
    }

    [Theory]
    [InlineData("12:00:00Z")]
    [InlineData("11-20T12:00:00Z")]
    [InlineData("November 20 12:00:00")]
    public void Partial_clock_and_since_never_infer_the_real_host_date(string partial)
    {
        Assert.Equal(2, Run(Reading(), clock: partial).Exit);
        Assert.Equal(2, Run(Reading(since: partial)).Exit);
    }

    [Theory]
    [InlineData("{\"host\":\"\\ud800\"}")]
    [InlineData("{\"readAt\":\"\\ud800\"}")]
    [InlineData("{\"readAt\":\"2026-11-20T12:00:00Z\",\"since\":\"\\ud800\"}")]
    [InlineData("{\"\\ud800\":1}")]
    public void Undecodable_JSON_strings_have_a_fixed_safe_error(string json)
    {
        var result = Run(json);
        Assert.Equal(2, result.Exit);
        Assert.Equal("reading-stamp: error: invalid reading JSON." + Environment.NewLine, result.Text);
    }

    [Fact]
    public void All_required_options_are_nonempty_and_duplicate_values_are_never_comma_merged()
    {
        string[] valid = ["--path", "unused.json", "--id", "opaque-ID", "--clock", Now, "--limit-minutes", "5"];
        for (var i = 0; i < valid.Length; i += 2)
        {
            using var empty = new StringWriter();
            var args = valid.ToArray();
            args[i + 1] = "";
            Assert.Equal(2, Program.Run(["reading-stamp", .. args], empty));
            Assert.Contains("expected --path", empty.ToString());
            using var duplicate = new StringWriter();
            Assert.Equal(2, Program.Run(["reading-stamp", .. valid, valid[i], "fixture-secret"], duplicate));
            Assert.Contains("expected --path", duplicate.ToString());
            Assert.DoesNotContain("fixture-secret", duplicate.ToString());
        }
    }

    [Fact]
    public void Diagnostics_scrub_unsafe_ID_characters_and_truncate_at_64()
    {
        var id = "unsafe\r\n<>/" + new string('x', 80);
        var result = Run("{}", id: id);
        using var parsed = JsonDocument.Parse(result.Text);
        Assert.Equal("host " + ("unsafe?????" + new string('x', 80))[..64] +
            ": reading has no readAt (missing-readAt)", parsed.RootElement.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("fixture-secret")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"host\":\"wrong\",\"host\":\"opaque-ID\"}")]
    public void Malformed_or_ambiguous_JSON_has_safe_nonzero_diagnostics(string json)
    {
        var result = Run(json);
        Assert.Equal(2, result.Exit);
        Assert.StartsWith("reading-stamp: error:", result.Text);
        Assert.DoesNotContain("fixture-secret", result.Text);
    }

    [Theory]
    [InlineData()]
    [InlineData("--id", "")]
    [InlineData("--path")]
    [InlineData("--secret", "fixture-secret")]
    [InlineData("--id", "one", "--id", "two")]
    [InlineData("--path", "--help")]
    public void Dedicated_parser_rejects_missing_duplicate_or_unknown_arguments(params string[] args)
    {
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["reading-stamp", .. args], output));
        Assert.DoesNotContain("fixture-secret", output.ToString());
    }

    [Fact]
    public void Help_and_IO_errors_use_the_native_route_without_a_catalog_or_live_host()
    {
        foreach (var help in new[] { new[] { "--help" }, new[] { "reading-stamp", "-h" } })
        {
            using var output = new StringWriter();
            Assert.Equal(0, Program.Run(help, output));
            Assert.Contains(ReadingStampCommand.Usage, output.ToString());
        }
        foreach (var path in new[] { root, Path.Combine(root, "fixture-secret-missing.json"), "bad\0path" })
        {
            using var output = new StringWriter();
            Assert.Equal(2, Program.Run(["reading-stamp", "--path", path, "--id", "opaque-ID",
                "--clock", Now, "--limit-minutes", "5"], output));
            Assert.DoesNotContain("fixture-secret", output.ToString());
        }
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
