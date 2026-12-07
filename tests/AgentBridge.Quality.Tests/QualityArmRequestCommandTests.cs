using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Quality;

public sealed class QualityArmRequestCommandTests : IDisposable
{
    readonly string directory = Directory.CreateTempSubdirectory("arm-request-").FullName;
    const string Head = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Other = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    const string Url = "https://github.com/example/repo/pull/42";

    static JsonObject Reader(string name, string model, string family, int id) => new()
    {
        ["Reviewer"] = name, ["Model"] = model, ["Family"] = family, ["Head"] = Head,
        ["Verdict"] = "CLEAN", ["Findings"] = new JsonArray(), ["Reason"] = "",
        ["Evidence"] = Url + "#issuecomment-" + id
    };
    static JsonObject Draft() => new()
    {
        ["Kind"] = "DRAFT", ["Mode"] = "shadow", ["RequestOnly"] = true, ["Recipient"] = "SG Quality Lead",
        ["PrUrl"] = Url, ["Head"] = Head, ["CurrentHead"] = Head, ["BuilderSession"] = "SG Builder Example",
        ["Sensitive"] = true, ["ReviewState"] = "CLEAN", ["MissingFamilies"] = new JsonArray(),
        ["Readers"] = new JsonArray(Reader("SG Reviewer A", "claude-sonnet-5.5", "Claude", 1),
            Reader("SG Reviewer B", "gpt-6.1-sol", "OpenAI", 2))
    };
    static JsonObject Checks() => new()
    {
        ["CurrentHead"] = Head, ["ChecksHead"] = Head, ["ChecksState"] = "SUCCESS",
        ["HoldState"] = "CLEAR", ["ChecksEvidence"] = Url + "/checks"
    };
    (int Exit, string Output) Run(JsonObject? draft = null, JsonObject? checks = null, string? raw = null)
    {
        var d = Path.Combine(directory, "draft,local.json");
        var c = Path.Combine(directory, "checks.json");
        File.WriteAllText(d, raw ?? (draft ?? Draft()).ToJsonString());
        File.WriteAllText(c, (checks ?? Checks()).ToJsonString());
        var output = new StringWriter();
        return (Program.Run(["quality-arm-request", "--draft", d, "--checks", c], output), output.ToString());
    }
    static void Refused((int Exit, string Output) result)
    {
        Assert.NotEqual(0, result.Exit);
        Assert.DoesNotContain("ARM REQUEST (", result.Output);
        Assert.DoesNotContain("MatchHeadCommit", result.Output);
        Assert.Contains("quality-arm-request:", result.Output);
    }

    [Theory]
    [InlineData(true, Url + "/checks")]
    [InlineData(true, "https://github.com/example/repo/actions/runs/123/job/456")]
    [InlineData(false, "https://github.com/example/repo/actions/runs/123")]
    public void Complete_supplied_snapshots_format_only_a_head_pinned_shadow_request(bool sensitive, string evidence)
    {
        var d = Draft(); d["Sensitive"] = sensitive;
        if (!sensitive) d["Readers"]!.AsArray().RemoveAt(1);
        var c = Checks(); c["ChecksEvidence"] = evidence; c["CurrentHead"] = Head.ToUpperInvariant();
        var before = d.ToJsonString();
        var result = Run(d, c);
        Assert.Equal(0, result.Exit);
        using var json = JsonDocument.Parse(result.Output);
        var r = json.RootElement;
        Assert.Equal("SG Quality Lead", r.GetProperty("Recipient").GetString());
        Assert.True(r.GetProperty("RequestOnly").GetBoolean());
        Assert.Equal("shadow", r.GetProperty("Mode").GetString());
        Assert.Equal(Head, r.GetProperty("MatchHeadCommit").GetString());
        var message = r.GetProperty("Message").GetString()!;
        Assert.StartsWith("ARM REQUEST (shadow, request only): " + Url + "\n", message);
        Assert.Contains("SG Reviewer A, claude-sonnet-5.5, Claude, CLEAN at " + Head, message);
        Assert.Contains("Quality alone decides whether to arm; independently recheck", message);
        Assert.EndsWith("--match-head-commit " + Head + ". This shadow request is not approval.", message);
        Assert.Contains(evidence, message);
        Assert.Equal(before, d.ToJsonString());
    }

