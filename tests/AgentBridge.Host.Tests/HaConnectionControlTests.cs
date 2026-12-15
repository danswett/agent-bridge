using System.Text.Json.Nodes;
using AgentBridge.HomeAssistant;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class HaConnectionControlTests
{
    static (int Code, string Output, string Error) Run(string folder, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = HaCommands.Run(args, folder, () => throw new InvalidOperationException("must not request a token"),
            output, error, devBuild: true, agentHaBridge: () => null);
        return (code, output.ToString(), error.ToString());
    }

    static string Configure(string folder, bool enabled = true)
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(path, $$$"""
            {"version":1,"homeAssistant":{"enabled":{{{enabled.ToString().ToLowerInvariant()}}},"baseUrl":"http://ha.fixture.invalid:8123","disposable":true},
             "agentMessaging":{"remote":"own-account"},"permissions":{"remoteApproval":true},"launch":{"enabled":true},"future":{"keep":42}}
            """);
        HaTokenStore.Save(folder, "fixture-token-retained");
        return path;
    }

    [Theory]
    [InlineData("off"), InlineData("on")]
    public void Connection_changes_are_person_only_host_management(string state) =>
        Assert.True(HaCommands.Writes(["ha", state]));

    [Fact]
    public void Token_writes_are_person_only_and_reads_are_not()
    {
        Assert.True(HaCommands.Writes(["ha", "token", "set"]));
        Assert.True(HaCommands.Writes(["ha", "token", "clear"]));
        Assert.All(new[] { "status", "inventory", "shadow" }, read => Assert.False(HaCommands.Writes(["ha", read])));
    }

    // The ha command refuses to run inside an agent session only because Program.cs asks (Refused). Program's top-level code cannot be
    // called from a test, so this pins the call itself, before the command runs: removing it, or moving it after Run, goes red (#4472).
    [Fact]
    public void The_host_command_line_refuses_the_ha_writes_inside_an_agent_session_before_running_them()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs")).ReplaceLineEndings("\n");
        var start = program.IndexOf("    case \"ha\":\n", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var block = program[start..program.IndexOf("    case \"shadow\":", start, StringComparison.Ordinal)];
        var guard = System.Text.RegularExpressions.Regex.Match(block, @"if \(HaCommands\.Writes\(rest\) && Refused\(""[^""]+""\)\) \{ return 4; \}");
        Assert.True(guard.Success);
        Assert.True(guard.Index < block.IndexOf("HaCommands.Run(rest", StringComparison.Ordinal));
    }

    // Serve removes the retired section and token before it reads the settings (#7684); pinned as the call above is.
    [Fact]
    public void Serve_migrates_the_retired_section_before_reading_its_settings()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs")).ReplaceLineEndings("\n");
        var migrate = program.IndexOf("\nif (command == \"serve\") { RetiredConnector.Migrate(serveFolder!, Log); }\n", StringComparison.Ordinal);
        Assert.True(migrate >= 0);
        Assert.True(migrate < program.IndexOf("HostSettings.Load(serveFolder)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_null_or_missing_enabled_reads_off_and_the_audit_rows_carry_the_old_value()
    {
        foreach (var (stored, was) in new[] { ("null", "off"), ("false", "off"), ("true", "on") })
        {
            using var fixture = new Fixture();
            var path = Configure(fixture.Root);
            File.WriteAllText(path, File.ReadAllText(path).Replace("\"enabled\":true", $"\"enabled\":{stored}", StringComparison.Ordinal));
            Assert.Equal(stored == "true", HostSettings.Load(fixture.Root).Settings.HomeAssistant.Enabled);

            Assert.Equal(0, Run(fixture.Root, "ha", stored == "true" ? "off" : "on").Code);

            var (rows, _) = GateAuditProjection.Load(fixture.Root);
            Assert.All(rows, row => Assert.Contains($"was {was}", row.Reason));
        }
    }

    [Fact]
    public async Task Off_then_on_preserves_the_relay_and_credentials_and_audits_both_restart_transitions()
    {
        using var fixture = new Fixture();
        var path = Configure(fixture.Root);
        var expected = JsonNode.Parse(File.ReadAllText(path))!;
        await using var source = fixture.Source();
        var log = new List<string>();
        foreach (var state in new[] { "off", "on" })
        {
            var result = Run(fixture.Root, "ha", state);
            Assert.Equal(0, result.Code);
            Assert.Empty(result.Error);
            Assert.Contains("Restart", result.Output);
            expected["homeAssistant"]!["enabled"] = state == "on";
            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(File.ReadAllText(path))));
            Assert.Equal("fixture-token-retained", HaTokenStore.Load(fixture.Root));
            var settings = HostSettings.Load(fixture.Root).Settings;
            if (state == "off")
            {
                Assert.Null(HaRunning.Start(settings, fixture.Root, source, null, () => null, true, "fixture", log.Add));
                Assert.Contains(log, line => line.Contains("connector is off", StringComparison.Ordinal));
            }
            else { Assert.Null(HaGate.WhyNot(settings.HomeAssistant, true, HaTokenStore.Exists(fixture.Root), true)); }
        }
        var (rows, complete) = GateAuditProjection.Load(fixture.Root);
        Assert.True(complete);
        Assert.Equal(["requested", "configured-off", "requested", "configured-on"], rows.Select(row => row.Outcome));
        Assert.All(rows, row =>
        {
            Assert.Equal("host.homeAssistant", row.Action);
            Assert.Equal("person:local", row.Principal);
            Assert.Equal("local", row.Direction);
            Assert.Null(row.Gate);
        });
        Assert.DoesNotContain("fixture-token-retained", string.Join("\n", Directory.GetFiles(
            Path.Combine(fixture.Root, AgentAuditLog.FolderName), "*.jsonl").SelectMany(File.ReadLines)));
    }

    // Retired (#7684): a config that turns the connector on, with everything it once needed, starts nothing.
    [Fact]
    public async Task An_enabled_config_with_a_token_starts_no_connector()
    {
        using var fixture = new Fixture();
        Configure(fixture.Root);
        await using var source = fixture.Source();
        var settings = HostSettings.Load(fixture.Root).Settings;
        Assert.Null(HaGate.WhyNot(settings.HomeAssistant, true, HaTokenStore.Exists(fixture.Root), true));
        var log = new List<string>();
        Assert.Null(HaRunning.Start(settings, fixture.Root, source, null, () => null, true, "fixture", log.Add));
        Assert.Equal(["the Home Assistant connector is off: it is retired and never starts"], log);
    }

    [Fact]
    public void Serve_removes_the_retired_section_and_token_once_and_keeps_everything_else()
    {
        using var fixture = new Fixture();
        var path = Configure(fixture.Root);
        var expected = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        expected.Remove(RetiredConnector.Section);
        var log = new List<string>();
        Assert.True(RetiredConnector.Migrate(fixture.Root, log.Add));
        Assert.Equal([RetiredConnector.Removed], log);
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(File.ReadAllText(path))));
        Assert.False(HaTokenStore.Exists(fixture.Root));
        Assert.Null(HostSettings.Load(fixture.Root).Problem);
        Assert.DoesNotContain("fixture-token-retained", string.Join("\n", log));
        var after = File.ReadAllBytes(path);
        Assert.False(RetiredConnector.Migrate(fixture.Root, log.Add));
        Assert.Single(log);
        Assert.Equal(after, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp"));
    }

    [Theory]
    [InlineData("""{"version":1,"launch":{"enabled":true}}"""), InlineData("""{"homeAssistant": """), InlineData("[1]"), InlineData(null),
     InlineData("""{"version":1,"future":1,"future":2,"homeAssistant":{"enabled":true}}"""), InlineData("""{"version":1,"future":"\uD800","homeAssistant":{}}""")]
    public void A_config_with_no_section_or_one_it_cannot_rewrite_safely_is_untouched(string? text)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, HostSettings.FileName);
        if (text is not null) { File.WriteAllText(path, text); }
        var log = new List<string>();
        Assert.False(RetiredConnector.Migrate(fixture.Root, log.Add));
        Assert.Empty(log);
        Assert.Equal(text, File.Exists(path) ? File.ReadAllText(path) : null);
    }

    [Fact]
    public void A_config_held_by_another_writer_is_left_for_the_next_start()
    {
        using var fixture = new Fixture();
        var path = Configure(fixture.Root);
        var before = File.ReadAllBytes(path);
        var log = new List<string>();
        using (HostConfigFile.Lock(fixture.Root)) { Assert.False(RetiredConnector.Migrate(fixture.Root, log.Add)); }
        Assert.Equal([RetiredConnector.Failed], log);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(HaTokenStore.Exists(fixture.Root));
        Assert.True(RetiredConnector.Migrate(fixture.Root, log.Add));
        Assert.Equal(RetiredConnector.Removed, log[^1]);
    }

    [Fact]
    public void A_token_left_without_its_section_is_still_removed()
    {
        using var fixture = new Fixture();
        HaTokenStore.Save(fixture.Root, "fixture-token-retained");
        var log = new List<string>();
        Assert.True(RetiredConnector.Migrate(fixture.Root, log.Add));
        Assert.Equal([RetiredConnector.Removed], log);
        Assert.False(HaTokenStore.Exists(fixture.Root));
        Assert.False(File.Exists(Path.Combine(fixture.Root, HostSettings.FileName)));
    }

    [Theory]
    [InlineData("off"), InlineData("on")]
    public void An_unwritable_audit_refuses_the_change_before_touching_configuration(string state)
    {
        using var fixture = new Fixture();
        var path = Configure(fixture.Root, enabled: state == "off");
        var before = File.ReadAllBytes(path);
        File.WriteAllText(Path.Combine(fixture.Root, AgentAuditLog.FolderName), "blocked");
        var result = Run(fixture.Root, "ha", state);
        Assert.Equal(1, result.Code);
        Assert.Contains("audit", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal("fixture-token-retained", HaTokenStore.Load(fixture.Root));
    }

    [Theory]
    [InlineData("off"), InlineData("on")]
    public void Extra_arguments_do_not_change_configuration_or_create_audit_evidence(string state)
    {
        using var fixture = new Fixture();
        var path = Configure(fixture.Root);
        var before = File.ReadAllBytes(path);
        Assert.Equal(2, Run(fixture.Root, "ha", state, "unexpected").Code);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, AgentAuditLog.FolderName)));
    }

    [Theory]
    [InlineData("token"), InlineData("disposable"), InlineData("baseUrl")]
    public void On_does_not_bypass_the_connector_startup_guards(string missing)
    {
        using var fixture = new Fixture();
        var path = Configure(fixture.Root, enabled: false);
        if (missing == "token") { HaTokenStore.Clear(fixture.Root); }
        else
        {
            var root = JsonNode.Parse(File.ReadAllText(path))!;
            root["homeAssistant"]!.AsObject().Remove(missing);
            File.WriteAllText(path, root.ToJsonString());
        }
        var before = File.ReadAllBytes(path);
        var result = Run(fixture.Root, "ha", "on");
        Assert.Equal(1, result.Code);
        Assert.NotEmpty(result.Error);
        Assert.Equal(before, File.ReadAllBytes(path));
        var (rows, complete) = GateAuditProjection.Load(fixture.Root);
        Assert.True(complete);
        Assert.Equal(["requested", "refused"], rows.Select(row => row.Outcome));
        Assert.Equal(rows[0].Request, rows[1].Request);
    }

    [Theory]
    [InlineData("set", "true", false), InlineData("set", "false", true), InlineData("unset", null, true)]
    public void Generic_config_changes_cannot_bypass_the_audited_connection_control(string verb, string? value, bool enabled)
    {
        using var fixture = new Fixture();
        var path = Configure(fixture.Root, enabled);
        var before = File.ReadAllBytes(path);
        var error = new StringWriter();
        Assert.Equal(2, ConfigCommands.Run(value is null ? ["config", verb, "homeAssistant.enabled"]
            : ["config", verb, "homeAssistant.enabled", value], fixture.Root, new StringWriter(), error));
        Assert.Contains("ha off", error.ToString());
        Assert.Contains("ha on", error.ToString());
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, AgentAuditLog.FolderName)));
    }

    [Fact]
    public void A_real_terminal_audit_failure_reports_the_saved_setting_without_claiming_a_completed_transition()
    {
        using var fixture = new Fixture();
        Configure(fixture.Root);
        var audit = Path.Combine(fixture.Root, AgentAuditLog.FolderName);
        var held = audit + ".held";
        var output = new OnSaveWriter(() => { Directory.Move(audit, held); File.WriteAllText(audit, "blocked"); });
        var error = new StringWriter();
        Assert.Equal(1, HaCommands.Run(["ha", "off"], fixture.Root, () => null, output, error, true, () => null));
        Assert.False(HostSettings.Load(fixture.Root).Settings.HomeAssistant.Enabled);
        Assert.Contains("setting was saved", error.ToString());
        Assert.Contains("terminal audit is incomplete", error.ToString());
        Assert.Equal("fixture-token-retained", HaTokenStore.Load(fixture.Root));
        File.Delete(audit);
        Directory.Move(held, audit);
        Assert.Equal("requested", Assert.Single(GateAuditProjection.Load(fixture.Root).Rows).Outcome);
    }

    [Theory]
    [InlineData("off"), InlineData("on")]
    public void Repeating_a_control_keeps_the_same_state_and_separately_correlates_each_audited_request(string state)
    {
        using var fixture = new Fixture();
        var path = Configure(fixture.Root, enabled: state == "off");
        Assert.Equal(0, Run(fixture.Root, "ha", state).Code);
        var before = File.ReadAllBytes(path);
        Assert.Equal(0, Run(fixture.Root, "ha", state).Code);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal("fixture-token-retained", HaTokenStore.Load(fixture.Root));
        var (rows, complete) = GateAuditProjection.Load(fixture.Root);
        Assert.True(complete);
        Assert.Equal(["requested", $"configured-{state}", "requested", $"configured-{state}"], rows.Select(row => row.Outcome));
        Assert.Equal(rows[0].Request, rows[1].Request);
        Assert.Equal(rows[2].Request, rows[3].Request);
        Assert.NotEqual(rows[0].Request, rows[2].Request);
    }

    sealed class OnSaveWriter(Action saved) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value?.StartsWith("Set homeAssistant.enabled.", StringComparison.Ordinal) == true) { saved(); }
        }
    }
}
