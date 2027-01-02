using AgentBridge.Host;
using Xunit;

public sealed class AgentPolicyTests
{
    static HostSettings Parse(string json) => HostSettings.Parse(json, "config.json").Settings;

    // #6840: a bad agents key is said in host.status, naming the key, for the app beside the host.
    [Fact]
    public void Host_status_names_a_bad_agents_key_and_says_nothing_when_clean()
    {
        var folder = Directory.CreateTempSubdirectory("ab-agentscfg-").FullName;
        try
        {
            var control = new HostControl(new HostControlOptions
            {
                Profile = "test", Folder = folder, Version = "0.1.0", Machine = new("test", "Test", "windows", "0.1.0"),
                Running = new(true), SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => { },
                Stop = () => { }, Restart = () => { },
            });
            File.WriteAllText(Path.Combine(folder, "config.json"), """{ "version": 1, "agents": { "restrictions": "yes" } }""");
            var said = control.Status().AgentsConfig;
            Assert.NotNull(said);
            Assert.Contains("agents.restrictions", said);
            Assert.Contains("agent-bridge-host config show", said);
            File.WriteAllText(Path.Combine(folder, "config.json"), """{ "version": 1, "agents": { "restrictions": "off" } }""");
            Assert.Null(control.Status().AgentsConfig);
        }
        finally { Directory.Delete(folder, true); }
    }

    // Phase 1 (owner, Dec 13): a stated switch always stands; with restrictions on, an unstated one is off.
    [Theory]
    [InlineData("""{ "version": 1, "agents": { "chiefRole": "chief" } }""", true, true)]
    [InlineData("""{ "version": 1, "agents": { "enabled": false } }""", false, true)]
    [InlineData("""{ "version": 1, "agents": { "launch": { "enabled": false } } }""", true, false)]
    [InlineData("""{ "version": 1, "agents": { "restrictions": "on" } }""", false, false)]
    public void Unstated_agent_switches_are_on_in_phase_1_and_a_persons_stated_value_stands(string json, bool enabled, bool launch)
    {
        var s = Parse(json);
        Assert.Equal((enabled, launch), (s.Agents.Enabled, s.Agents.LaunchEnabled));
    }

    // Phase 1 (owner, Dec 13): no agents section, or no config at all, is agents and launch on; every grant stays off.
    [Fact]
    public void An_absent_agents_section_turns_agents_and_launch_on_with_every_grant_off_and_the_default_limits()
    {
        var s = Parse("""{ "version": 1 }""");
        Assert.True(s.Agents.Enabled && s.Agents.LaunchEnabled);
        Assert.Equal(AgentPolicy.Default, HostSettings.Load(Path.Combine(Path.GetTempPath(), "ab-none-" + Guid.NewGuid().ToString("N"))).Item1.Agents);
        Assert.Equal(AgentInboundPolicy.Off, s.Agents.InboundLocal);
        Assert.Equal(AgentInboundPolicy.Off, s.Agents.InboundRemote);
        Assert.False(s.Agents.OutboundRemote);
        Assert.Equal("none", s.Agents.InboundRemote.Read);
        Assert.Null(s.Agents.InboundLocal.Launch);
        Assert.Equal(AgentPolicyLimits.Default, s.Agents.Limits);
        Assert.Equal((3, 20, 60, 6, 12, 3, 10), (s.Agents.Limits.MaxDepth, s.Agents.Limits.ConversationMessages, s.Agents.Limits.ConversationMinutes, s.Agents.Limits.PerPairPerMinute, s.Agents.Limits.PerTargetPerMinute, s.Agents.Limits.LaunchesPerOriginPerHour, s.Agents.Limits.LaunchesPerMachinePerHour));
        Assert.Empty(s.AgentsProblems);
    }

