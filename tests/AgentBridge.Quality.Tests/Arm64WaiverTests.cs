using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public class Arm64WaiverTests : IDisposable
{
    readonly string folder = Fixture.ScratchFolder();
    static object Leg(string name, string? conclusion) => new { name, conclusion, html_url = "https://example.test/" + name };
    static string Pages(object[] legs, int? total = null) => JsonSerializer.Serialize(new[] { new { total_count = total ?? legs.Length, jobs = legs } });
    string Check(string[] expected, object[] legs, string needs = """{"app":{"result":"failure"}}""", string? json = null, params string[] extra)
    {
        var n = Path.Combine(folder, "needs"); var j = Path.Combine(folder, "jobs"); var o = Path.Combine(folder, "out");
        File.WriteAllText(n, needs);
        if (json == "") { File.Delete(j); } else { File.WriteAllText(j, json ?? Pages(legs)); }
        var output = new StringWriter();
        Assert.Equal(0, Program.Run(["arm64-waiver", "--needs", n, "--jobs", j, "--out", o, .. extra], output));
        Assert.Equal(expected, JsonSerializer.Deserialize<string[]>(File.ReadAllText(o)));
        return output.ToString();
    }
    [Fact]
    public void Every_legacy_success_fixture_and_ignored_switch_and_clock_is_preserved()
    {
        foreach (var (id, name) in new[] { ("app", "win-arm64"), ("app-installer", "win-arm64"), ("product", "windows-11-arm") })
            Check([id], [Leg($"{id} (win-x64)", "success"), Leg($"{id} ({name})", "failure")], JsonSerializer.Serialize(new Dictionary<string, object> { [id] = new { result = "failure" } }));
        var shards = (from os in new[] { "ubuntu-latest", "windows-latest" }
                      from shard in Enumerable.Range(1, 4)
                      select Leg($"product ({os}, {shard}/4)", "success")).Append(Leg("product (windows-11-arm)", "failure")).ToArray();
        Check(["product"], shards, """{"product":{"result":"failure"}}""");
        foreach (var conclusion in new[] { "failure", "skipped", "cancelled", "timed_out" })
            Check([], [Leg("product (ubuntu-latest, 1/4)", conclusion), .. shards.Skip(1)], """{"product":{"result":"failure"}}""");
        foreach (var setting in new[] { "", "off", "ON", "true" })
            foreach (var now in new[] { "2026-11-13T22:00:00Z", "2026-11-27T08:00:01Z", "2027-06-01T00:00:00Z" })
                Check(["app"], [Leg("app (win-x64)", "success"), Leg("app (win-arm64)", "failure")], extra: ["--setting", setting, "--now", now]);
        const string both = """{"app":{"result":"failure"},"app-installer":{"result":"failure"}}""";
        Check(["app", "app-installer"], [Leg("app (win-arm64)", "failure"), Leg("app-installer (win-arm64)", "failure"), Leg("app-installer (win-x64)", "success")], both);
        Check(["app"], [Leg("app (win-x64)", "success"), Leg("app (win-arm64)", "failure"), Leg("app-installer (win-x64)", "skipped"), Leg("app-installer (win-arm64)", "failure")], both);
    }
    [Fact]
    public void Every_legacy_refusal_fixture_keeps_the_gate_red()
    {
        foreach (var other in new[] { "relay-image-sarif", "pwa-e2e", "product (ubuntu-latest)", "app (win-x64)", "", "light" })
            Assert.StartsWith("Nothing waived, other jobs did not succeed:", Check([], [Leg("app (win-x64)", "success"), Leg("app (win-arm64)", "failure"), Leg(other, "failure")]));
        Check([], [Leg("app (win-x64)", "failure"), Leg("app (win-arm64)", "success")]);
        foreach (var conclusion in new[] { "cancelled", "timed_out", "skipped" })
            Check([], [Leg("app (win-x64)", "success"), Leg("app (win-arm64)", conclusion)]);
        foreach (var sibling in new[] { "skipped", "neutral", null, "cancelled", "timed_out" })
            Check([], [Leg("app (win-x64)", sibling), Leg("app (win-arm64)", "failure")]);
        Check([], [Leg("app-installer (win-x64)", "skipped"), Leg("app-installer (win-arm64)", "failure")], """{"app-installer":{"result":"failure"}}""");
        Check([], [Leg("product (ubuntu-latest)", "skipped"), Leg("product (windows-latest)", null), Leg("product (windows-11-arm)", "failure")], """{"product":{"result":"failure"}}""");
        Check([], [Leg("app (win-arm64)", "failure")], """{"app":{"result":"cancelled"}}""");
        foreach (var renamed in new[] { "app-installer (win-arm64)", "app (win-arm64 )", "App (win-arm64)", "app (WIN-ARM64)" })
            Check([], [Leg(renamed, "failure")]);
        foreach (var malformed in new[] { "", "not json", """{"message":"Resource not accessible"}""", "[]", """[{"total_count":1,"jobs":{}}]""", """[{"total_count":1,"jobs":[{"name":1}]}]""", """[{"total_count":1,"jobs":[{"name":"app (win-arm64)","conclusion":1}]}]""" })
            Assert.StartsWith("Nothing waived, failing closed:", Check([], [], json: malformed));
        Assert.StartsWith("Nothing waived, failing closed: the jobs API list is incomplete", Check([], [], json: Pages([Leg("app (win-arm64)", "failure")], 2)));
    }
    [Fact]
    public void Warnings_summary_pagination_and_workflow_wiring_are_preserved()
    {
        var summary = Path.Combine(folder, "summary");
        File.WriteAllText(summary, "earlier\n");
        var line = "Waived: app (win-arm64) https://example.test/app (win-arm64)";
        var permanent = "The waiver is permanent (owner, #2454); the Arm64 jobs still run and stay red.";
        var pages = """[{"total_count":2,"jobs":[{"name":"app (win-x64)","conclusion":"success"}]},{"total_count":2,"jobs":[{"name":"app (win-arm64)","conclusion":"failure","html_url":"https://example.test/app (win-arm64)"}]}]""";
        Assert.Equal(string.Join(Environment.NewLine, ["::warning title=quality-gate win-arm64 waiver::" + line, line, permanent, ""]), Check(["app"], [], json: pages, extra: ["--summary", summary]));
        Assert.Equal("earlier\n" + string.Join(Environment.NewLine, ["### quality-gate: win-arm64 waiver (#2564)", "- " + line, "- " + permanent, ""]), File.ReadAllText(summary));
        Assert.Equal("Not waived, app has legs that did not succeed: app (win-x64) ()" + Environment.NewLine + "No failed Arm64 leg to waive." + Environment.NewLine, Check([], [Leg("app (win-x64)", null), Leg("app (win-arm64)", "failure")]));
        Assert.Equal("Nothing waived, other jobs did not succeed: other (failure)" + Environment.NewLine, Check([], [Leg("other", "failure")]));
        Assert.Equal("No failed Arm64 leg to waive." + Environment.NewLine, Check([], []));
        foreach (var needs in new[] { "null", "[]", "1", """{"app":{"result":1}}""", """{"app":{}}""" })
            Assert.Equal("No failed Arm64 leg to waive." + Environment.NewLine, Check([], [Leg("app (win-arm64)", "failure")], needs));
        Check(["app"], [], json: """{"total_count":1.0,"jobs":[{"name":"app (win-arm64)","conclusion":"failure"}]}""");
        var ci = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"));
        foreach (var text in new[] { "name: app (${{ matrix.runtime }})", "name: app-installer (${{ matrix.runtime }})", "runtime: win-arm64", "\"windows-11-arm\"", "dotnet build tools/AgentBridge.Quality -c Release", "-- arm64-waiver --needs", "cache-dependency-path: tools/AgentBridge.Quality/AgentBridge.Quality.csproj" })
            Assert.Contains(text, ci, StringComparison.Ordinal);
        Assert.DoesNotContain("quality/arm64-waiver.ps1", ci, StringComparison.Ordinal);
        Check([], [], json: """{"total_count":0,"jobs":[]}""");
    }
    [Fact]
    public void Missing_needs_bad_options_and_unwritable_outputs_are_not_successful_waivers()
    {
        Assert.StartsWith("Nothing waived, failing closed:", Check([], [Leg("app (win-arm64)", "failure")], needs: "not json"));
        var missing = Path.Combine(folder, "absent"); var jobs = Path.Combine(folder, "jobs"); var result = Path.Combine(folder, "result");
        File.WriteAllText(jobs, Pages([Leg("app (win-arm64)", "failure")]));
        Assert.Equal(0, Program.Run(["arm64-waiver", "--needs", missing, "--jobs", jobs, "--out", result], new StringWriter()));
        Assert.Equal("[]" + Environment.NewLine, File.ReadAllText(result));
        foreach (var args in new[] { new[] { "--out" }, new[] { "--unknown", "x" }, new[] { "--out", "a", "--out", "b" } })
            Assert.Throws<ArgumentException>(() => Program.Run(["arm64-waiver", .. args], new StringWriter()));
        Assert.ThrowsAny<IOException>(() => Program.Run(["arm64-waiver", "--needs", missing, "--jobs", jobs, "--out", Path.Combine(missing, "out")], new StringWriter()));
    }
    public void Dispose() => Fixture.Delete(folder);
}
