using System.Text.Json;
using AgentBridge.Host;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class AgentLaunchGateTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-launch-policy-").FullName;
    const string DefaultLimits = """
        {"launchesPerOriginPerHour":3,"launchesPerMachinePerHour":10,
         "liveAgentLaunched":6,"agentLaunchedIdleHours":2}
        """;

    public void Dispose() => Directory.Delete(folder, true);

    void Write(string text) => File.WriteAllText(Path.Combine(folder, HostSettings.FileName), text);
    static string Config(string limits, string launch = """{"enabled":true}""") =>
        """{"agents":{"enabled":true,"launch":""" + launch + ""","limits":""" + limits + "}}";

    // Phase 1 (owner, Dec 13 16:24): with restrictions off the agents' launch options offer every approved workspace the person has not
    // excluded, plain ones too, since an ungranted launch may use them; with restrictions on only isolated ones, as a grant needs.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Agents_are_offered_plain_workspaces_only_while_restrictions_are_off(bool restrictions)
    {
        Write("""{"agents":{"enabled":true,"restrictions":""" + (restrictions ? "\"on\"" : "\"off\"")
            + ""","inbound":{"local":{"launch":{"workspaces":"approved","permissions":"ask","agents":["copilot"]}},"exclude":{"workspaces":["secret"]}}}}""");
        var offered = new AgentBridge.Protocol.LaunchOptions { Defaults = new() { Permissions = "ask" },
            Workspaces = [new() { Label = "repos", Path = "unused" }, new() { Label = "ab", Path = "unused", Isolate = true },
                new() { Label = "secret", Path = "unused" }] };
        var projected = JsonSerializer.SerializeToElement(new AgentLaunchGate(folder).ProjectOptions(offered));
        var labels = projected.GetProperty("workspaces").EnumerateArray().Select(w => w.GetProperty("Label").GetString()).ToArray();
        Assert.Equal(restrictions ? ["ab"] : ["repos", "ab"], labels);
    }

    [Fact]
    public void A_launch_over_the_hourly_cap_returns_the_named_refusal_and_an_audit_line()
    {
        Write(Config(DefaultLimits));
        Directory.CreateDirectory(Path.Combine(folder, AgentAuditLog.FolderName));
        var gate = new AgentLaunchGate(folder);
        const string principal = "agent:machine/parent";
        for (var i = 0; i < 3; i++) { Assert.True(gate.CheckLaunch(principal, Guid.NewGuid().ToString("D"), "hash").Allowed); }
        var request = Guid.NewGuid().ToString("D");

        var refusal = gate.CheckLaunch(principal, request, "hash");

        Assert.False(refusal.Allowed);
        Assert.Equal("rate-limited", refusal.Reason);
        Assert.InRange(refusal.RetryAfterSeconds, 1, 3600);
        var row = JsonSerializer.Deserialize<JsonElement>(Assert.Single(File.ReadAllLines(
            Assert.Single(Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "launches-*.jsonl"))).Skip(1)));
        Assert.Equal(principal, row.GetProperty("principal").GetString());
        Assert.Equal(request, row.GetProperty("request").GetString());
        Assert.Equal("refused", row.GetProperty("outcome").GetString());
        Assert.Contains("rate-limited", row.GetProperty("reason").GetString());
    }

    [Fact]
    public void Rate_limited_launch_floods_have_bounded_audits_and_counted_minute_summaries()
    {
        Write(Config(DefaultLimits));
        var clock = new FakeTimeProvider();
        var gate = new AgentLaunchGate(folder, () => clock.GetUtcNow(), clock);
        for (var i = 0; i < 3; i++) { Assert.True(gate.CheckLaunch("agent:machine/parent", Guid.NewGuid().ToString("D"), "hash").Allowed); }
        void Refused() => Assert.Equal("rate-limited", gate.CheckLaunch("agent:machine/parent", Guid.NewGuid().ToString("D"), "hash").Reason);
        string[] Rows() => File.ReadAllLines(Assert.Single(Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "launches-*.jsonl"))).Skip(1).ToArray();

        for (var i = 0; i < 100; i++) { Refused(); }

        Assert.Equal(60, Rows().Length);
        clock.Advance(TimeSpan.FromSeconds(59));
        Refused();
        Assert.Equal(60, Rows().Length);
        clock.Advance(TimeSpan.FromSeconds(1));
        Refused();
        Assert.Equal(61, Rows().Length);
        Assert.Equal("42 additional launch or stop attempts were refused",
            JsonSerializer.Deserialize<JsonElement>(Rows()[^1]).GetProperty("reason").GetString());
    }

    [Fact]
    public void Attempt_cap_audits_include_the_attempt_limit_and_never_copy_an_invalid_request()
    {
        Write(Config(DefaultLimits.Replace("}", ""","launchAttemptsPerOriginPerHour":1}""")));
        var gate = new AgentLaunchGate(folder);
        Assert.True(gate.CheckLaunch("agent:machine/parent", Guid.NewGuid().ToString("D"), "hash").Allowed);

        Assert.Equal("rate-limited", gate.CheckLaunch("agent:machine/parent", @"C:\private\request", "hash").Reason);

        var row = JsonSerializer.Deserialize<JsonElement>(File.ReadAllLines(
            Assert.Single(Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "launches-*.jsonl")))[^1]);
        Assert.Contains("attempts 1 per agent", row.GetProperty("reason").GetString());
        Assert.True(Guid.TryParse(row.GetProperty("request").GetString(), out _));
        Assert.DoesNotContain("private", row.GetRawText());
    }

    [Fact]
    public void A_fourth_launch_by_one_agent_in_an_hour_and_the_eleventh_on_the_machine_are_refused_rate_limited_with_retry_seconds()
    {
        var now = DateTimeOffset.UtcNow;
        var gate = new AgentLaunchGate(folder, () => now);
        Write(Config(DefaultLimits));
        for (var i = 0; i < 3; i++) { Assert.True(gate.CheckLaunch("a", $"r{i}", "hash").Allowed); gate.LaunchFinished("a", $"r{i}"); }
        now = now.AddSeconds(10);
        var own = gate.CheckLaunch("a", "fourth", "hash");
        Assert.False(own.Allowed);
        Assert.Equal("rate-limited", own.Reason);
        Assert.Equal(3590, own.RetryAfterSeconds);
        for (var i = 0; i < 7; i++) { Assert.True(gate.CheckLaunch($"o{i}", "r", "hash").Allowed); gate.LaunchFinished($"o{i}", "r"); }
        var machine = gate.CheckLaunch("another", "eleventh", "hash");
        Assert.False(machine.Allowed);
        Assert.Equal("rate-limited", machine.Reason);
        Assert.Equal(3590, machine.RetryAfterSeconds);
        now = now.AddSeconds(3590);
        Assert.True(gate.CheckLaunch("a", "after-expiry", "hash").Allowed);
    }

    [Fact]
    public void The_same_request_id_and_hash_spends_the_cap_once_and_a_different_hash_with_the_same_id_is_refused_and_counted()
    {
        var gate = new AgentLaunchGate(folder);
        var settings = DefaultLimits.Replace(":3", ":2").Replace("}", ""","launchAttemptsPerOriginPerHour":3}""");
        Write(Config(settings));
        Assert.True(gate.CheckLaunch("a", "r", "original").Allowed);
        for (var i = 0; i < 25; i++)
        {
            var repeat = gate.CheckLaunch("a", "r", "original");
            Assert.False(repeat.Allowed);
            Assert.True(repeat.Duplicate);
        }
        for (var i = 0; i < 2; i++)
        {
            var mismatch = gate.CheckLaunch("a", "r", "changed");
            Assert.False(mismatch.Allowed);
            Assert.False(mismatch.Duplicate);
            Assert.Equal("requestReused", mismatch.Reason);
        }
        var exhausted = gate.CheckLaunch("a", "r", "changed");
        Assert.Equal("rate-limited", exhausted.Reason);
        Assert.InRange(exhausted.RetryAfterSeconds, 1, 3600);
        Assert.True(gate.CheckLaunch("a", "r", "original").Duplicate);
        Assert.True(gate.CheckLaunch("other", "r", "changed").Allowed);
        Write(Config(settings.Replace("Hour\":3", "Hour\":20")));
        Assert.True(gate.CheckLaunch("a", "second", "hash").Allowed);
        Assert.Equal("rate-limited", gate.CheckLaunch("a", "third", "hash").Reason);
    }

    [Fact]
    public void Lowering_a_live_cap_keeps_its_hits_and_waits_until_enough_of_them_expire()
    {
        var now = DateTimeOffset.UtcNow;
        var gate = new AgentLaunchGate(folder, () => now);
        Write(Config(DefaultLimits));
        Assert.True(gate.CheckLaunch("a", "first", "hash").Allowed);
        now = now.AddMinutes(1);
        Assert.True(gate.CheckLaunch("a", "second", "hash").Allowed);
        now = now.AddMinutes(1);
        Write(Config(DefaultLimits.Replace(":3", ":1")));
        Assert.Equal(3540, gate.CheckLaunch("a", "third", "hash").RetryAfterSeconds);
        now = now.AddMinutes(59);
        Assert.True(gate.CheckLaunch("a", "after-expiry", "hash").Allowed);
        Write(Config(DefaultLimits.Replace(":3", ":0")));
        Assert.False(gate.CheckLaunch("other", "bad-policy", "hash").Allowed);
        Write(Config(DefaultLimits, """{"enabled":false}"""));
        Assert.False(gate.CheckLaunch("other", "disabled", "hash").Allowed);
    }

    [Fact]
    public void An_absent_attempt_setting_defaults_to_twenty_and_a_lower_setting_applies_without_restart()
    {
        var gate = new AgentLaunchGate(folder);
        Write(Config(DefaultLimits));
        Assert.True(gate.CheckLaunch("a", "r", "hash").Allowed);
        for (var i = 0; i < 19; i++)
        {
            Assert.Equal("requestReused", gate.CheckLaunch("a", "r", "changed").Reason);
        }
        Assert.Equal("rate-limited", gate.CheckLaunch("a", "r", "changed").Reason);
        Assert.True(gate.CheckLaunch("other", "r", "hash").Allowed);
        Write(Config(DefaultLimits.Replace("}", ""","launchAttemptsPerOriginPerHour":1}""")));
        Assert.Equal("rate-limited", gate.CheckLaunch("other", "r", "changed").Reason);
        Assert.True(gate.CheckLaunch("other", "r", "hash").Duplicate);
    }

    // Phase 1 (owner, Dec 13): launch is on unless the person states it off, and the policy gate says why when it is.
    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{"agents":{"enabled":true}}""", true)]
    [InlineData("""{"agents":{"enabled":true,"launch":{"enabled":false}}}""", false)]
    public void Launch_is_on_by_default_and_off_only_when_stated_and_the_policy_gate_says_why(string text, bool allowed)
    {
        Write(text);
        var result = new AgentLaunchGate(folder).CheckPolicy();
        Assert.Equal(allowed, result.Allowed);
        if (!allowed) { Assert.Contains("agents.launch.enabled", result.Reason); Assert.Null(result.Limits); }
    }

    [Fact]
    public void Disabled_installations_keep_the_existing_hourly_defaults_and_explicit_lower_settings()
    {
        // No config: Phase 1's default is on (owner, Dec 13), with the hourly defaults.
        Assert.True(new AgentLaunchGate(folder).CheckPolicy().Allowed);
        var defaults = HostSettings.Load(folder).Settings.Agents.Limits;
        Assert.Equal((3, 10), (defaults.LaunchesPerOriginPerHour, defaults.LaunchesPerMachinePerHour));
        Write(Config("""{"launchesPerOriginPerHour":1,"launchesPerMachinePerHour":4}""", """{"enabled":false}"""));
        var settings = HostSettings.Load(folder).Settings;
        Assert.Empty(settings.AgentsProblems);
        Assert.Equal((1, 4), (settings.Agents.Limits.LaunchesPerOriginPerHour, settings.Agents.Limits.LaunchesPerMachinePerHour));
        Assert.False(new AgentLaunchGate(folder).CheckPolicy().Allowed);
    }

    [Fact]
    public void Approved_defaults_are_loaded_and_the_same_gate_reads_limit_changes_and_disable_at_once()
    {
        var gate = new AgentLaunchGate(folder);
        Write(Config(DefaultLimits));
        var defaults = gate.CheckPolicy();
        Assert.True(defaults.Allowed, defaults.Reason);
        Assert.Equal((3, 10, 6, 2), (defaults.Limits!.LaunchesPerOriginPerHour,
            defaults.Limits.LaunchesPerMachinePerHour, defaults.Limits.LiveAgentLaunched,
            defaults.Limits.AgentLaunchedIdleHours));
        Write(Config(DefaultLimits.Replace(":3", ":1").Replace(":10", ":4").Replace(":6", ":2").Replace(":2}", ":1}")));
        var changed = gate.CheckPolicy();
        Assert.True(changed.Allowed, changed.Reason);
        Assert.Equal((1, 4, 2, 1), (changed.Limits!.LaunchesPerOriginPerHour, changed.Limits.LaunchesPerMachinePerHour,
            changed.Limits.LiveAgentLaunched, changed.Limits.AgentLaunchedIdleHours));
        Write(Config(DefaultLimits.Replace(":3", ":0")));
        Assert.False(gate.CheckPolicy().Allowed);
        Write(Config(DefaultLimits));
        Assert.True(gate.CheckPolicy().Allowed);
        Write(Config(DefaultLimits, """{"enabled":false}"""));
        Assert.False(gate.CheckPolicy().Allowed);
    }

    [Theory]
    [InlineData("launchesPerOriginPerHour", "0")]
    [InlineData("launchesPerOriginPerHour", "61")]
    [InlineData("launchesPerMachinePerHour", "-1")]
    [InlineData("launchesPerMachinePerHour", "61")]
    [InlineData("liveAgentLaunched", "61")]
    [InlineData("liveAgentLaunched", "\"6\"")]
    [InlineData("agentLaunchedIdleHours", "25")]
    [InlineData("agentLaunchedIdleHours", "1.5")]
    [InlineData("agentLaunchedIdleHours", "null")]
    [InlineData("agentLaunchedIdleHours", "true")]
    [InlineData("liveAgentLaunched", null)]
    [InlineData("launchesPerOriginPerHour", null)]
    [InlineData("launchesPerMachinePerHour", null)]
    [InlineData("agentLaunchedIdleHours", null)]
    [InlineData("launchAttemptsPerOriginPerHour", "0")]
    [InlineData("launchAttemptsPerOriginPerHour", "-1")]
    [InlineData("launchAttemptsPerOriginPerHour", "121")]
    [InlineData("launchesPerOriginPerHour", "2147483648")]
    [InlineData("launchAttemptsPerOriginPerHour", "1.5")]
    [InlineData("launchAttemptsPerOriginPerHour", "\"20\"")]
    [InlineData("launchAttemptsPerOriginPerHour", "null")]
    [InlineData("launchAttemptsPerOriginPerHour", "true")]
    [InlineData("launchAttemptsPerOriginPerHour", "{}")]
    [InlineData("launchAttemptsPerOriginPerHour", "[]")]
    public void A_bad_or_missing_limit_is_reported_at_load_and_never_admitted(string key, string? value)
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(DefaultLimits)!;
        if (value is null) { values.Remove(key); }
        else { values[key] = JsonSerializer.Deserialize<JsonElement>(value); }
        // A missing limit is required only with restrictions on (#6382); a stated bad value refuses either way.
        Write(Config(JsonSerializer.Serialize(values)).Replace("\"enabled\":true,\"launch\"", "\"enabled\":true,\"restrictions\":\"on\",\"launch\""));
        var settings = HostSettings.Load(folder).Settings;
        Assert.Contains(settings.AgentsProblems, p => p.Contains($"agents.limits.{key}"));
        var result = new AgentLaunchGate(folder).CheckPolicy();
        Assert.False(result.Allowed);
        Assert.Contains($"agents.limits.{key}", result.Reason);
        Assert.Null(result.Limits);
        Assert.False(new AgentLaunchGate(folder).CheckLaunch("a", "r", "hash").Allowed);
    }

    [Theory]
    [InlineData("""{"agents":{"enabled":true,"launch":{"enabled":true}}}""")]
    [InlineData("""{"agents":{"enabled":true,"restrictions":"off","launch":{"enabled":true},"limits":{"launchesPerOriginPerHour":5}}}""")]
    public void With_restrictions_off_missing_limits_take_their_defaults_and_launch_is_on(string config)
    {
        Write(config);
        Assert.Empty(HostSettings.Load(folder).Settings.AgentsProblems);
        var result = new AgentLaunchGate(folder).CheckPolicy();
        Assert.True(result.Allowed, result.Reason);
        Assert.Equal((10, 6, 2), (result.Limits!.LaunchesPerMachinePerHour, result.Limits.LiveAgentLaunched, result.Limits.AgentLaunchedIdleHours));
        Write("""{"agents":{"enabled":true,"launch":{"enabled":true},"limits":{"liveAgentLaunched":0}}}""");
        Assert.False(new AgentLaunchGate(folder).CheckPolicy().Allowed);
    }

    [Fact]
    public void Explicit_fleet_scale_ceilings_are_accepted_without_changing_defaults()
    {
        Write(Config("""{"launchesPerOriginPerHour":60,"launchesPerMachinePerHour":60,"liveAgentLaunched":60,"agentLaunchedIdleHours":24,"launchAttemptsPerOriginPerHour":120}"""));
        var result = new AgentLaunchGate(folder).CheckPolicy();
        Assert.True(result.Allowed, result.Reason);
        Assert.Equal((60, 60, 60, 24, 120), (result.Limits!.LaunchesPerOriginPerHour,
            result.Limits.LaunchesPerMachinePerHour, result.Limits.LiveAgentLaunched,
            result.Limits.AgentLaunchedIdleHours, result.Limits.LaunchAttemptsPerOriginPerHour));
    }

    [Theory]
    [InlineData(4, 60, 60, "rate-limited")]
    [InlineData(60, 11, 60, "rate-limited")]
    [InlineData(60, 60, 7, "live-limit")]
    public void Raised_caps_admit_above_old_defaults_and_enforce_the_configured_boundary(int origin, int machine, int live, string reason)
    {
        Write(Config($$"""{"launchesPerOriginPerHour":{{origin}},"launchesPerMachinePerHour":{{machine}},"liveAgentLaunched":{{live}},"agentLaunchedIdleHours":2}"""));
        var gate = new AgentLaunchGate(folder);
        var count = Math.Min(origin, Math.Min(machine, live));
        for (var i = 0; i < count; i++) { Assert.True(gate.CheckLaunch("a", $"r{i}", "hash").Allowed); }
        Assert.StartsWith(reason, gate.CheckLaunch("a", "over", "hash").Reason);
        Write(Config(DefaultLimits));
        Assert.False(gate.CheckLaunch("a", "lowered", "hash").Allowed);
        Write(Config("""{"launchesPerOriginPerHour":60,"launchesPerMachinePerHour":60,"liveAgentLaunched":60,"agentLaunchedIdleHours":2}"""));
        Assert.True(gate.CheckLaunch("a", "raised-again", "hash").Allowed);
        var rows = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "launches-*.jsonl")));
        Assert.Contains(reason, rows);
    }

    [Fact]
    public void A_person_can_raise_the_attempt_budget_above_twenty_without_resetting_its_history()
    {
        var gate = new AgentLaunchGate(folder);
        Write(Config(DefaultLimits.Replace("}", ""","launchAttemptsPerOriginPerHour":21}""")));
        Assert.True(gate.CheckLaunch("a", "r", "hash").Allowed);
        for (var i = 0; i < 20; i++) { Assert.Equal("requestReused", gate.CheckLaunch("a", "r", "changed").Reason); }
        Assert.Equal("rate-limited", gate.CheckLaunch("a", "r", "changed").Reason);
        Write(Config(DefaultLimits));
        Assert.Equal("rate-limited", gate.CheckLaunch("a", "r", "changed").Reason);
    }

    [Theory]
    [InlineData("""{"agents":{"enabled":true,"restrictions":"on","launch":{"enabled":true}}}""", "agents.limits")]
    [InlineData("""{"agents":{"enabled":true,"launch":{"enabled":true},"limits":null}}""", "agents.limits")]
    [InlineData("""{"agents":{"enabled":true,"launch":{"enabled":"true"}}}""", "agents.launch.enabled")]
    [InlineData("""{"agents":{"enabled":true,"launch":true}}""", "agents.launch")]
    [InlineData("""{"agents":null}""", "agents.launch.enabled")]
    [InlineData("{", "config.json")]
    [InlineData("""{"version":2}""", "version")]
    public void Unreadable_policy_never_grants_launch_and_includes_a_reason(string text, string reason)
    {
        Write(text);
        var result = new AgentLaunchGate(folder).CheckPolicy();
        Assert.False(result.Allowed);
        Assert.Contains(reason, result.Reason);
        Assert.Null(result.Limits);
    }

    // #9067 (owner u74): with restrictions off a problem that does not turn agents or launch off is said in config show but launches.
    [Theory]
    [InlineData("off", true)]
    [InlineData("on", false)]
    public void An_unknown_agents_key_refuses_launch_only_while_restrictions_are_on(string restrictions, bool allowed)
    {
        Write(Config(DefaultLimits).Replace("\"agents\":{\"enabled\":true", $"\"agents\":{{\"restrictions\":\"{restrictions}\",\"futureKey\":1,\"enabled\":true"));
        var result = new AgentLaunchGate(folder).CheckPolicy();
        Assert.Equal(allowed, result.Allowed);
        if (!allowed) { Assert.Contains("agents.futureKey", result.Reason); }
    }

    // #9075 P1: an exclusion list that cannot be read fails closed with restrictions off too; an empty list would admit the excluded workspace.
    [Theory]
    [InlineData("""["secret",1]""")]
    [InlineData("\"secret\"")]
    [InlineData("null")]
    public void A_malformed_workspace_exclusion_refuses_launch_with_restrictions_off(string workspaces)
    {
        Write(Config(DefaultLimits).Replace("\"agents\":{\"enabled\":true",
            "\"agents\":{\"restrictions\":\"off\",\"inbound\":{\"exclude\":{\"workspaces\":" + workspaces + "}},\"enabled\":true"));
        var result = new AgentLaunchGate(folder).CheckPolicy();
        Assert.False(result.Allowed);
        Assert.Contains("agents.inbound.exclude.workspaces", result.Reason);
        Assert.Equal(AgentPolicy.Off, HostSettings.CurrentLaunchAgents(folder).Policy);
        // #6840: the launch is refused by the policy itself; restrictions keep the last valid setting (here none yet, so the Phase-1 default).
        Assert.True(HostSettings.LaunchRestrictionsOff(folder));
    }

    // #9075 review: a workspace entry left out of launch.workspaces could not be matched to an exclusion, so while one is set it blocks.
    [Theory]
    [InlineData("""["Secret"]""", true)]
    [InlineData("[]", false)]
    public void A_left_out_workspace_entry_blocks_launch_while_an_exclusion_is_set(string excluded, bool blocks)
    {
        Write("""{"launch":{"workspaces":[{"path":"C:\\secret","label":"Secret","isolate":"true"}]},"agents":{"restrictions":"off","enabled":true,"launch":{"enabled":true},"inbound":{"exclude":{"workspaces":""" + excluded + "}}}}");
        var (settings, problem) = HostSettings.Load(folder);
        Assert.Null(problem);
        Assert.Equal(blocks, settings.LaunchProblemsBlocking.Any(p => p.StartsWith("launch.workspaces[0]", StringComparison.Ordinal)));
    }

    // #9075 P2c: a malformed agents switch is a settings problem that refuses launch, not a silent kill switch; explicit false stays one.
    [Theory]
    [InlineData("\"yes\"", "true", "agents.enabled", true)]
    [InlineData("true", "\"yes\"", "agents.launch.enabled", true)]
    [InlineData("true", "false", "agents.launch.enabled", false)]
    public void A_malformed_agents_switch_refuses_as_settings_and_false_stays_the_kill_switch(string enabled, string launch, string key, bool malformed)
    {
        Write(Config(DefaultLimits, "{\"enabled\":" + launch + "}").Replace("\"agents\":{\"enabled\":true", "\"agents\":{\"restrictions\":\"off\",\"enabled\":" + enabled));
        var result = new AgentLaunchGate(folder).CheckPolicy();
        Assert.False(result.Allowed);
        Assert.Contains(key, result.Reason);
        var problem = HostSettings.CurrentLaunchAgents(folder).Problem;
        if (malformed) { Assert.Contains("agent launch is refused", problem); }
        else { Assert.Null(problem); }
    }

    // #9075 P2a: a grantless launch reads restrictions as launch does; an unknown key keeps them off, restrictions "on" turns them on, and
    // (#6840) a fatal problem read first keeps the Phase-1 default.
    [Theory]
    [InlineData("\"agents\":{\"restrictions\":\"off\",\"futureKey\":1,\"enabled\":true", true)]
    [InlineData("\"agents\":{\"restrictions\":\"on\",\"futureKey\":1,\"enabled\":true", false)]
    [InlineData("\"agents\":{\"restrictions\":\"off\",\"enabled\":\"yes\"", true)]
    public void Launch_restrictions_stay_off_through_an_unknown_agents_key(string agents, bool off)
    {
        Write(Config(DefaultLimits).Replace("\"agents\":{\"enabled\":true", agents));
        Assert.Equal(off, HostSettings.LaunchRestrictionsOff(folder));
        Assert.Equal(off, HostSettings.RestrictionsOff(folder));
    }

    [Fact]
    public void The_master_switch_and_an_unreadable_file_each_refuse_a_previously_valid_policy()
    {
        var gate = new AgentLaunchGate(folder);
        Write(Config(DefaultLimits).Replace("\"agents\":{\"enabled\":true", "\"agents\":{\"enabled\":false"));
        Assert.Contains("agents.enabled", gate.CheckPolicy().Reason);
        File.Delete(Path.Combine(folder, HostSettings.FileName));
        Directory.CreateDirectory(Path.Combine(folder, HostSettings.FileName));
        var unreadable = gate.CheckPolicy();
        Assert.False(unreadable.Allowed);
        Assert.Contains("could not be read", unreadable.Reason);
    }
}