    [Theory]
    [InlineData("""{ "version": 1 }""", true)]
    [InlineData("""{ "agents": { "restrictions": "off" } }""", true)]
    [InlineData("""{ "agents": { "restrictions": "on" } }""", false)]
    // #6840: a typo never turns the Phase-2 gates back on. A bad restrictions value reads as the Phase-1 default and is said;
    // an unknown key or a value read the narrower way leaves them off; an unreadable policy read first is the Phase-1 default too.
    [InlineData("""{ "agents": { "restrictions": "maybe" } }""", true)]
    [InlineData("""{ "agents": { "credentialDays": 0 } }""", true)]
    [InlineData("""{ "agents": { "futureKey": 1 } }""", true)]
    [InlineData("""{ "agents": { "restrictions": "on", "futureKey": 1 } }""", false)]
    [InlineData("""{ "agents": { "enabled": "yes" } }""", true)]
    [InlineData("""{ "agents": 1 }""", true)]
    [InlineData("""{ "agents": """, true)]
    public void Restrictions_default_off_and_only_on_turns_them_on(string json, bool off)
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, HostSettings.FileName), json);
            Assert.Equal(off, HostSettings.RestrictionsOff(folder));
            Assert.Equal(off, HostSettings.CurrentAgentMessaging(folder).RestrictionsOff);
            Assert.Equal(off, HostSettings.LaunchRestrictionsOff(folder));
        }
        finally { Directory.Delete(folder, true); }
    }

    // #6840 done-when 2: a parse problem keeps the last valid setting and never flips to restricted; the kill switches fail closed on their own.
    [Theory]
    [InlineData("off", true)]
    [InlineData("on", false)]
    public void An_unreadable_policy_keeps_the_last_valid_restrictions(string last, bool off)
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(folder, HostSettings.FileName);
            File.WriteAllText(path, $$"""{ "agents": { "restrictions": "{{last}}" } }""");
            Assert.Equal(off, HostSettings.RestrictionsOff(folder));
            foreach (var broken in new[] { """{ "agents": """, """{ "agents": 1 }""", """{ "agents": { "enabled": "yes" } }""" })
            {
                File.WriteAllText(path, broken);
                Assert.Equal(off, HostSettings.RestrictionsOff(folder));
                Assert.Equal(off, HostSettings.LaunchRestrictionsOff(folder));
                Assert.Equal(off, HostSettings.CurrentAgentMessaging(folder).RestrictionsOff);
            }
        }
        finally { Directory.Delete(folder, true); }
    }

    // #9679 review: every successful read of the folder's file is the last valid setting, whichever reader made it, so a stale "on" never
    // comes back after another reader saw "off".
    [Theory]
    [InlineData("Load")]
    [InlineData("CurrentAgents")]
    [InlineData("CurrentLaunchAgents")]
    public void Any_successful_read_is_the_last_valid_restrictions(string reader)
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(folder, HostSettings.FileName);
            File.WriteAllText(path, """{ "agents": { "restrictions": "on" } }""");
            Assert.False(HostSettings.RestrictionsOff(folder));
            File.WriteAllText(path, """{ "agents": { "restrictions": "off" } }""");
            _ = reader switch
            {
                "Load" => HostSettings.Load(folder).Problem,
                "CurrentAgents" => HostSettings.CurrentAgents(folder).Problem,
                _ => HostSettings.CurrentLaunchAgents(folder).Problem,
            };
            File.WriteAllText(path, """{ "agents": """);
            Assert.True(HostSettings.RestrictionsOff(folder));
        }
        finally { Directory.Delete(folder, true); }
    }

    // #9679 review: a read and its record are one step, so two readers can't record in the reverse of the order they read in.
    [Fact]
    public async Task Concurrent_reads_record_in_the_order_they_read()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        var key = Path.GetFullPath(folder);
        using var firstRead = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var held = 0;
        HostSettings.AfterReadForTest = k =>
        {
            if (k == key && Interlocked.Exchange(ref held, 1) == 0) { firstRead.Set(); release.Wait(TimeSpan.FromSeconds(30)); }
        };
        try
        {
            var path = Path.Combine(folder, HostSettings.FileName);
            File.WriteAllText(path, """{ "agents": { "restrictions": "on" } }""");
            var first = Task.Run(() => HostSettings.Load(folder));
            Assert.True(firstRead.Wait(TimeSpan.FromSeconds(30)), "the first read");
            File.WriteAllText(path, """{ "agents": { "restrictions": "off" } }""");
            var second = Task.Run(() => HostSettings.Load(folder));
            // The second read waits for the first to record; if it could not wait it would finish here and be overwritten by the stale "on".
            await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(300)));
            release.Set();
            await Task.WhenAll(first, second);
            File.WriteAllText(path, """{ "agents": """);
            Assert.True(HostSettings.RestrictionsOff(folder));
        }
        finally
        {
            HostSettings.AfterReadForTest = null;
            release.Set();
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void A_bad_restrictions_value_is_said_by_its_key()
    {
        var s = Parse("""{ "agents": { "restrictions": "maybe" } }""");
        Assert.False(s.Agents.Restrictions);
        Assert.Contains("agents.restrictions is not one of off, on, so it is off", s.AgentsProblems);
    }

    [Fact]
    public void A_full_valid_section_is_read_as_written()
    {
        var s = Parse("""
        { "agents": { "enabled": true, "credentialDays": 3,
          "issue": { "launched": "read+reply+launch", "adopted": "read+reply" },
          "outbound": { "remote": true, "allowAgentLaunchedToLaunch": true },
          "inbound": {
            "local": { "read": "any", "reply": "forced-ask", "gate": "quiet", "allowAllTargets": { "workspaces": "same" },
                       "launch": { "workspaces": "approved", "permissions": "ask", "agents": ["copilot"], "profiles": [] } },
            "remote": { "fromMachines": "any", "read": "agent-launched", "coordinationGroups": { "maxHours": 8, "perMemberPerDay": 100, "perGroupPerMinute": 5 } },
            "exclude": { "sessions": ["11111111-2222-3333-4444-555555555555"], "workspaces": ["private"] } },
          "limits": { "maxDepth": 2, "perPairPerMinute": 4 }, "label": "none" } }
        """);
        var a = s.Agents;
        Assert.Empty(s.AgentsProblems);
        Assert.True(a.Enabled);
        Assert.Equal(3, a.CredentialDays);
        Assert.Equal("read+reply+launch", a.IssueLaunched);
        Assert.True(a.OutboundAllowAgentLaunchedToLaunch);
        Assert.Equal("forced-ask", a.InboundLocal.Reply);
        Assert.Equal("same", a.InboundLocal.AllowAllTargets);
        Assert.Equal(["copilot"], a.InboundLocal.Launch!.Agents);
        Assert.Equal(["any"], a.InboundRemote.FromMachines);
        Assert.Equal(new AgentCoordinationGroups(8, 100, 5), a.InboundRemote.CoordinationGroups);
        Assert.Equal(["private"], a.ExcludedWorkspaces);
        Assert.Equal((2, 4, 20), (a.Limits.MaxDepth, a.Limits.PerPairPerMinute, a.Limits.ConversationMessages));
        Assert.Equal("none", a.Label);
    }

    // #6860: agents.chiefRole is one person-set coordinator role name; absent or invalid, nobody is the Chief.
    [Fact]
    public void The_chief_role_is_one_valid_role_name_or_nobody()
    {
        Assert.Null(Parse("""{ "agents": { "enabled": true } }""").Agents.ChiefRole);
        var set = Parse("""{ "agents": { "enabled": true, "chiefRole": "chief" } }""");
        Assert.Empty(set.AgentsProblems);
        Assert.Equal("chief", set.Agents.ChiefRole);
        foreach (var bad in new[] { "\"a b\"", "\"\"", "[\"chief\"]", "1", "null", "\"" + new string('a', 65) + "\"" })
        {
            var s = Parse("{ \"agents\": { \"enabled\": true, \"chiefRole\": " + bad + " } }");
            Assert.NotEmpty(s.AgentsProblems);
            Assert.Null(s.Agents.ChiefRole);
        }
    }

    [Fact]
    public void Compaction_cap_alert_roles_are_none_unless_the_person_lists_valid_role_names()
    {
        Assert.Empty(Parse("""{ "agents": { "enabled": true } }""").Agents.CompactionCapAlert);
        var listed = Parse("""{ "agents": { "enabled": true, "compactionCapAlert": ["chief", "engineering-lead"] } }""");
        Assert.Empty(listed.AgentsProblems);
        Assert.Equal(["chief", "engineering-lead"], listed.Agents.CompactionCapAlert);
        foreach (var bad in new[] { "[\"a b\"]", "\"chief\"", "[1]" })
        {
            var s = Parse("{ \"agents\": { \"enabled\": true, \"compactionCapAlert\": " + bad + " } }");
            Assert.Contains(s.AgentsProblems, p => p.Contains("agents.compactionCapAlert", StringComparison.Ordinal));
            Assert.Empty(s.Agents.CompactionCapAlert);
        }
    }
    [Fact]
    public void Resume_roles_are_off_unless_the_person_lists_valid_role_names()
    {
        Assert.Empty(Parse("""{ "agents": { "enabled": true } }""").Agents.ResumeRoles);
        var listed = Parse("""{ "agents": { "enabled": true, "resume": { "roles": ["quality-lead", "sre"] } } }""");
        Assert.Empty(listed.AgentsProblems);
        Assert.Equal(["quality-lead", "sre"], listed.Agents.ResumeRoles);
        foreach (var bad in new[] { "\"roles\": [\"a b\"]", "\"roles\": \"sre\"", "\"roles\": [1]", "\"who\": []" })
        {
            var s = Parse("{ \"agents\": { \"enabled\": true, \"resume\": { " + bad + " } } }");
            Assert.NotEmpty(s.AgentsProblems);
            Assert.Empty(s.Agents.ResumeRoles);
        }
    }

    [Theory]
    [InlineData("""{ "agents": "yes" }""")]
    [InlineData("""{ "agents": { "enabled": true, "inbound": [] } }""")]
    [InlineData("""{ "agents": { "enabled": true, "limits": 5 } }""")]
    [InlineData("""{ "agents": { "enabled": true, "inbound": { "local": { "read": "any" }, "remote": 1 } } }""")]
    public void A_section_or_nested_object_of_the_wrong_type_denies_everything_and_is_said(string json)
    {
        var s = Parse(json);
        Assert.Equal(AgentPolicy.Off, s.Agents);
        Assert.NotEmpty(s.AgentsProblems);
        Assert.Equal(s.AgentsProblems, s.SectionProblems.Where(p => p.StartsWith("agents")));
    }

    [Fact]
    public void A_broken_agents_section_leaves_valid_siblings_loaded()
    {
        var s = Parse("""{ "agents": 7, "launch": { "defaultAgent": "copilot" }, "push": { "enabled": false } }""");
        Assert.Equal(AgentPolicy.Off, s.Agents);
        Assert.False(s.Push);
        Assert.Equal("copilot", s.Launch.DefaultAgent);
    }

    [Fact]
    public void A_file_that_cannot_be_read_leaves_agents_off()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-agents-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, HostSettings.FileName));
        try
        {
            var (settings, problem) = HostSettings.Load(folder);
            Assert.NotNull(problem);
            Assert.Equal(AgentPolicy.Off, settings.Agents);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("4")]
    [InlineData("\"3\"")]
    [InlineData("null")]
    public void A_limit_out_of_range_falls_back_to_the_default_never_a_higher_number(string value)
    {
        var s = Parse($$"""{ "agents": { "enabled": true, "limits": { "maxDepth": {{value}} } } }""");
        Assert.Equal(3, s.Agents.Limits.MaxDepth);
        Assert.Equal(value == "null", s.AgentsProblems.Count == 0);
    }

    [Fact]
    public void An_unknown_key_or_bad_value_is_said_and_takes_the_narrowest_value()
    {
        var s = Parse("""
        { "agents": { "enabled": "true", "bogus": 1, "credentialDays": 30,
          "inbound": { "local": { "read": "everything", "gate": "loud", "allowAllTargets": true, "coordinationGroups": { "maxHours": 99 },
                                  "launch": { "workspaces": "approved", "permissions": "allowAll" }, "extra": 1 } } } }
        """);
        var a = s.Agents;
        Assert.False(a.Enabled);
        Assert.Equal(7, a.CredentialDays);
        Assert.Equal("none", a.InboundLocal.Read);
        Assert.Equal("off", a.InboundLocal.Gate);
        Assert.Null(a.InboundLocal.AllowAllTargets);
        Assert.Null(a.InboundLocal.CoordinationGroups);
        Assert.Null(a.InboundLocal.Launch);
        Assert.Contains(s.AgentsProblems, p => p.Contains("agents.bogus"));
        Assert.Contains(s.AgentsProblems, p => p.Contains("agents.inbound.local.extra"));
        Assert.Equal(9, s.AgentsProblems.Count);
    }

    [Fact]
    public void A_launch_grant_must_state_ask_permissions()
    {
        var s = Parse("""{ "agents": { "inbound": { "local": { "launch": { "workspaces": "approved" } } } } }""");
        Assert.Null(s.Agents.InboundLocal.Launch);
        Assert.Single(s.AgentsProblems);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("\"true\"", false)]
    public void Person_grant_all_extension_is_explicit_boolean_without_changing_standing_ask(string value, bool expected)
    {
        var s = Parse("{\"agents\":{\"inbound\":{\"local\":{\"launch\":{\"workspaces\":\"approved\",\"permissions\":\"ask\",\"allowAllLaunch\":" + value + "}}}}}");
        Assert.Equal(expected, s.Agents.InboundLocal.Launch?.AllowAllLaunch ?? false);
    }
    // #2770: fleet launch limits (the dispatcher's route) are owner-set in config.json only, default 8 an hour and 6 live, raisable to a hard ceiling of 60.
    [Fact]
    public void The_fleet_limits_default_to_8_an_hour_and_6_live_and_the_route_is_off()
    {
        var s = Parse("""{ "agents": { "enabled": true } }""");
        Assert.Equal((8, 6), (s.Agents.Limits.Launch.FleetPerHour, s.Agents.Limits.Launch.LiveFleetWorkers));
        Assert.False(s.Agents.FleetLaunchEnabled);
        Assert.Empty(s.AgentsProblems);
    }

    [Fact]
    public void The_owner_can_raise_the_fleet_limits_and_a_value_above_60_is_clamped_to_60()
    {
        var s = Parse("""{ "agents": { "enabled": true, "fleetLaunch": { "enabled": true }, "limits": { "fleetPerHour": 20, "liveFleetWorkers": 70 } } }""");
        Assert.True(s.Agents.FleetLaunchEnabled);
        Assert.Equal((20, 60), (s.Agents.Limits.Launch.FleetPerHour, s.Agents.Limits.Launch.LiveFleetWorkers));
        // A clamp is not a problem: a problem turns the whole agents policy, and so the route, off.
        Assert.Empty(s.AgentsProblems);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("2.5")]
    [InlineData("\"many\"")]
    [InlineData("null")]
    public void A_fleet_limit_that_is_not_a_whole_number_from_1_is_the_default_never_unlimited(string value)
    {
        var s = Parse("{ \"agents\": { \"limits\": { \"fleetPerHour\": " + value + ", \"liveFleetWorkers\": " + value + " } } }");
        Assert.Equal((8, 6), (s.Agents.Limits.Launch.FleetPerHour, s.Agents.Limits.Launch.LiveFleetWorkers));
        Assert.Empty(s.AgentsProblems);
    }

    [Fact]
    public void An_unknown_fleetLaunch_key_is_said_and_ignored_and_the_route_stays_off()
    {
        var s = Parse("""{ "agents": { "fleetLaunch": { "enabled": "yes", "maxInFlight": 60 } } }""");
        Assert.False(s.Agents.FleetLaunchEnabled);
        Assert.Contains(s.AgentsProblems, p => p.Contains("fleetLaunch"));
    }
}
