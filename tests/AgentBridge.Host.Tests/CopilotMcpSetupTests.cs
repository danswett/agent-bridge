using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed class CopilotMcpSetupTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-mcp-setup-" + Guid.NewGuid().ToString("N"));
    string Profile => Path.Combine(root, "profiles", "default");
    string Config => Path.Combine(root, "copilot", "mcp-config.json");
    string Source => Path.Combine(root, "agent-bridge-host.exe");
    readonly StandaloneHooks hooks;
    readonly AgentSetupService setup;
    string? readOnly;

    public CopilotMcpSetupTests()
    {
        Directory.CreateDirectory(Profile);
        File.WriteAllText(Source, "fixture, never executed");
        var hook = Path.Combine(root, "agent-bridge-host-hook.exe");
        File.WriteAllText(hook, "fixture, never executed");
        hooks = new(Profile, new(Path.GetDirectoryName(Config)!, Path.Combine(root, "claude"), Path.Combine(root, "codex")),
            hook, Path.Combine(root, "legacy"), () => readOnly, new Locator(), new Runner());
        setup = new(hooks, () => readOnly);
    }

    public void Dispose() => Directory.Delete(root, true);
    sealed class Locator : IAgentLocator
    {
        public string? Find(Launcher launcher, AgentConfig config) => "fixture-" + launcher.Id;
    }
    sealed class Runner : ICommandRunner
    {
        public Task<CommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
            => throw new InvalidOperationException("No CLI process is allowed in this fixture.");
    }
    Task<AgentSetupResult> Install(bool consent = true) => setup.ApplyAsync(JsonSerializer.Deserialize<AgentSetupRequest>(
        $$"""{"agent":"copilot","action":"install","registerMcp":{{consent.ToString().ToLowerInvariant()}}}""", ProtocolJson.Options)!);
    JsonElement Result(AgentSetupResult result) => JsonSerializer.SerializeToElement(result, ProtocolJson.Options);
    void PersonalConfig()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Config)!);
        File.WriteAllText(Config, "{/*personal*/\"mcpServers\":{\"personal\":{\"command\":\"fixture\"}}}");
    }

    [Fact]
    public async Task Person_confirmed_app_setup_registers_native_MCP_with_backup_notice_and_owned_removal()
    {
        PersonalConfig();
        var original = File.ReadAllBytes(Config);
        var result = await Install();
        Assert.True(result.Completed, result.Detail);
        Assert.True(File.Exists(Config));
        var config = JsonNode.Parse(File.ReadAllText(Config), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip })!;
        Assert.Equal(Source, (string?)config["mcpServers"]!["slipgates"]!["command"]);
        var notice = Result(result).GetProperty("mcpRegistration");
        Assert.Equal(Config, notice.GetProperty("configPath").GetString());
        Assert.Equal(original, File.ReadAllBytes(notice.GetProperty("backupPath").GetString()!));
        Assert.False(Result(await Install()).TryGetProperty("mcpRegistration", out var repeated) && repeated.ValueKind != JsonValueKind.Null);
        Assert.True((await setup.ApplyAsync(new("copilot", "remove"))).Completed);
        Assert.Equal(original, File.ReadAllBytes(Config));
    }

    [AgentBridge.Transport.Tests.WindowsFact("the MCP shim is registered only on Windows")]
    public async Task An_installed_hosts_start_moves_its_owned_direct_registration_to_the_shim_copy()
    {
        File.WriteAllText(Path.Combine(Profile, "config.json"), """{"mcp":{"shim":true}}""");
        Assert.True((await Install()).Completed);
        var (installed, install) = Installed();

        installed.RefreshMcpPointer();
        Assert.NotNull(installed.MessagingMcp(true, ownedOnly: true));

        AssertShimEntry(install);
        Assert.Null(installed.McpShimProblem);
    }

    [AgentBridge.Transport.Tests.WindowsFact("the MCP shim is registered only on Windows")]
    public async Task Mcp_shim_false_moves_the_owned_registration_back_to_the_host_and_keeps_the_pointer()
    {
        File.WriteAllText(Path.Combine(Profile, "config.json"), """{"mcp":{"shim":true}}""");
        Assert.True((await Install()).Completed);
        var (installed, install) = Installed();
        installed.RefreshMcpPointer();
        Assert.NotNull(installed.MessagingMcp(true, ownedOnly: true));
        AssertShimEntry(install);
        var pointer = Path.Combine(Profile, "runtime", "mcp", "host.json");
        File.Delete(pointer);
        File.WriteAllText(Path.Combine(Profile, "config.json"), """{"mcp":{"shim":false}}""");
        (installed, _) = Installed();
        var logged = new List<string>();
        installed.McpLog = logged.Add;

        installed.RefreshMcpPointer();
        Assert.NotNull(installed.MessagingMcp(true, ownedOnly: true));

        var entry = JsonNode.Parse(File.ReadAllText(Config))!["mcpServers"]!["slipgates"]!;
        Assert.Equal(Path.Combine(install, "current", "agent-bridge-host.exe"), (string?)entry["command"]);
        Assert.Equal(["mcp"], entry["args"]!.AsArray().Select(a => (string?)a));
        Assert.StartsWith("[mcp-shim-direct] ", installed.McpShimProblem);
        Assert.Equal([installed.McpShimProblem!], logged);
        Assert.True(File.Exists(pointer));

        File.WriteAllText(Path.Combine(Profile, "config.json"), """{"mcp":{"shim":true}}""");
        Assert.NotNull(installed.MessagingMcp(true, ownedOnly: true));
        AssertShimEntry(install);
        Assert.Null(installed.McpShimProblem);
    }

    // #8713 review: a runtime copy that could not be prepared is said and not kept, so the next use tries it again.
    [AgentBridge.Transport.Tests.WindowsFact("the MCP shim is registered only on Windows")]
    public async Task A_runtime_copy_that_could_not_be_prepared_is_said_and_tried_again()
    {
        File.WriteAllText(Path.Combine(Profile, "config.json"), """{"mcp":{"shim":true}}""");
        Assert.True((await Install()).Completed);
        var (installed, install) = Installed();
        var logged = new List<string>();
        installed.McpLog = logged.Add;
        var tries = 0;
        installed.RuntimeCopier = (_, log) => { tries++; log("MCP host runtime copy unavailable (test)"); return null; };

        Assert.NotNull(installed.MessagingMcp(true, ownedOnly: true));
        AssertShimEntry(install);
        Assert.Null(installed.McpShimProblem);
        installed.RefreshMcpPointer();

        Assert.Equal(2, tries);
        Assert.Contains("MCP host runtime copy unavailable (test)", logged);
    }
    // Release gate (#7559): with mcp.shim unset, an installed host registers itself, never the shim, and says why with the fixed code.
    [AgentBridge.Transport.Tests.WindowsFact("the MCP shim is registered only on Windows")]
    public async Task With_mcp_shim_unset_an_installed_host_registers_itself_not_the_shim()
    {
        Assert.True((await Install()).Completed);
        var (installed, install) = Installed();
        var logged = new List<string>();
        installed.McpLog = logged.Add;

        installed.RefreshMcpPointer();
        Assert.NotNull(installed.MessagingMcp(true, ownedOnly: true));

        var entry = JsonNode.Parse(File.ReadAllText(Config))!["mcpServers"]!["slipgates"]!;
        Assert.Equal(Path.Combine(install, "current", "agent-bridge-host.exe"), (string?)entry["command"]);
        Assert.Equal(["mcp"], entry["args"]!.AsArray().Select(a => (string?)a));
        Assert.StartsWith("[mcp-shim-direct] ", installed.McpShimProblem);
        Assert.Contains(logged, l => l.StartsWith("[mcp-shim-direct] ", StringComparison.Ordinal));
    }

    [AgentBridge.Transport.Tests.WindowsFact("the MCP shim is registered only on Windows")]
    public void Installed_setup_adopts_an_unowned_direct_registration_as_it_did_before_the_shim()
    {
        File.WriteAllText(Path.Combine(Profile, "config.json"), """{"mcp":{"shim":true}}""");
        var (installed, install) = Installed();
        var host = Path.Combine(root, "AgentBridgeApp", "current", "agent-bridge-host.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(Config)!);
        File.WriteAllText(Config, """{"mcpServers":{"slipgates":{"type":"local","command":""" + JsonSerializer.Serialize(host) + ""","args":["mcp"],"tools":["*"]}}}""");

        Assert.NotNull(installed.MessagingMcp(true));

        AssertShimEntry(install);
    }

    (StandaloneHooks Hooks, string Install) Installed()
    {
        var install = Path.Combine(root, "AgentBridgeApp");
        var current = Path.Combine(install, "current");
        Directory.CreateDirectory(current);
        File.WriteAllText(Path.Combine(install, "Update.exe"), "fixture");
        foreach (var name in new[] { "agent-bridge-host.exe", "agent-bridge-host.dll", "agent-bridge-mcp.exe", "agent-bridge-host-hook.exe" })
        { File.WriteAllText(Path.Combine(current, name), "fixture " + name); }
        return (new StandaloneHooks(Profile, new(Path.GetDirectoryName(Config)!, Path.Combine(root, "claude"), Path.Combine(root, "codex")),
            Path.Combine(current, "agent-bridge-host-hook.exe"), Path.Combine(root, "legacy"), () => readOnly, new Locator(), new Runner()), install);
    }

    void AssertShimEntry(string install)
    {
        var entry = JsonNode.Parse(File.ReadAllText(Config))!["mcpServers"]!["slipgates"]!;
        var mcp = Path.Combine(Profile, "runtime", "mcp");
        Assert.StartsWith(mcp + Path.DirectorySeparatorChar, (string?)entry["command"]);
        Assert.Equal(["--pointer", Path.Combine(mcp, "host.json"), "--install", install], entry["args"]!.AsArray().Select(a => (string?)a));
    }

    [Fact]
    public async Task Hooks_only_remote_repair_does_not_opt_in_or_reuse_an_old_notice()
    {
        Assert.True((await Install(false)).Completed);
        Assert.False(File.Exists(Config));
        Assert.True((await Install()).Completed);
        Assert.True(File.Exists(Config));
        var result = await Install(false);
        Assert.True(result.Completed);
        Assert.False(Result(result).TryGetProperty("mcpRegistration", out var notice) && notice.ValueKind != JsonValueKind.Null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"Profile\":\"\"}")]
    [InlineData("{\"Profile\":\"C:\\\\bad\\u0000\"}")]
    public async Task Invalid_MCP_config_or_ownership_refuses_setup_before_hook_or_ownership_writes(string? owner)
    {
        PersonalConfig();
        File.WriteAllText(owner is null ? Config : Path.Combine(Path.GetDirectoryName(Config)!, "agent-bridge-mcp.json"), owner ?? "{broken");
        var before = File.ReadAllBytes(Config);
        if (owner is not null) { Assert.Throws<InvalidOperationException>(() => setup.MessagingMcp(true, ownedOnly: true)); }
        var result = await Install();
        Assert.False(result.Completed);
        Assert.Equal(before, File.ReadAllBytes(Config));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(Config)!, "agent-bridge-owner.json")));
        Assert.False(File.Exists(Path.Combine(Profile, "hooks", "agent-bridge-host-hook.exe")));
    }

    [Fact]
    public async Task A_read_only_host_cannot_register_MCP()
    {
        await Install();
        Assert.NotNull(setup.McpRegistration);
        var before = File.ReadAllBytes(Config);
        readOnly = "fixture read-only";
        Assert.Throws<InvalidOperationException>(() => setup.MessagingMcp(true));
        Assert.Null(setup.McpRegistration);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Install());
        Assert.Equal(before, File.ReadAllBytes(Config));
    }

    HostControl Control(Action<bool>? trust = null, Action<IReadOnlyList<string>>? devices = null, Action<bool>? keepAwake = null) => new(new HostControlOptions
    {
        Profile = "default", Folder = Profile, Version = "fixture", Running = new(false),
        Machine = new("machine", "Fixture", "windows", "fixture"), AgentSetup = setup,
        SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => { },
        Stop = () => { }, Restart = () => { },
        ApplyRemoteFolderTrust = trust, ApplyRemoteFolderTrustDevices = devices, ApplyDevBoxKeepAwake = keepAwake,
    });
    Task<object?> Scope(HostControl control, string scope, bool consent = false) => control.HandleAsync(null!, HostOps.Settings,
        JsonSerializer.SerializeToElement(new SettingsRequest(AgentMessagingScope: scope, RegisterMcp: consent), ProtocolJson.Options));

    [Fact]
    public async Task Messaging_on_registers_after_consent_and_off_removes_only_the_owned_entry()
    {
        PersonalConfig();
        var original = File.ReadAllBytes(Config);
        var control = Control();
        await Scope(control, "off");
        Assert.Equal(original, File.ReadAllBytes(Config));
        var saved = Assert.IsType<SettingsResult>(await Scope(control, "same-person", consent: true));
        Assert.NotNull(saved.McpRegistration);
        Assert.NotNull(control.Status().McpRegistration);
        await Scope(control, "off");
        Assert.Equal("off", control.Status().Settings.AgentMessagingScope);
        Assert.Equal(original, File.ReadAllBytes(Config));
        Assert.Null(control.Status().McpRegistration);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_only_messaging_changes_skip_implicit_MCP_but_explicit_setup_still_refuses(bool owned)
    {
        PersonalConfig();
        if (owned) { Assert.True((await Install()).Completed); }
        var before = File.ReadAllBytes(Config);
        var owner = Path.Combine(Path.GetDirectoryName(Config)!, "agent-bridge-mcp.json");
        var ownerBefore = File.Exists(owner) ? File.ReadAllBytes(owner) : null;
        readOnly = "fixture read-only";
        Assert.Null(setup.MessagingMcp(true, ownedOnly: true));
        var control = Control();
        foreach (var scope in new[] { "off", "same-person", "off", "off" })
        {
            var result = Assert.IsType<SettingsResult>(await Scope(control, scope));
            Assert.Equal(scope, result.Settings.AgentMessagingScope);
            Assert.Null(result.McpRegistration);
            Assert.Null(control.Status().McpRegistration);
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Scope(control, "same-person", consent: true));
        Assert.Contains("read-only", error.Message);
        Assert.Equal(before, File.ReadAllBytes(Config));
        Assert.Equal(ownerBefore, File.Exists(owner) ? File.ReadAllBytes(owner) : null);
    }

    // Owner ruling Dec 12: the person's turn-on that clears a kill is logged as soon as remote own-account commits, even when the
    // MCP setup after it fails (the scope stays saved; a retry takes the unchanged path and could not log it again).
    [Fact]
    public async Task Clearing_a_kill_is_logged_even_when_MCP_setup_after_it_fails()
    {
        PersonalConfig();
        File.WriteAllText(Path.Combine(Profile, "config.json"), """{"agentMessaging":{"remote":"off","scope":"off"}}""");
        File.WriteAllText(Path.Combine(Profile, "lite-kill-epoch.json"), """{"epoch":1700000000}""");
        readOnly = "fixture read-only";
        var logged = new List<string>();
        var control = new HostControl(new HostControlOptions
        {
            Profile = "default", Folder = Profile, Version = "fixture", Running = new(false),
            Machine = new("machine", "Fixture", "windows", "fixture"), AgentSetup = setup,
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => { }, Stop = () => { }, Restart = () => { },
        }, logged.Add);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Scope(control, "same-person", consent: true));

        Assert.Equal("same-person", control.Status().Settings.AgentMessagingScope);
        Assert.Contains("agent messaging remote set to own-account by the person in the app (was off); the recorded kill no longer holds messaging off", logged);
    }

    [Fact]
    public void Update_refreshes_a_consented_registration_but_never_opts_an_unowned_profile_in()
    {
        PersonalConfig();
        var original = File.ReadAllBytes(Config);
        Assert.Null(setup.MessagingMcp(true, ownedOnly: true));
        Assert.Equal(original, File.ReadAllBytes(Config));
        CopilotMcpRegistration.Plan(Path.GetDirectoryName(Config)!, Profile, Path.Combine(root, "previous.exe"), true).Apply();
        var refreshed = setup.MessagingMcp(true, ownedOnly: true);
        Assert.NotNull(refreshed);
        Assert.Contains(JsonSerializer.Serialize(Source), File.ReadAllText(Config));
        Assert.Null(setup.MessagingMcp(true, ownedOnly: true));
        File.WriteAllBytes(Config, original);
        Assert.Throws<InvalidOperationException>(() => setup.MessagingMcp(true, ownedOnly: true));
        Assert.Equal(original, File.ReadAllBytes(Config));
        Assert.NotNull(setup.MessagingMcp(true));
    }

    [Fact]
    public async Task A_scope_save_succeeds_and_says_why_when_the_MCP_entry_cannot_be_changed()
    {
        await Install();
        bool? trusted = null, keptAwake = null;
        IReadOnlyList<string>? approved = null;
        var control = Control(on => trusted = on, ids => approved = ids, on => keptAwake = on);
        await control.HandleAsync(null!, HostOps.Settings, JsonSerializer.SerializeToElement(new SettingsRequest(
            RemoteFolderTrust: true, RemoteFolderTrustDevices: [new string('a', 32)],
            DevBoxKeepAwake: true), ProtocolJson.Options));
        Assert.True(trusted);
        Assert.Single(approved!);
        Assert.True(keptAwake);
        var before = File.ReadAllBytes(Config);
        File.WriteAllText(Config, "{broken");
        // #8397: the save is not an error because of the entry; the result says what is wrong and that the rest was saved.
        var partial = Assert.IsType<SettingsResult>(await control.HandleAsync(null!, HostOps.Settings,
            JsonSerializer.SerializeToElement(new SettingsRequest(AgentMessagingScope: "off", RemoteFolderTrust: false,
                RemoteFolderTrustDevices: [], DevBoxKeepAwake: false), ProtocolJson.Options)));
        Assert.StartsWith("Messaging scope was saved. ", partial.McpProblem);
        Assert.Contains("Malformed", partial.McpProblem);
        Assert.Equal("off", partial.Settings.AgentMessagingScope);
        var savedSettings = control.Status().Settings;
        Assert.Equal("off", savedSettings.AgentMessagingScope);
        Assert.False(savedSettings.RemoteFolderTrust);
        Assert.Empty(savedSettings.RemoteFolderTrustDevices ?? []);
        Assert.False(savedSettings.DevBoxKeepAwake);
        Assert.False(trusted);
        Assert.Empty(approved!);
        Assert.False(keptAwake);
        Assert.Equal("{broken", File.ReadAllText(Config));
        Assert.Null(control.Status().McpRegistration);
        // Off again with the entry still broken: the MCP cleanup does not stop the rest of that save either.
        var again = Assert.IsType<SettingsResult>(await control.HandleAsync(null!, HostOps.Settings,
            JsonSerializer.SerializeToElement(new SettingsRequest(AgentMessagingScope: "off", DevBoxKeepAwake: true), ProtocolJson.Options)));
        Assert.StartsWith("Agent messaging is off. ", again.McpProblem);
        Assert.True(keptAwake);
        Assert.True(control.Status().Settings.DevBoxKeepAwake);
        Assert.Equal("{broken", File.ReadAllText(Config));
        File.WriteAllBytes(Config, before);
        var saved = File.ReadAllBytes(Path.Combine(Profile, "config.json"));
        await Scope(control, "off");
        Assert.False(File.Exists(Config));
        Assert.Equal(saved, File.ReadAllBytes(Path.Combine(Profile, "config.json")));
    }

    // Owner ruling Dec 12: a kill or an explicit off still prevents registration on its own, but the person turning messaging back on
    // in the app clears the kill (remote own-account), and the MCP they consented to is then registered.
    [Fact]
    public async Task A_kill_or_explicit_off_prevents_registration_until_the_person_turns_messaging_on_in_the_app()
    {
        var control = Control();
        await Scope(control, "off");
        Assert.False((await Install()).Completed);
        new AgentBridge.Host.Lite.LiteKill(Profile).Kill();
        Assert.False(File.Exists(Config));
        var on = Assert.IsType<SettingsResult>(await Scope(control, "same-person", consent: true));
        Assert.Equal("same-person", on.Settings.AgentMessagingScope);
        Assert.NotNull(on.McpRegistration);
        Assert.True(File.Exists(Config));
    }

    string Ownership => Path.Combine(Path.GetDirectoryName(Config)!, "agent-bridge-mcp.json");
    JsonNode? Slipgates() => JsonNode.Parse(File.ReadAllText(Config), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip })!["mcpServers"]!["slipgates"];

    [Fact]
    public async Task Serve_start_registers_slipgates_once_messaging_is_on_and_Copilot_is_set_up()
    {
        PersonalConfig();
        Assert.Null(setup.AutoRegisterMcp());
        Assert.Null(Slipgates());
        Assert.True((await Install(false)).Completed);
        Assert.Null(Slipgates());

        var line = setup.AutoRegisterMcp();

        Assert.StartsWith($"[{StandaloneHooks.AutoMcpCode}] slipgates registered", line);
        Assert.Equal(Source, (string?)Slipgates()!["command"]);
        Assert.Contains("personal", File.ReadAllText(Config));
        Assert.NotNull(setup.McpRegistration);
        Assert.Null(setup.AutoRegisterMcp());
    }

    [Fact]
    public async Task Serve_start_does_not_register_while_messaging_is_off_or_the_host_is_read_only()
    {
        PersonalConfig();
        var original = File.ReadAllBytes(Config);
        Assert.True((await Install(false)).Completed);
        readOnly = "fixture read-only";
        Assert.Null(setup.AutoRegisterMcp());
        readOnly = null;
        new AgentBridge.Host.Lite.LiteKill(Profile).Kill();
        Assert.Null(setup.AutoRegisterMcp());
        Assert.Equal(original, File.ReadAllBytes(Config));
    }

    [Theory]
    [InlineData("{\"profile\":\"a\",\"profile\":\"b\",\"setupCompleted\":true}")]
    [InlineData("{\"profile\":\"C:\\\\bad\\u0000\",\"setupCompleted\":true}")]
    public void A_setup_record_that_cannot_be_validated_skips_registration_without_failing_serve(string record)
    {
        PersonalConfig();
        var original = File.ReadAllBytes(Config);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Config)!, "agent-bridge-owner.json"), record);
        Assert.Null(setup.AutoRegisterMcp());
        Assert.Equal(original, File.ReadAllBytes(Config));
    }

    [Fact]
    public async Task Serve_start_never_writes_over_a_foreign_slipgates_entry()
    {
        Assert.True((await Install(false)).Completed);
        File.WriteAllText(Config, """{"mcpServers":{"slipgates":{"type":"local","command":"C:\\someone-else.exe","args":["mcp"],"tools":["*"]}}}""");
        var original = File.ReadAllBytes(Config);

        var line = setup.AutoRegisterMcp();

        Assert.StartsWith($"[{StandaloneHooks.AutoMcpCode}] not registered: ", line);
        Assert.Equal(original, File.ReadAllBytes(Config));
        Assert.False(File.Exists(Ownership));
    }

    [Fact]
    public async Task An_entry_the_person_removed_is_not_added_again_until_they_turn_messaging_on_themselves()
    {
        PersonalConfig();
        Assert.True((await Install(false)).Completed);
        Assert.NotNull(setup.AutoRegisterMcp());
        PersonalConfig();
        var removed = File.ReadAllBytes(Config);

        Assert.Contains("not added again", setup.AutoRegisterMcp());
        Assert.False(File.Exists(Ownership));
        Assert.Contains("removed slipgates earlier", setup.AutoRegisterMcp());
        Assert.Equal(removed, File.ReadAllBytes(Config));

        Assert.NotNull(setup.MessagingMcp(true));
        Assert.NotNull(Slipgates());
        Assert.Null(setup.AutoRegisterMcp());
    }

    [Fact]
    public async Task An_entry_removed_by_hand_stays_out_after_messaging_goes_off_and_on_again()
    {
        PersonalConfig();
        Assert.True((await Install(false)).Completed);
        Assert.NotNull(setup.AutoRegisterMcp());
        PersonalConfig();
        var control = Control();

        await Scope(control, "off");
        Assert.False(File.Exists(Ownership));
        await Scope(control, "same-person");

        Assert.Contains("removed slipgates earlier", setup.AutoRegisterMcp());
        Assert.Null(Slipgates());
    }

    [Fact]
    public async Task A_removal_from_a_config_with_a_byte_order_mark_is_still_the_persons_choice()
    {
        PersonalConfig();
        Assert.True((await Install(false)).Completed);
        Assert.NotNull(setup.AutoRegisterMcp());
        PersonalConfig();
        File.WriteAllBytes(Config, [0xef, 0xbb, 0xbf, .. File.ReadAllBytes(Config)]);

        await Scope(Control(), "off");

        Assert.True(File.Exists(Path.Combine(Profile, "mcp-optout.json")));
    }

    [Fact]
    public async Task Another_profiles_ownership_record_never_writes_this_profiles_opt_out()
    {
        PersonalConfig();
        Assert.True((await Install(false)).Completed);
        File.WriteAllText(Ownership, JsonSerializer.Serialize(new { Profile = Path.Combine(root, "profiles", "other"), Entry = new { }, CreatedFile = false, CreatedMap = false }));

        var line = setup.AutoRegisterMcp();

        Assert.Null(line);
        Assert.False(File.Exists(Path.Combine(Profile, "mcp-optout.json")));
        Assert.Null(Slipgates());
    }

    [Fact]
    public async Task A_malformed_mcpServers_map_is_not_read_as_a_removal()
    {
        Assert.True((await Install(false)).Completed);
        Assert.NotNull(setup.AutoRegisterMcp());
        File.WriteAllText(Config, """{"mcpServers":[]}""");

        Assert.Null(setup.AutoRegisterMcp());
        Assert.False(File.Exists(Path.Combine(Profile, "mcp-optout.json")));
        Assert.True(File.Exists(Ownership));
    }

    [Fact]
    public async Task Removing_Copilots_setup_keeps_slipgates_out_of_a_later_setup_without_the_MCP_tick()
    {
        PersonalConfig();
        Assert.True((await Install()).Completed);
        Assert.True((await setup.ApplyAsync(new("copilot", "remove"))).Completed);
        Assert.True((await Install(false)).Completed);

        Assert.Contains("removed slipgates earlier", setup.AutoRegisterMcp());
        Assert.Null(Slipgates());

        Assert.True((await Install()).Completed);
        Assert.NotNull(Slipgates());
        Assert.Null(setup.AutoRegisterMcp());
    }
}
