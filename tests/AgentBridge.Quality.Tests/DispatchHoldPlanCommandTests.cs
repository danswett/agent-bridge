using System.Diagnostics;
using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class DispatchHoldPlanCommandTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("hold-plan-").FullName;
    static string Item(int number, string labels = "[]", string sensitive = "false") =>
        $$"""{"number":{{number}},"labels":{{labels}},"Sensitive":{{sensitive}}}""";
    static string Snapshot(string candidates, string inFlight = "[]", string slots = "null") =>
        $$"""{"candidates":{{candidates}},"inFlight":{{inFlight}},"reviewerFreeSlots":{{slots}}}""";

    (int Code, string Text) Run(string snapshot, params string[] extra)
    {
        var path = Path.Combine(dir, "snapshot,offline.json");
        File.WriteAllText(path, snapshot);
        var output = new StringWriter();
        var code = Program.Run(["dispatch-hold-plan", "--snapshot", path, .. extra], output);
        Assert.Equal(snapshot, File.ReadAllText(path));
        Assert.Single(Directory.GetFileSystemEntries(dir));
        return (code, output.ToString());
    }

    JsonElement Plan(string snapshot)
    {
        var result = Run(snapshot);
        Assert.Equal(0, result.Code);
        using var doc = JsonDocument.Parse(result.Text);
        Assert.True(doc.RootElement.GetProperty("hypothetical").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("authoritative").GetBoolean());
        return doc.RootElement.GetProperty("decisions").Clone();
    }

    [Fact]
    public void Complete_fixture_preserves_precedence_case_order_reservations_and_inputs()
    {
        string[] candidates =
        [
            Item(1, """["Hold","SENSITIVE","Group:busy"]""", "true"),
            Item(2, """["sensitive","GROUP:second","group:busy"]"""),
            Item(3, """["hold","group:free"]""", "true"),
            Item(4, """[{"name":"Group:free"}]""", "true"),
            Item(5, """["SENSITIVE","group:unreserved"]"""),
            Item(6, """["group:unreserved"]"""),
            Item(7, """["GROUP:FREE"]"""),
            Item(8, """["group:"]"""), Item(9, """["group:"]"""), Item(10)
        ];
        var active = "[" + Item(90, """[{"name":"Group:busy"},"group:second","group:"]""") + "]";
        var plan = Plan(Snapshot("[" + string.Join(',', candidates) + "]", active, """{"claude":1,"OPENAI":1}"""));
        Assert.Equal(new[] { false, false, false, true, false, true, false, true, true, true },
            plan.EnumerateArray().Select(p => p.GetProperty("allowed").GetBoolean()));
        Assert.Equal("hold label: never dispatch", plan[0].GetProperty("reason").GetString());
        Assert.Equal("group already in flight: GROUP:second, group:busy", plan[1].GetProperty("reason").GetString());
        Assert.Equal("no free reviewer slot for Claude", plan[4].GetProperty("reason").GetString());
        Assert.True(plan[3].GetProperty("sensitive").GetBoolean());
        Assert.True(plan[4].GetProperty("sensitive").GetBoolean());
        Assert.Equal(candidates, plan.EnumerateArray().Select(p => p.GetProperty("issue").GetRawText()));
    }

    [Theory]
    [InlineData(null)] [InlineData("null")] [InlineData("\"No\"")] [InlineData("0")]
    public void Unknown_sensitivity_anywhere_holds_the_whole_snapshot(string? sensitive)
    {
        var bad = sensitive is null ? """{"labels":[]}""" : Item(2, """["sensitive"]""", sensitive);
        Hold(Snapshot("[" + Item(1) + "," + bad + "]"));
        Hold(Snapshot("[" + Item(1) + "]", "[" + bad + "]"));
    }

    [Theory]
    [InlineData("{}")] [InlineData("""{"labels":null,"sensitive":false}""")]
    [InlineData("""{"labels":"hold","sensitive":false}""")]
    [InlineData("""{"labels":[null],"sensitive":false}""")]
    [InlineData("""{"labels":[{}],"sensitive":false}""")]
    [InlineData("""{"labels":[{"name":null}],"sensitive":false}""")]
    [InlineData("""{"labels":[{"name":true}],"sensitive":false}""")]
    [InlineData("""{"labels":[],"sensitive":false,"Sensitive":true}""")]
    [InlineData("null")] [InlineData("[]")]
    public void Unreadable_labels_or_members_never_emit_partial_allows(string bad)
    {
        Hold(Snapshot("[" + Item(1) + "," + bad + "]"));
        Hold(Snapshot("[" + Item(1) + "]", "[" + bad + "]"));
    }

    [Theory]
    [InlineData("{}")] [InlineData("""{"candidates":[]}""")]
    [InlineData("""{"inFlight":[]}""")] [InlineData("[]")]
    [InlineData("""{"candidates":null,"inFlight":[]}""")]
    [InlineData("""{"candidates":[],"inFlight":{}}""")]
    [InlineData("""{"candidates":[],"inFlight":null}""")]
    [InlineData("""{"candidates":[],"Candidates":[],"inFlight":[]}""")]
    [InlineData("""{"candidates":"SECRET","inFlight":[]}""")]
    [InlineData("""{"candidates":SECRET}""")]
    public void Missing_unknown_ambiguous_or_invalid_collections_hold_without_echoing_input(string snapshot) => Hold(snapshot);

    void Hold(string snapshot)
    {
        var result = Run(snapshot);
        Assert.Equal(2, result.Code);
        Assert.Contains("HOLD", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"allowed\"", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", result.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("null")] [InlineData("{}")] [InlineData("[]")] [InlineData("true")]
    [InlineData("\"unreadable\"")]
    [InlineData("""{"Claude":-1,"OpenAI":1}""")]
    [InlineData("""{"Claude":1.5,"OpenAI":1}""")]
    [InlineData("""{"Claude":true,"OpenAI":1}""")]
    [InlineData("""{"Claude":"1","OpenAI":1}""")]
    [InlineData("""{"Claude":1,"OpenAI":null}""")]
    [InlineData("""{"Claude":1,"OpenAI":false}""")]
    [InlineData("""{"Claude":1,"OpenAI":-1}""")]
    [InlineData("""{"Claude":1,"OpenAI":1.5}""")]
    [InlineData("""{"Claude":1,"OpenAI":"1"}""")]
    [InlineData("""{"Claude":1,"OpenAI":9223372036854775808}""")]
    [InlineData("""{"Claude":1,"claude":1,"OpenAI":1}""")]
    [InlineData("""{"Claude":0,"OpenAI":1}""")]
    [InlineData("""{"Claude":1,"OpenAI":0}""")]
    public void Unavailable_capacity_refuses_only_sensitive_items_and_reserves_nothing(string slots)
    {
        var plan = Plan(Snapshot("[" + Item(1, """["group:x"]""", "true") + "," +
            Item(2, """["GROUP:X"]""") + "]", slots: slots));
        Assert.False(plan[0].GetProperty("allowed").GetBoolean());
        Assert.Contains("reviewer slot", plan[0].GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.True(plan[1].GetProperty("allowed").GetBoolean());
    }

    [Fact]
    public void Missing_or_ambiguous_capacity_is_per_item_and_multiple_pairs_are_reserved_locally()
    {
        var candidates = "[" + Item(1, sensitive: "true") + "," + Item(2, """["sensitive"]""") + "," +
            Item(3, sensitive: "true") + "," + Item(4) + "]";
        foreach (var tail in new[] { "", ""","reviewerFreeSlots":{},"ReviewerFreeSlots":{"Claude":1,"OpenAI":1}""" })
        {
            var plan = Plan($$"""{"candidates":{{candidates}},"inFlight":[]{{tail}}}""");
            Assert.Equal(new[] { false, false, false, true }, plan.EnumerateArray().Select(p => p.GetProperty("allowed").GetBoolean()));
        }
        var allowed = Plan(Snapshot(candidates, slots: """{"Claude":9223372036854775807,"OpenAI":2}"""));
        Assert.Equal(new[] { true, true, false, true }, allowed.EnumerateArray().Select(p => p.GetProperty("allowed").GetBoolean()));
        Assert.Equal("no free reviewer slot for OpenAI", allowed[2].GetProperty("reason").GetString());
    }

    [Fact]
    public void Known_empty_snapshots_succeed_and_unknown_repeated_or_live_options_are_refused()
    {
        Assert.Equal(0, Plan(Snapshot("[]")).GetArrayLength());
        foreach (var option in new[] { "--snapshot", "--repo", "--launch", "--assign" })
        {
            var result = Run(Snapshot("[]"), option, "SECRET");
            Assert.Equal(2, result.Code);
            Assert.DoesNotContain("SECRET", result.Text, StringComparison.Ordinal);
        }
        var output = new StringWriter();
        Assert.Equal(2, Program.Run(["dispatch-hold-plan"], output));
        Assert.DoesNotContain("SECRET", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Unreadable_files_hold_without_echoing_paths_and_help_needs_no_snapshot()
    {
        foreach (var path in new[] { dir, Path.Combine(dir, "SECRET"), "\0SECRET" })
        {
            var output = new StringWriter();
            Assert.Equal(2, Program.Run(["dispatch-hold-plan", "--snapshot", path], output));
            Assert.Contains("HOLD", output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET", output.ToString(), StringComparison.Ordinal);
        }
        var help = new StringWriter();
        Assert.Equal(0, Program.Run(["dispatch-hold-plan", "--help"], help));
        Assert.Contains("non-authoritative", help.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    [Trait("Category", "Process")]
    public async Task Native_cli_runs_without_fleet_roster_live_store_or_external_executables(bool malformed)
    {
        var file = Path.Combine(dir, "snapshot.json");
        File.WriteAllText(file, malformed ? """{"SECRET":""" : Snapshot("[" + Item(1) + "]"));
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ??
            Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
                OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var start = new ProcessStartInfo(Path.GetFullPath(host))
        {
            WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { typeof(Program).Assembly.Location, "dispatch-hold-plan", "--snapshot", file })
            start.ArgumentList.Add(arg);
        foreach (var key in new[] { "PATH", "FLEET_TOOLS", "GH_TOKEN", "GITHUB_TOKEN" })
            start.Environment.Remove(key);
        foreach (var key in new[] { "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA" })
            start.Environment[key] = dir;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);
        Assert.Equal(malformed ? 2 : 0, process.ExitCode);
        Assert.Equal("", await stderr);
        var text = await stdout;
        using var doc = JsonDocument.Parse(text);
        if (malformed)
        {
            Assert.Equal("HOLD", doc.RootElement.GetProperty("status").GetString());
            Assert.DoesNotContain("SECRET", text, StringComparison.Ordinal);
        }
        else Assert.True(doc.RootElement.GetProperty("decisions")[0].GetProperty("allowed").GetBoolean());
        Assert.Single(Directory.GetFileSystemEntries(dir));
    }

    public void Dispose() => Directory.Delete(dir, true);
}
