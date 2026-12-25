using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Protocol;
using Xunit;

public sealed class HostSettingsTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("abset-").FullName;

    public void Dispose() => Directory.Delete(folder, true);

    (HostSettings Settings, string? Problem) With(string? text)
    {
        if (text is not null) { File.WriteAllText(Path.Combine(folder, HostSettings.FileName), text); }
        return HostSettings.Load(folder);
    }

    // Only a file not found is absent: a config.json that is a folder (or whose metadata cannot be
    // read) was read as no settings at all, restore and remote approval on, by File.Exists.
    [Fact]
    public void A_config_json_that_cannot_be_read_as_a_file_turns_everything_off_rather_than_reading_as_absent()
    {
        Directory.CreateDirectory(Path.Combine(folder, HostSettings.FileName));

        var (settings, problem) = HostSettings.Load(folder);

        Assert.Contains("could not be read", problem);
        Assert.False(settings.RestoreOnStart);
        Assert.False(settings.RemoteApproval);
        Assert.True(settings.ReadOnly);
        Assert.Equal((HostSettings.Default, (string?)null), HostSettings.Load(Path.Combine(folder, "missing")));
    }

    [Fact]
    public void Remote_approval_is_on_without_a_file_or_a_setting_and_off_only_when_set_false()
    {
        Assert.Equal((HostSettings.Default, (string?)null), With(null));
        Assert.True(With("{ \"permissions\": {} }").Settings.RemoteApproval);
        Assert.True(With("{ \"permissions\": { \"remoteApproval\": true } }").Settings.RemoteApproval);
        Assert.Equal((new HostSettings(false) { Agents = AgentPolicy.Default }, (string?)null), With("{ // mine\n \"permissions\": { \"remoteApproval\": false, } }"));
    }

    // Clear and send (#804): nothing clears a box from another device unless replies.clearAndSend is exactly "confirm".
    [Theory]
    [InlineData("{}", "off")]
    [InlineData("{ \"replies\": {} }", "off")]
    [InlineData("{ \"replies\": { \"clearAndSend\": \"confirm\" } }", "confirm")]
    [InlineData("{ \"replies\": { \"clearAndSend\": \"off\" } }", "off")]
    [InlineData("{ \"replies\": { \"clearAndSend\": \"always\" } }", "off")]
    [InlineData("{ \"replies\": { \"clearAndSend\": true } }", "off")]
    [InlineData("{ \"replies\": \"confirm\" }", "off")]
    public void Clear_and_send_is_off_unless_the_policy_is_exactly_confirm(string json, string expected) =>
        Assert.Equal(expected, With(json).Settings.ClearAndSend);

    [Fact]
    public void Escaped_approvals_are_confirmed_from_the_folder_trust_devices_until_a_list_of_their_own_replaces_them()
    {
        var unset = With("{ \"permissions\": {} }").Settings;
        Assert.Equal((EscapedApproval.Confirm, (IReadOnlyList<string>?)null), (unset.EscapedApproval, unset.EscapedApprovalDevices));
        var device = new string('a', 32);
        var listed = With($"{{ \"permissions\": {{ \"escapedApproval\": \"machine\", \"escapedApprovalDevices\": [\"{device}\"] }} }}").Settings;
        Assert.Equal(EscapedApproval.Machine, listed.EscapedApproval);
        Assert.Equal([device], listed.EscapedApprovalDevices);
        // An empty list is a list: no device, not the folder-trust ones.
        Assert.Equal([], With("{ \"permissions\": { \"escapedApprovalDevices\": [] } }").Settings.EscapedApprovalDevices!);
    }

    [Theory]
    [InlineData("{ \"permissions\": { \"escapedApproval\": \"always\" } }", "permissions.escapedApproval")]
    [InlineData("{ \"permissions\": { \"escapedApproval\": true } }", "permissions.escapedApproval")]
    [InlineData("{ \"permissions\": { \"escapedApprovalDevices\": \"all\" } }", "permissions.escapedApprovalDevices")]
    [InlineData("{ \"permissions\": { \"escapedApprovalDevices\": [\"not-a-device\"] } }", "not a device id")]
    public void An_escaped_approval_setting_that_cannot_be_read_approves_less_and_says_so(string text, string said)
    {
        var settings = With(text).Settings;

        Assert.Contains(settings.PermissionProblems, p => p.Contains(said));
        // Either it is approved only at the machine, or no device is listed for it.
        Assert.True(settings.EscapedApproval == EscapedApproval.Machine || settings.EscapedApprovalDevices is { Count: 0 });
        Assert.True(settings.RemoteApproval);
    }

    [Fact]
    public void Remote_management_is_on_by_default_and_off_when_the_owner_or_a_spoiled_file_says_so()
    {
        Assert.True(With(null).Settings.RemoteManage);
        Assert.False(With("{ \"permissions\": { \"remoteManage\": false } }").Settings.RemoteManage);
        Assert.False(With("{ \"permissions\": { \"remoteApproval\": false, \"remoteManage\": false } }").Settings.RemoteManage);
        Assert.False(With("{ \"permissions\": { \"remoteManage\": \"no\" } }").Settings.RemoteManage);
    }

    [Theory]
    [InlineData("{ \"permissions\": { \"remoteApproval\": \"no\" } }")]
    [InlineData("{ \"permissions\": false }")]
    [InlineData("not json")]
    // usage.publish false beside a value that spoils the file: the opt-out must hold.
    [InlineData("{ \"usage\": { \"publish\": false }, \"push\": { \"enabled\": \"false\" } }")]
    public void A_setting_that_cannot_be_read_as_true_or_false_turns_remote_approval_off_and_says_why(string text)
    {
        var (settings, problem) = With(text);

        Assert.False(settings.RemoteApproval);
        Assert.Contains("remote approval of permission prompts, launching, notifications and agent usage are off", problem);
        Assert.Equal((EscapedApproval.Machine, 0), (settings.EscapedApproval, settings.EscapedApprovalDevices!.Count));
        Assert.False(settings.Launch.Enabled);
        Assert.False(settings.Push);
        Assert.True(settings.ReadOnly);
        Assert.False(settings.Usage.Publish);
    }

    [Theory]
    [InlineData(null, false, null)]
    [InlineData("{ \"delivery\": {} }", false, null)]
    [InlineData("{ \"delivery\": { \"readOnly\": false } }", false, null)]
    [InlineData("{ \"delivery\": { \"readOnly\": true } }", true, null)]
    [InlineData("{ \"delivery\": { \"readOnly\": 1 } }", true, "delivery.readOnly is not true or false")]
    [InlineData("{ \"delivery\": true }", true, "delivery is not an object")]
    public void A_host_is_read_only_only_when_delivery_read_only_is_true_or_might_have_been_meant(string? text, bool readOnly, string? problem)
    {
        var (settings, said) = With(text);

        Assert.Equal(readOnly, settings.ReadOnly);
        if (problem is null) { Assert.Null(said); } else { Assert.Contains(problem, said); }
    }

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("{ \"push\": {} }", true, null)]
    [InlineData("{ \"push\": { \"enabled\": true } }", true, null)]
    [InlineData("{ \"push\": { \"enabled\": false } }", false, null)]
    [InlineData("{ \"push\": { \"enabled\": \"no\" } }", false, "push.enabled is not true or false")]
    [InlineData("{ \"push\": false }", false, "push is not an object")]
    public void Notifications_are_on_unless_push_enabled_is_false_and_a_value_that_is_not_true_or_false_turns_them_off(string? text, bool on, string? problem)
    {
        var (settings, said) = With(text);

        Assert.Equal(on, settings.Push);
        if (problem is null) { Assert.Null(said); } else { Assert.Contains(problem, said); }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("{}", true)]
    [InlineData("""{"sessionWatch":{}}""", true)]
    [InlineData("""{"sessionWatch":{"enabled":true}}""", true)]
    [InlineData("""{"sessionWatch":{"enabled":false}}""", false)]
    public void Session_watch_defaults_on_and_reads_false(string? text, bool enabled)
    {
        var (settings, problem) = With(text);
        Assert.Null(problem);
        Assert.Equal(enabled, settings.SessionWatch);
    }

    [Theory]
    [InlineData("""{"sessionWatch":{"enabled":"false"}}""", "sessionWatch.enabled is not true or false")]
    [InlineData("""{"sessionWatch":false}""", "sessionWatch is not an object")]
    [InlineData("""{"sessionWatch":{"ownerRules":1}}""", "sessionWatch.ownerRules is not true or false")]
    public void Session_watch_enabled_that_is_not_a_boolean_fails_the_load(string text, string expected)
    {
        var (settings, problem) = With(text);
        Assert.Contains(expected, problem);
        Assert.False(settings.SessionWatch);
        Assert.False(settings.SessionWatchOwnerRules);
        Assert.False(settings.Push);
        Assert.True(settings.ReadOnly);
    }

    // #6584: R2/R3 stay off until the owner turns them on.
    [Theory]
    [InlineData(null, false)]
    [InlineData("""{"sessionWatch":{"enabled":true}}""", false)]
    [InlineData("""{"sessionWatch":{"ownerRules":false}}""", false)]
    [InlineData("""{"sessionWatch":{"ownerRules":true}}""", true)]
    public void Session_watch_owner_rules_default_off(string? text, bool on)
    {
        var (settings, problem) = With(text);
        Assert.Null(problem);
        Assert.Equal(on, settings.SessionWatchOwnerRules);
    }

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("{ \"sessions\": {} }", true, null)]
    [InlineData("{ \"sessions\": { \"restoreOnStart\": true } }", true, null)]
    [InlineData("{ \"sessions\": { \"restoreOnStart\": false } }", false, null)]
    [InlineData("{ \"sessions\": { \"restoreOnStart\": \"yes\" } }", false, "sessions.restoreOnStart is not true or false")]
    [InlineData("{ \"sessions\": true }", false, "sessions is not an object")]
    [InlineData("not json", false, "is not valid")]
    public void Restoring_sessions_after_a_reboot_is_on_unless_set_false_and_a_value_that_is_not_true_or_false_turns_it_off(string? text, bool on, string? problem)
    {
        var (settings, said) = With(text);

        Assert.Equal(on, settings.RestoreOnStart);
        if (problem is null) { Assert.Null(said); } else { Assert.Contains(problem, said); }
        // Off because the file has a problem starts nothing, but keeps what a reboot took to offer;
        // off because the person said so keeps nothing (sec-813).
        Assert.Equal(problem is not null, settings.RestoreKept);
    }

    [Fact]
    public void A_config_from_a_newer_schema_is_not_guessed_at()
    {
        var (settings, problem) = With("{ \"version\": 2, \"permissions\": { \"remoteApproval\": true }, \"launch\": { \"workspaces\": [\"C:\\\\x\"] } }");

        Assert.False(settings.RemoteApproval);
        Assert.False(settings.Launch.Enabled);
        Assert.Contains($"written by a newer {Product.Name}", problem);
        Assert.True(With("{ \"version\": 1 }").Settings.RemoteApproval);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"permissions\":{\"phoneSignIn\":false}}", false)]
    [InlineData("{\"permissions\":{\"phoneSignIn\":true}}", true)]
    [InlineData("{\"permissions\":{\"phoneSignIn\":\"true\"}}", false)]
    [InlineData("{\"version\":2,\"permissions\":{\"phoneSignIn\":true}}", false)]
    [InlineData("{", false)]
    public void Sign_in_from_devices_is_off_unless_the_machine_sets_it_true(string text, bool on)
    {
        Assert.False(HostSettings.Default.PhoneSignIn);
        Assert.Equal(on, With(text).Settings.PhoneSignIn);
    }

    // #1003 C1: holding Claude's permission prompts for a person is off unless set exactly true, never on a read-only host, and Windows only.
    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"permissions\":{\"claudeApproval\":false}}", false)]
    [InlineData("{\"permissions\":{\"claudeApproval\":true}}", true)]
    [InlineData("{\"permissions\":{\"claudeApproval\":\"true\"}}", false)]
    [InlineData("{\"permissions\":{\"claudeApproval\":true},\"delivery\":{\"readOnly\":true}}", false)]
    [InlineData("{", false)]
    public void Holding_Claude_approvals_for_a_person_is_off_unless_the_machine_sets_it_true(string text, bool on)
    {
        Assert.False(HostSettings.Default.ClaudeApproval);
        var settings = With(text).Settings;
        Assert.Equal(on, ClaudeApprovalQuestions.ForHost(settings, windows: true) is not null);
        Assert.Null(ClaudeApprovalQuestions.ForHost(settings, windows: false));
    }

    [Fact]
    public void The_apps_switch_writes_sign_in_from_devices_beside_the_other_permissions()
    {
        With("{ \"permissions\": { \"remoteApproval\": false }, \"push\": { \"enabled\": false } }");

        HostConfigFile.Patch(folder, null, null, phoneSignIn: true);
        var (on, problem) = HostSettings.Load(folder);
        HostConfigFile.Patch(folder, null, null, phoneSignIn: false);

        Assert.Null(problem);
        Assert.True(on.PhoneSignIn);
        Assert.False(on.RemoteApproval);
        Assert.False(on.Push);
        Assert.False(HostSettings.Load(folder).Settings.PhoneSignIn);
    }

    [Theory]
    [InlineData("{}", "on", false)]
    [InlineData("""{"fleetNames":{}}""", "on", false)]
    [InlineData("""{/* mine */"fleetNames":{"launchRule":"on",},}""", "on", false)]
    [InlineData("""{"fleetNames":{"launchRule":"off"}}""", "off", false)]
    [InlineData("""{"fleetNames":{"launchRule":"unknown"}}""", "off", true)]
    [InlineData("""{"fleetNames":{"launchRule":null}}""", "off", true)]
    [InlineData("""{"fleetNames":false}""", "off", true)]
    [InlineData("{", "off", true)]
    public void Fleet_launch_names_default_on_but_invalid_settings_are_reported_and_read_off(string text, string rule, bool invalid)
    {
        var (settings, problem) = With(text);
        var view = System.Text.Json.JsonSerializer.SerializeToElement(HostControl.Settings(settings, null), ProtocolJson.Options);

        Assert.Equal(rule, view.GetProperty("fleetLaunchRule").GetString());
        Assert.Equal(invalid, problem is not null);
    }

    [Theory]
    [InlineData("{}", "same-person", false)]
    [InlineData("""{"agentMessaging":{"scope":"same-person"}}""", "same-person", false)]
    [InlineData("""{"agentMessaging":{"scope":"off"}}""", "off", false)]
    [InlineData("""{"agentMessaging":{"remote":"off"}}""", "off", false)]
    [InlineData("""{"agentMessaging":{"remote":"off","scope":"same-person"}}""", "off", false)]
    [InlineData("""{"agentMessaging":{"scope":"everyone"}}""", "off", true)]
    [InlineData("""{"agentMessaging":false}""", "off", true)]
    public void The_view_reports_the_effective_agent_messaging_scope_and_an_unknown_value_reads_off(string text, string scope, bool invalid)
    {
        var (settings, _) = With(text);
        var view = System.Text.Json.JsonSerializer.SerializeToElement(HostControl.Settings(settings, null), ProtocolJson.Options);

        Assert.Equal(scope, view.GetProperty("agentMessagingScope").GetString());
        Assert.Equal(invalid, settings.AgentMessagingProblems.Count > 0);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"permissions\":{\"trustedPeers\":false}}", false)]
    [InlineData("{\"permissions\":{\"trustedPeers\":true}}", true)]
    [InlineData("{\"permissions\":{\"trustedPeers\":\"false\"}}", true)]
    [InlineData("{\"version\":2}", true)]
    [InlineData("{", true)]
    public void Trusted_peer_mode_is_opt_in_but_unreadable_settings_do_not_downgrade_authorization(string text, bool enforcing)
    {
        Assert.Equal(enforcing, With(text).Settings.TrustedPeers);
    }

    [Fact]
    public void A_wrong_launch_entry_leaves_remote_approval_and_the_other_workspaces_as_they_were()
    {
        // Rooted on whichever platform runs the tests: C:\ is not a full path on Linux.
        string Json(string name) => System.Text.Json.JsonSerializer.Serialize(Path.Combine(folder, name));
        var (settings, problem) = With($$"""{ "permissions": { "remoteApproval": false }, "launch": { "workspaces": [ { "path": {{Json("a")}}, "isolate": 1 }, { "path": {{Json("b")}} } ] } }""");

        Assert.Null(problem);
        Assert.False(settings.RemoteApproval);
        Assert.Equal(["b"], settings.Launch.Workspaces.Select(w => w.Label));
        Assert.Contains(settings.LaunchProblems, p => p.Contains("isolate is not true or false"));
    }

    int Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = ConfigCommands.Run(args, folder, output, error, isSystemDirectory: _ => false);
        Said = output + "" + error;
        return code;
    }

    string Said = "";

    [Theory]
    [InlineData("""{"load":false}""", "load is not an object")]
    [InlineData("""{"load":{"enabled":"true"}}""", "load.enabled is not true or false")]
    public void An_unreadable_load_setting_is_reported_instead_of_sending_load(string text, string why)
    {
        var (settings, problem) = With(text);
        Assert.Contains(why, problem);
        Assert.False(settings.LoadEnabled);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("{}", true)]
    [InlineData("""{"load":null}""", true)]
    [InlineData("""{"load":{}}""", true)]
    [InlineData("""{"load":{"enabled":null}}""", true)]
    [InlineData("""{"load":{"enabled":false}}""", false)]
    [InlineData("""{"load":{"enabled":true}}""", true)]
    [InlineData("""{"version":2,"load":{"enabled":true}}""", false)]
    [InlineData("""{"push":{"enabled":"no"},"load":{"enabled":true}}""", false)]
    public void Relay_load_defaults_on_but_an_opt_out_or_unreadable_file_turns_it_off(string? text, bool on)
    {
        Assert.Equal(on, With(text).Settings.LoadEnabled);
    }

    [Fact]
    // Off unless exactly true (Eng's release gate for #7559: the shim ships off until it is proven on a fleet machine).
    public void The_mcp_shim_is_off_by_default_set_by_config_and_refuses_anything_but_a_boolean()
    {
        Assert.False(With("{}").Settings.McpShim);
        Assert.Contains("mcp.shim is not true or false", With("""{"mcp":{"shim":"off"}}""").Problem);
        With("{}");
        Assert.Equal(1, Run("config", "set", "mcp.shim", "yes"));
        Assert.False(HostSettings.Load(folder).Settings.McpShim);
        Assert.Equal(0, Run("config", "set", "mcp.shim", "true"));
        Assert.True(HostSettings.Load(folder).Settings.McpShim);
        Assert.Equal(0, Run("config", "set", "mcp.shim", "false"));
        Assert.False(HostSettings.Load(folder).Settings.McpShim);
    }

    [Fact]
    public void A_person_can_turn_relay_load_off_and_unset_it_without_changing_other_settings()
    {
        With("""{"push":{"enabled":false}}""");
        Assert.Equal(0, Run("config", "set", "load.enabled", "false"));
        Assert.False(HostSettings.Load(folder).Settings.LoadEnabled);
        Assert.Equal(1, Run("config", "set", "load.enabled", "yes"));
        Assert.Contains("Not written", Said);
        Assert.Equal(0, Run("config", "show"));
        Assert.Contains("relay load sharing is off", Said);
        Assert.False(HostSettings.Load(folder).Settings.Push);
        Assert.Equal(0, Run("config", "unset", "load.enabled"));
        Assert.True(HostSettings.Load(folder).Settings.LoadEnabled);
        Assert.Equal(0, Run("config", "show"));
        Assert.Contains("relay load sharing is on", Said);
    }

    [Fact]
    [Trait("Category", "Process")]
    public void A_workspace_is_approved_at_the_machine_with_the_cli_and_removed_the_same_way()
    {
        var app = Directory.CreateDirectory(Path.Combine(folder, "app")).FullName;
        Assert.Equal(0, Run("workspace", "list"));
        Assert.Contains("No workspace is approved", Said);

        Assert.Equal(0, Run("workspace", "add", app, "--label", "App"));
        Assert.Contains("Approved", Said);
        var (settings, problem) = HostSettings.Load(folder);
        Assert.Null(problem);
        Assert.Equal([("App", app, false)], settings.Launch.Workspaces.Select(w => (w.Label, w.Path, w.Isolate)));
        Assert.Contains("\"version\": 1", File.ReadAllText(Path.Combine(folder, HostSettings.FileName)));

        // Once only, and never a folder that is missing or one without git for worktrees.
        Assert.Equal(1, Run("workspace", "add", app + Path.DirectorySeparatorChar, "--label", "Again"));
        Assert.Contains("already approved, as 'App'", Said);
        Assert.Equal(1, Run("workspace", "add", Path.Combine(folder, "missing")));
        Assert.Equal(1, Run("workspace", "add", Directory.CreateDirectory(Path.Combine(folder, "plain")).FullName, "--isolate"));
        Assert.Contains("is not in a git repository", Said);

        Assert.Equal(0, Run("workspace", "remove", "App"));
        Assert.Empty(HostSettings.Load(folder).Settings.Launch.Workspaces);
    }

    [Fact]
    public void The_cli_refuses_a_setting_it_does_not_know_or_a_value_serve_could_not_read_and_leaves_the_file_as_it_was()
    {
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), "{ \"permissions\": { \"remoteApproval\": false } }");
        Assert.Equal(2, Run("config", "set", "launch.permision", "allowAll"));
        Assert.Equal(1, Run("config", "set", "launch.permissions", "always"));
        Assert.Contains("Not written", Said);
        Assert.Equal(1, Run("config", "set", "launch.worktrees.limit", "-1"));
        Assert.Equal(1, Run("config", "set", "launch.queue.maxQueued", "33"));
        Assert.Equal("{ \"permissions\": { \"remoteApproval\": false } }", File.ReadAllText(Path.Combine(folder, HostSettings.FileName)));

        Assert.Equal(0, Run("config", "set", "launch.queue.waitSeconds", "120"));
        Assert.Equal(TimeSpan.FromMinutes(2), HostSettings.Load(folder).Settings.Launch.QueueWait);
        Assert.Equal(0, Run("config", "set", "launch.permissions", "ask"));
        Assert.Equal(0, Run("config", "set", "launch.agents.copilot.models", "[\"gpt-6.1-sol\",\"claude-opus-5.5\"]"));
        Assert.Equal(0, Run("config", "set", "launch.worktrees.limit", "3"));
        var settings = HostSettings.Load(folder).Settings;
        Assert.Equal(("ask", 3, false), (settings.Launch.Permissions, settings.Launch.WorktreeLimit, settings.RemoteApproval));
        Assert.Equal(["gpt-6.1-sol", "claude-opus-5.5"], settings.Launch.Agent("copilot").Models);

        Assert.Equal(0, Run("config", "unset", "launch.permissions"));
        Assert.Equal("allowAll", HostSettings.Load(folder).Settings.Launch.Permissions);

        // Notifications are turned off at the machine the same way, and only with true or false.
        Assert.Equal(1, Run("config", "set", "push.enabled", "no"));
        Assert.True(HostSettings.Load(folder).Settings.Push);
        Assert.Equal(0, Run("config", "set", "push.enabled", "false"));
        Assert.False(HostSettings.Load(folder).Settings.Push);
        Assert.Equal(1, Run("config", "set", "delivery.readOnly", "yes"));
        Assert.Equal(0, Run("config", "set", "delivery.readOnly", "true"));
        Assert.True(HostSettings.Load(folder).Settings.ReadOnly);
    }

    [Fact]
    public void Restoring_sessions_is_turned_off_at_the_machine_with_the_cli_and_only_with_true_or_false()
    {
        Assert.Equal(1, Run("config", "set", "sessions.restoreOnStart", "no"));
        Assert.True(HostSettings.Load(folder).Settings.RestoreOnStart);
        Assert.Equal(0, Run("config", "set", "sessions.restoreOnStart", "false"));
        Assert.False(HostSettings.Load(folder).Settings.RestoreOnStart);
        Assert.Equal(0, Run("config", "unset", "sessions.restoreOnStart"));
        Assert.True(HostSettings.Load(folder).Settings.RestoreOnStart);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_person_can_set_console_visibility_and_unset_it_without_changing_other_settings(bool hidden)
    {
        With("""{"push":{"enabled":false},"launch":{"defaultAgent":"claude"}}""");
        var path = Path.Combine(folder, HostSettings.FileName);

        Assert.Equal(0, Run("config", "set", "launch.hiddenConsole", hidden ? "true" : "false"));
        using (var written = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(hidden, written.RootElement.GetProperty("launch").GetProperty("hiddenConsole").GetBoolean());
        }
        var settings = HostSettings.Load(folder).Settings;
        Assert.Equal(hidden, settings.Launch.HiddenConsole);
        Assert.Equal(("claude", false), (settings.Launch.DefaultAgent, settings.Push));

        Assert.Equal(0, Run("config", "unset", "launch.hiddenConsole"));
        using var unset = JsonDocument.Parse(File.ReadAllText(path));
        Assert.False(unset.RootElement.GetProperty("launch").TryGetProperty("hiddenConsole", out _));
        settings = HostSettings.Load(folder).Settings;
        Assert.True(settings.Launch.HiddenConsole);
        Assert.Equal(("claude", false), (settings.Launch.DefaultAgent, settings.Push));
    }

    [Fact]
    public void A_non_boolean_console_visibility_is_refused_without_changing_the_file()
    {
        With("""{"push":{"enabled":false},"launch":{"hiddenConsole":false}}""");
        var path = Path.Combine(folder, HostSettings.FileName);
        var before = File.ReadAllBytes(path);

        Assert.Equal(1, Run("config", "set", "launch.hiddenConsole", "yes"));
        Assert.Contains("Not written: launch.hiddenConsole is not true or false", Said);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void An_invalid_retention_value_is_refused_without_changing_the_file()
    {
        With("""{"push":{"enabled":false},"launch":{"resumableKeep":200}}""");
        var path = Path.Combine(folder, HostSettings.FileName);
        var before = File.ReadAllBytes(path);

        Assert.Equal(1, Run("config", "set", "launch.resumableKeep", "49"));
        Assert.Contains("Not written", Said);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    // #8629: a retention value already invalid in the file (serve ignores it) is warned about, never a reason to refuse an unrelated
    // change; a change that sets that key, or makes another retention value invalid, is still refused, and a valid value fixes it.
    [Fact]
    public void An_invalid_retention_value_already_in_the_file_blocks_only_changes_to_retention()
    {
        With("""{"push":{"enabled":false},"launch":{"resumableKeep":10}}""");
        var path = Path.Combine(folder, HostSettings.FileName);

        Assert.Equal(0, Run("config", "set", "launch.remoteFolderTrust", "true"));
        Assert.Contains("Warning: launch.resumableKeep is not 0 (off) or at least 50", Said);
        Assert.True(With(File.ReadAllText(path)).Settings.Launch.RemoteFolderTrust);

        var before = File.ReadAllBytes(path);
        Assert.Equal(1, Run("config", "set", "launch.resumableKeep", "20"));
        Assert.Contains("Not written: launch.resumableKeep", Said);
        Assert.Equal(1, Run("config", "set", "launch.resumableMinAgeDays", "0"));
        Assert.Contains("Not written: launch.resumableMinAgeDays", Said);
        Assert.Equal(before, File.ReadAllBytes(path));

        Assert.Equal(0, Run("config", "set", "launch.resumableKeep", "60"));
        Assert.DoesNotContain("Warning", Said);
    }

    // #8632 review: a change repairing an unrelated invalid value (which leaves the file's parse with no retention warnings at all)
    // still finds the retention value already there, warns about it and writes.
    [Theory]
    [InlineData("""{"push":{"enabled":"no"},"launch":{"resumableKeep":10}}""", "push.enabled", "false")]
    [InlineData("""{"push":{"enabled":false},"launch":{"resumableKeep":10,"permissions":"bogus"}}""", "launch.permissions", "ask")]
    public void A_repair_elsewhere_keeps_an_invalid_retention_value_already_in_the_file_as_a_warning(string file, string key, string value)
    {
        With(file);
        Assert.Equal(0, Run("config", "set", key, value));
        Assert.Contains("Warning: launch.resumableKeep is not 0 (off) or at least 50", Said);
        Assert.DoesNotContain("Not written", Said);
    }

    // #8632 review: an app workspace approval cannot show a warning, so it keeps refusing over an invalid retention value and says why.
    [Fact]
    public void An_app_workspace_approval_still_refuses_over_an_invalid_retention_value_and_names_it()
    {
        With("""{"push":{"enabled":false},"launch":{"resumableKeep":10}}""");
        var path = Path.Combine(folder, HostSettings.FileName);
        var before = File.ReadAllBytes(path);
        var work = Directory.CreateDirectory(Path.Combine(folder, "work")).FullName;

        var added = WorkspaceApproval.Add(folder, work, "work", false, _ => false);
        Assert.Equal(WorkspaceApproval.Unwritable, added.Code);
        Assert.Contains("launch.resumableKeep", added.Detail);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void The_home_assistant_connector_is_off_by_default_and_a_wrong_section_turns_off_only_it()
    {
        var off = With(null).Settings;
        Assert.False(off.HomeAssistant.Enabled);

        var (settings, problem) = With("""{ "permissions": { "remoteApproval": false }, "homeAssistant": { "enabled": true, "baseUrl": "not a url" } }""");
        Assert.Null(problem);
        Assert.False(settings.RemoteApproval);
        Assert.False(settings.HomeAssistant.Enabled);
        Assert.Contains(settings.HomeAssistantProblems, p => p.Contains("baseUrl", StringComparison.Ordinal));

    }

    // Retired (#7685): no Home Assistant setting can be set or unset, and refusing one leaves the file as it was.
    [Theory]
    [InlineData("set", "enabled", "true"), InlineData("set", "baseUrl", "http://ha.test:8123"), InlineData("set", "disposable", "true")]
    [InlineData("set", "agentUserIds", """["agent-user"]"""), InlineData("unset", "agentUserIds", null), InlineData("set", "machineName", "box")]
    [InlineData("set", "dashboardUrlPath", "x"), InlineData("set", "detailedActivity", "true")]
    public void No_home_assistant_setting_can_be_changed(string verb, string key, string? value)
    {
        var text = """{ "homeAssistant": { "enabled": false } }""";
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), text);
        Assert.Equal(2, value is null ? Run("config", verb, "homeAssistant." + key) : Run("config", verb, "homeAssistant." + key, value));
        Assert.Contains("is not a setting", Said);
        Assert.DoesNotContain("homeAssistant", Said[Said.IndexOf("Settings:", StringComparison.Ordinal)..], StringComparison.Ordinal);
        Assert.DoesNotContain("ha token", Said, StringComparison.Ordinal);
        Assert.Equal(text, File.ReadAllText(Path.Combine(folder, HostSettings.FileName)));
    }

    [Fact]
    public void Dev_Box_keep_awake_is_off_by_default_and_set_at_the_machine_never_slower_than_every_30_minutes()
    {
        Assert.False(With(null).Settings.DevBox.KeepAwake);
        var (wrong, problem) = With("""{ "permissions": { "remoteApproval": false }, "devBox": { "keepAwake": "yes" } }""");
        Assert.Null(problem);
        Assert.False(wrong.RemoteApproval);
        Assert.False(wrong.DevBox.KeepAwake);
        Assert.Contains(wrong.SectionProblems, p => p.Contains("devBox.keepAwake", StringComparison.Ordinal));

        File.Delete(Path.Combine(folder, HostSettings.FileName));
        Assert.Equal(0, Run("config", "set", "devBox.keepAwake", "true"));
        // An interval that could miss a pending stop entirely is not written: it would be read as 30.
        Assert.Equal(1, Run("config", "set", "devBox.intervalMinutes", "60"));
        Assert.Contains("Not written", Said);
        Assert.Equal(0, Run("config", "set", "devBox.intervalMinutes", "10"));
        var devBox = HostSettings.Load(folder).Settings.DevBox;
        Assert.Equal((true, 10), (devBox.KeepAwake, devBox.IntervalMinutes));
    }

    [Fact]
    public void Remote_agent_messaging_is_own_account_without_a_file_or_a_key_and_all_targets_stay_refused()
    {
        var absent = With(null).Settings.AgentMessaging;
        Assert.Equal((true, false), (absent.RemoteEnabled, absent.AllowAllTargets));
        Assert.Empty(absent.AllowAllTargetSessions);
        foreach (var text in new[] { """{ "devBox": { "keepAwake": true } }""", """{ "agentMessaging": null }""", """{ "agentMessaging": {} }""", """{ "agentMessaging": { "remote": null } }""" })
        {
            var settings = With(text).Settings;
            Assert.True(settings.AgentMessaging.RemoteEnabled, text);
            Assert.False(settings.AgentMessaging.AllowAllTargets, text);
            Assert.Empty(settings.AgentMessagingProblems);
        }
        // The default never opens allow-all: that takes remote set to own-account by a person.
        var listed = With("""{ "agentMessaging": { "allowAllTargets": true, "allowAllTargetSessions": ["11111111-1111-1111-1111-111111111111"] } }""").Settings.AgentMessaging;
        Assert.Equal((true, false), (listed.RemoteEnabled, listed.AllowAllTargets));
    }

    [Fact]
    public void An_explicit_off_or_a_config_json_that_cannot_be_read_is_never_the_default_on()
    {
        Assert.False(With("""{ "agentMessaging": { "remote": "off" } }""").Settings.AgentMessaging.RemoteEnabled);
        Assert.False(With("""{ "agentMessaging": { "allowAllTargetSessions": ["", true] } }""").Settings.AgentMessaging.RemoteEnabled);
        foreach (var text in new[] { "{ not json", """{ "version": 99 }""", """{ "load": false }""" })
        {
            var (settings, problem) = With(text);
            Assert.NotNull(problem);
            Assert.False(settings.AgentMessaging.RemoteEnabled, text);
        }
        File.Delete(Path.Combine(folder, HostSettings.FileName));
        Directory.CreateDirectory(Path.Combine(folder, HostSettings.FileName));
        Assert.False(HostSettings.CurrentAgentMessaging(folder).RemoteEnabled);
    }

    [Theory]
    [InlineData("""{ "agentMessaging": { "remote": "own_account" } }""", "agentMessaging.remote")]
    [InlineData("""{ "agentMessaging": { "remote": true } }""", "agentMessaging.remote")]
    [InlineData("""{ "agentMessaging": { "remote": "on", "allowAllTargets": true } }""", "agentMessaging.remote")]
    [InlineData("""{ "agentMessaging": { "allowAllTargets": "yes" } }""", "agentMessaging.allowAllTargets")]
    [InlineData("""{ "agentMessaging": { "allowAllTargetSessions": "*" } }""", "agentMessaging.allowAllTargetSessions")]
    [InlineData("""{ "agentMessaging": "own-account" }""", "agentMessaging is not an object")]
    public void A_remote_agent_messaging_value_that_cannot_be_read_means_off_and_says_so(string text, string said)
    {
        var settings = With(text).Settings;

        Assert.False(settings.AgentMessaging.RemoteEnabled);
        Assert.False(settings.AgentMessaging.AllowAllTargets);
        Assert.Contains(settings.SectionProblems, p => p.Contains(said, StringComparison.Ordinal));
    }

    [Fact]
    public void Allow_all_targets_counts_only_while_remote_is_own_account()
    {
        Assert.False(With("""{ "agentMessaging": { "allowAllTargets": true } }""").Settings.AgentMessaging.AllowAllTargets);
        Assert.True(With("""{ "agentMessaging": { "remote": "own-account", "allowAllTargets": true } }""").Settings.AgentMessaging.AllowAllTargets);
        Assert.False(With("""{ "agentMessaging": { "remote": "own-account" } }""").Settings.AgentMessaging.AllowAllTargets);
    }

    [Fact]
    public void Allow_all_sessions_require_an_explicit_list_of_non_empty_session_ids()
    {
        const string session = "11111111-1111-1111-1111-111111111111";
        var listed = With("""{"agentMessaging":{"remote":"own-account","allowAllTargets":true,"allowAllTargetSessions":["11111111-1111-1111-1111-111111111111","11111111-1111-1111-1111-111111111111"]}}""").Settings.AgentMessaging;
        Assert.Equal([session], listed.AllowAllTargetSessions);
        Assert.Empty(With("""{"agentMessaging":{"remote":"own-account","allowAllTargets":true,"allowAllTargetSessions":[]}}""").Settings.AgentMessaging.AllowAllTargetSessions);

        var malformed = With("""{"agentMessaging":{"allowAllTargetSessions":["",true]}}""").Settings;
        Assert.Empty(malformed.AgentMessaging.AllowAllTargetSessions);
        Assert.Contains(malformed.AgentMessagingProblems, p => p.Contains("allowAllTargetSessions", StringComparison.Ordinal));
    }

    [Fact]
    public void Switching_remote_agent_messaging_off_takes_effect_on_the_next_read_without_a_restart_and_a_newer_file_is_off()
    {
        Assert.Equal(0, Run("config", "set", "agentMessaging.remote", "own-account"));
        Assert.Contains("no restart", Said);
        Assert.True(HostSettings.CurrentAgentMessaging(folder).RemoteEnabled);

        Assert.Equal(0, Run("config", "set", "agentMessaging.remote", "off"));
        Assert.False(HostSettings.CurrentAgentMessaging(folder).RemoteEnabled);
        const string session = "11111111-1111-1111-1111-111111111111";
        Assert.Equal(0, Run("config", "set", "agentMessaging.allowAllTargetSessions", """["11111111-1111-1111-1111-111111111111"]"""));
        Assert.Equal([session], HostSettings.CurrentAgentMessaging(folder).AllowAllTargetSessions);
        Assert.Equal(1, Run("config", "set", "agentMessaging.allowAllTargetSessions", """[""]"""));
        Assert.Contains("Not written", Said);

        // config set refuses a value that would be read as off for being wrong.
        Assert.Equal(1, Run("config", "set", "agentMessaging.remote", "everyone"));
        Assert.Contains("Not written", Said);

        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{ "version": 99, "agentMessaging": { "remote": "own-account" } }""");
        Assert.False(HostSettings.CurrentAgentMessaging(folder).RemoteEnabled);
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), "{ not json");
        Assert.False(HostSettings.CurrentAgentMessaging(folder).RemoteEnabled);
    }

    [Fact]
    public void Usage_is_set_at_the_machine_and_a_token_pasted_where_a_login_belongs_is_not_written_or_repeated()
    {
        Assert.Equal(0, Run("config", "set", "usage.copilotAccounts", """["dswett_microsoft"]"""));
        Assert.Equal(0, Run("config", "set", "usage.idleIntervalSeconds", "600"));
        var settings = HostSettings.Load(folder).Settings;
        Assert.Equal([(2, "dswett_microsoft")], settings.Usage.CopilotAccounts.Select(a => (a.Slot, a.Login)));
        Assert.Equal(TimeSpan.FromMinutes(10), settings.Usage.IdleInterval);
        Assert.Empty(settings.UsageProblems);

        var text = File.ReadAllText(Path.Combine(folder, HostSettings.FileName));
        Assert.Equal(1, Run("config", "set", "usage.copilotAccounts", """["gho_0123456789abcdef"]"""));
        Assert.Contains("Not written: usage.copilotAccounts entry 1 looks like a token", Said);
        Assert.DoesNotContain("gho_", Said);
        // Never on disk at all, not even while it is being checked.
        Assert.DoesNotContain(Directory.GetFiles(folder, "*", SearchOption.AllDirectories), f => File.ReadAllText(f).Contains("gho_", StringComparison.Ordinal));
        Assert.Equal(1, Run("config", "set", "usage.publish", "off"));
        Assert.Equal(text, File.ReadAllText(Path.Combine(folder, HostSettings.FileName)));

        Assert.Equal(0, Run("config", "set", "usage.publish", "false"));
        Assert.False(HostSettings.Load(folder).Settings.Usage.Publish);

        // An empty place is kept on purpose (as shadow-week.ps1 copies agent-ha-bridge's list), and
        // written: the login after it keeps its slot.
        Assert.Equal(0, Run("config", "set", "usage.copilotAccounts", "[\"alt-login\",\"\",\"third\"]"));
        Assert.Equal([(2, "alt-login"), (4, "third")], HostSettings.Load(folder).Settings.Usage.CopilotAccounts.Select(a => (a.Slot, a.Login)));
        Assert.Empty(HostSettings.Load(folder).Settings.UsageProblems);
    }

    [Fact]
    public void The_home_assistant_token_is_read_without_an_argument_kept_protected_and_never_shown()
    {
        const string token = SecretPromptTests.Token;
        const string config = """{"homeAssistant":{"baseUrl":"http://ha.test:8123"}}""";
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), config);
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(0, HaCommands.Run(["ha", "token", "set"], folder, () => token, output, error, devBuild: true, agentHaBridge: () => null, confirm: () => "yes"));
        Assert.DoesNotContain(token, output.ToString(), StringComparison.Ordinal);
        Assert.Equal(config, File.ReadAllText(Path.Combine(folder, HostSettings.FileName)));
        Assert.Equal(token, AgentBridge.HomeAssistant.HaTokenStore.Load(folder));

        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{ "homeAssistant": { "enabled": true, "baseUrl": "http://ha.test:8123" } }""");
        output = new StringWriter();
        Assert.Equal(0, HaCommands.Run(["ha", "status"], folder, () => null, output, error, devBuild: true, agentHaBridge: () => null));
        var status = output.ToString();
        Assert.Contains("development build", status, StringComparison.Ordinal);
        Assert.Contains("token: stored, protected", status, StringComparison.Ordinal);
        Assert.DoesNotContain(token, status, StringComparison.Ordinal);

        Assert.Equal(1, HaCommands.Run(["ha", "token", "set"], folder, () => "  ", output, error, devBuild: true, agentHaBridge: () => null));
        Assert.Equal(token, AgentBridge.HomeAssistant.HaTokenStore.Load(folder));
        Assert.Equal(0, HaCommands.Run(["ha", "token", "clear"], folder, () => null, output, error, devBuild: true, agentHaBridge: () => null));
        Assert.Null(AgentBridge.HomeAssistant.HaTokenStore.Load(folder));
    }

    // ha status reads what the host has recorded of Home Assistant's refusals, and never asks Home
    // Assistant; ha token set is a change, so the token gets one attempt of its own (#227).
    [Fact]
    public async Task Ha_status_says_Home_Assistant_rejected_the_token_and_ha_token_set_earns_it_one_fresh_attempt()
    {
        const string token = SecretPromptTests.Token;
        var profile = Directory.CreateDirectory(Path.Combine(folder, "default")).FullName;
        File.WriteAllText(Path.Combine(profile, HostSettings.FileName), """{ "homeAssistant": { "baseUrl": "http://ha.test:8123" } }""");
        AgentBridge.HomeAssistant.HaTokenStore.Save(profile, token);
        var guard = new AgentBridge.HomeAssistant.HaAuthGuard(AgentBridge.HomeAssistant.HaAuthGuard.FileFor(profile));
        var client = new AgentBridge.HomeAssistant.HomeAssistantClient(new Uri("http://ha.test:8123"), token, new HttpClient(new Refusing()), auth: guard);
        await Assert.ThrowsAsync<AgentBridge.HomeAssistant.HomeAssistantAuthException>(() => client.PublishAsync("t", "p", false));
        Assert.NotNull(client.Refused);

        string Status()
        {
            var output = new StringWriter();
            Assert.Equal(0, HaCommands.Run(["ha", "status"], profile, () => null, output, new StringWriter(), devBuild: false, agentHaBridge: null));
            return output.ToString();
        }
        Assert.Contains("refused: Home Assistant rejected the token: run `agent-bridge-host ha token set`", Status(), StringComparison.Ordinal);
        Assert.DoesNotContain(token, Status(), StringComparison.Ordinal);

        Assert.Equal(0, HaCommands.Run(["ha", "token", "set"], profile, () => token, new StringWriter(), new StringWriter(), devBuild: false, agentHaBridge: null, confirm: () => "yes"));
        Assert.DoesNotContain("refused:", Status(), StringComparison.Ordinal);
        var restarted = new AgentBridge.HomeAssistant.HomeAssistantClient(new Uri("http://ha.test:8123"), token, new HttpClient(new Refusing()),
            auth: new AgentBridge.HomeAssistant.HaAuthGuard(AgentBridge.HomeAssistant.HaAuthGuard.FileFor(profile)));
        Assert.Null(restarted.Refused);
    }

    // ha token set exits at once, so a reset it could not record would be lost with it: it says
    // so and fails, and the token stays held, rather than reporting a recovery that did not happen.
    [Fact]
    public async Task Ha_token_set_fails_and_says_so_when_it_cannot_record_that_the_token_was_given_again()
    {
        const string token = SecretPromptTests.Token;
        var profile = Directory.CreateDirectory(Path.Combine(folder, "default")).FullName;
        File.WriteAllText(Path.Combine(profile, HostSettings.FileName), """{ "homeAssistant": { "baseUrl": "http://ha.test:8123" } }""");
        var record = AgentBridge.HomeAssistant.HaAuthGuard.FileFor(profile);
        var client = new AgentBridge.HomeAssistant.HomeAssistantClient(new Uri("http://ha.test:8123"), token, new HttpClient(new Refusing()),
            auth: new AgentBridge.HomeAssistant.HaAuthGuard(record));
        await Assert.ThrowsAsync<AgentBridge.HomeAssistant.HomeAssistantAuthException>(() => client.PublishAsync("t", "p", false));
        Directory.CreateDirectory(record + ".tmp");

        var error = new StringWriter();
        Assert.Equal(1, HaCommands.Run(["ha", "token", "set"], profile, () => token, new StringWriter(), error, devBuild: false, agentHaBridge: null, confirm: () => "yes"));
        Assert.Contains("could not record", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(token, error.ToString(), StringComparison.Ordinal);

        Directory.Delete(record + ".tmp");
        var restarted = new AgentBridge.HomeAssistant.HomeAssistantClient(new Uri("http://ha.test:8123"), token, new HttpClient(new Refusing()),
            auth: new AgentBridge.HomeAssistant.HaAuthGuard(record));
        Assert.NotNull(restarted.Refused);
    }

    sealed class Refusing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized));
    }
}