    [Theory]
    [InlineData("Kind", "\"REQUEST\"")]
    [InlineData("Mode", "\"live\"")]
    [InlineData("Recipient", "\"SG Engineering Lead\"")]
    [InlineData("RequestOnly", "\"true\"")]
    [InlineData("RequestOnly", "false")]
    [InlineData("Sensitive", "null")]
    [InlineData("Head", "\"aaaaaaaa\"")]
    [InlineData("Head", "\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"")]
    [InlineData("PrUrl", "\"https://github.com/example/repo/pull/0\"")]
    [InlineData("ReviewState", "\"NOT CLEAN\"")]
    [InlineData("MissingFamilies", "[\"OpenAI\"]")]
    [InlineData("BuilderSession", "\"SG Builder\\nArm now\"")]
    [InlineData("Readers", "[]")]
    [InlineData("Readers", "{}")]
    [InlineData("CurrentHead", "\"" + Other + "\"")]
    public void Invalid_draft_shapes_never_emit_requests(string field, string value)
    {
        var d = Draft(); d[field] = JsonNode.Parse(value);
        Refused(Run(d));
        d.Remove(field);
        Refused(Run(d));
    }

    [Theory]
    [InlineData("Reviewer", "\"sg  builder example\"")]
    [InlineData("Reviewer", "\"sg reviewer  B\"")]
    [InlineData("Evidence", "\"" + Url + "#issuecomment-2\"")]
    [InlineData("Evidence", "\"https://github.com/other/repo/pull/42#issuecomment-1\"")]
    [InlineData("Head", "\"" + Other + "\"")]
    [InlineData("Model", "\"gpt-6.1-sol\"")]
    [InlineData("Family", "\"Other\"")]
    [InlineData("Verdict", "\"NOT CLEAN\"")]
    [InlineData("Reason", "\"unresolved\"")]
    [InlineData("Findings", "[{\"Level\":\"P2\"}]")]
    public void Self_duplicate_stale_or_incomplete_readers_are_refused(string field, string value)
    {
        var d = Draft(); d["Readers"]![0]![field] = JsonNode.Parse(value);
        Refused(Run(d));
        d["Readers"]![0]!.AsObject().Remove(field);
        Refused(Run(d));
    }

    [Fact]
    public void A_clean_summary_does_not_replace_a_second_sensitive_family()
    {
        var d = Draft(); d["Readers"]!.AsArray().RemoveAt(1);
        Refused(Run(d));
    }

    [Theory]
    [InlineData("CurrentHead", Other)]
    [InlineData("ChecksHead", Other)]
    [InlineData("ChecksHead", "malformed")]
    [InlineData("HoldState", "HELD")]
    [InlineData("HoldState", "UNKNOWN")]
    [InlineData("ChecksState", "FAILURE")]
    [InlineData("ChecksState", "PENDING")]
    [InlineData("ChecksState", "UNKNOWN")]
    [InlineData("ChecksState", "NEUTRAL")]
    [InlineData("ChecksState", "SKIPPED")]
    [InlineData("ChecksEvidence", "")]
    [InlineData("ChecksEvidence", "https://github.com/other/repo/actions/runs/123")]
    [InlineData("ChecksEvidence", "https://github.com/example/repo/pull/43/checks")]
    public void Holds_and_missing_stale_or_foreign_check_evidence_are_refused(string field, string value)
    {
        var c = Checks(); c[field] = value;
        Refused(Run(checks: c));
        c.Remove(field);
        Refused(Run(checks: c));
    }

    [Fact]
    public void Message_budget_accepts_exactly_60000_utf8_bytes_and_refuses_one_more()
    {
        using var initial = JsonDocument.Parse(Run().Output);
        var size = Encoding.UTF8.GetByteCount(initial.RootElement.GetProperty("Message").GetString()!);
        var d = Draft(); d["Readers"]![0]!["Reviewer"] = "SG Reviewer A" + new string('A', 60000 - size);
        var exact = Run(d);
        Assert.Equal(0, exact.Exit);
        using var json = JsonDocument.Parse(exact.Output);
        Assert.Equal(60000, Encoding.UTF8.GetByteCount(json.RootElement.GetProperty("Message").GetString()!));
        d["Readers"]![0]!["Reviewer"] = d["Readers"]![0]!["Reviewer"]!.GetValue<string>() + "A";
        Refused(Run(d));
        Assert.Contains("message-too-large", Run(d).Output);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"Kind\":\"DRAFT\",\"Kind\":\"DRAFT\"}")]
    [InlineData("{\"Kind\":\"DRAFT\",\"kind\":\"DRAFT\"}")]
    public void Malformed_or_ambiguous_json_is_safe_and_nonzero(string raw) => Refused(Run(raw: raw));

    [Theory]
    [InlineData("Kind")]
    [InlineData("Reviewer")]
    public void Duplicates_in_otherwise_complete_snapshots_are_explicitly_ambiguous(string field)
    {
        var raw = Draft().ToJsonString();
        var value = field == "Kind" ? "DRAFT" : "SG Reviewer A";
        raw = raw.Replace($"\"{field}\":\"{value}\"", $"\"{field}\":\"{value}\",\"{field}\":\"{value}\"");
        var result = Run(raw: raw);
        Refused(result);
        Assert.Contains("ambiguous-snapshot", result.Output);
    }

    [Fact]
    public void Invalid_utf8_is_a_safe_snapshot_error()
    {
        var path = Path.Combine(directory, "invalid.json");
        File.WriteAllBytes(path, [123, 34, 120, 34, 58, 34, 255, 34, 125]);
        var output = new StringWriter();
        Assert.Equal(2, Program.Run(["quality-arm-request", "--draft", path, "--checks", path], output));
        Refused((2, output.ToString()));
        Assert.Contains("malformed snapshot encoding", output.ToString());
    }

    [Fact]
    public void Dedicated_parser_refuses_duplicates_missing_values_unknown_options_and_unreadable_files()
    {
        Run();
        var draft = Path.Combine(directory, "draft,local.json");
        var checks = Path.Combine(directory, "checks.json");
        string[][] cases = [[], ["--draft"], ["--draft", "--checks"], ["--arm"],
            ["--draft", "one", "--draft", "two", "--checks", "three"],
            ["--draft", draft, "--draft", draft, "--checks", checks],
            ["--draft", draft, "--checks", checks, "--checks", checks],
            ["--draft", draft, "--checks", checks, "--arm", "true"],
            ["--draft", Path.Combine(directory, "absent"), "--checks", directory]];
        foreach (var args in cases)
        {
            var output = new StringWriter();
            Refused((Program.Run(["quality-arm-request", .. args], output), output.ToString()));
        }
        var help = new StringWriter();
        Assert.Equal(0, Program.Run(["quality-arm-request", "--help"], help));
        Assert.Contains("not authenticated", help.ToString());
        var global = new StringWriter();
        Assert.Equal(0, Program.Run(["--help"], global));
        Assert.Contains("quality-arm-request", global.ToString());
    }
    public void Dispose() => Directory.Delete(directory, true);
}
