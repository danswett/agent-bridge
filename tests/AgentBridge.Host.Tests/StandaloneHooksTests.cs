using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.Hooks;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Intake;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Protocol;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Migration;
using AgentBridge.Local;
using Xunit;

public sealed class StandaloneHooksTests : IDisposable
{
    readonly Xunit.Abstractions.ITestOutputHelper output;
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-hooks-" + Guid.NewGuid().ToString("N"));
    readonly CodexRunner codex = new();
    readonly Locator locator = new();
    readonly List<string> links = [];
    Process? runningHook;
    string? active;
    string Profile => Path.Combine(root, "profiles", "default");
    string Source => Path.Combine(root, "source.exe");
    string McpHost => Path.Combine(root, "agent-bridge-host.exe");
    string Hook => Path.Combine(Profile, "hooks", "agent-bridge-host-hook.exe");
    string Legacy => Path.Combine(root, "legacy");
    IntakeState.AgentHomes Homes => new(Path.Combine(root, "copilot"), Path.Combine(root, "claude"), Path.Combine(root, "codex"));
    string Owner(string agent) => Path.Combine(agent switch { "copilot" => Homes.Copilot, "claude" => Homes.Claude, _ => Homes.Codex }, "agent-bridge-owner.json");
    string Registration(string agent) => agent switch
    {
        "copilot" => Path.Combine(Homes.Copilot, "hooks", "agent-bridge.json"),
        "claude" => Path.Combine(Homes.Claude, "settings.json"),
        _ => Path.Combine(Profile, "hooks", "codex", "plugins", "agent-bridge", "hooks.json"),
    };
    StandaloneHooks Setup => new(Profile, Homes, Source, Legacy, () => active, locator, codex);

    public StandaloneHooksTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        this.output = output;
        Directory.CreateDirectory(root);
        File.WriteAllText(Source, "native hook fixture");
        File.WriteAllText(McpHost, "native host fixture");
        codex.Root = Path.Combine(Profile, "hooks", "codex");
    }

    public void Dispose()
    {
        if (runningHook is { } running)
        {
            try
            {
                try
                {
                    if (!running.HasExited)
                    {
                        running.StandardInput.WriteLine("release");
                        running.StandardInput.Close();
                    }
                    // Wait on the process handle: an exit notification can precede
                    // Windows releasing the renamed executable image.
                    Assert.True(running.WaitForExit(TimeSpan.FromSeconds(5)), "The fixture hook did not exit after releasing stdin.");
                }
                finally
                {
                    if (!running.WaitForExit(TimeSpan.Zero))
                    {
                        running.Kill(entireProcessTree: true);
                        Assert.True(running.WaitForExit(TimeSpan.FromSeconds(5)), "The fixture hook did not exit after being killed.");
                    }
                }
            }
            finally
            {
                running.Dispose();
                runningHook = null;
            }
        }
        foreach (var link in links) { Directory.Delete(link); }
        // The exited hook's image can stay locked for a moment after the process is gone (#2558).
        TempFolder.TryDelete(root, TimeSpan.FromSeconds(30));
    }
    static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
    static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();
    string[] Listing() => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .Order().Select(p => p + ":" + Convert.ToHexString(File.ReadAllBytes(p))).ToArray();

    [Theory]
    [InlineData("copilot", "preToolUse", "agentStop", "notification")]
    [InlineData("claude", "PreToolUse", "SessionStart", "UserPromptSubmit")]
    [InlineData("codex", "PermissionRequest", "SessionStart", "SessionEnd")]
    public async Task Fresh_setup_is_repeatable_and_points_new_sessions_at_the_private_intake(string agent, params string[] events)
    {
        await Setup.InstallAsync(agent, false, TextWriter.Null);
        var (state, problem) = IntakeState.Load(Profile);
        Assert.Null(problem);
        Assert.True(state!.Standalone);
        Assert.Equal(Homes, state.Homes);
        Assert.Equal(Path.Combine(Profile, "runtime"), state.RuntimeRoot);
        Assert.Equal(state.RuntimeRoot, (string?)Read(Path.Combine(Profile, "hooks", HookRunner.PointerFile))["runtimeRoot"]);
        Assert.Equal(File.ReadAllBytes(Source), File.ReadAllBytes(Hook));
        var hooks = Read(Registration(agent))["hooks"]!.AsObject();
        foreach (var name in events) { Assert.Single(hooks[name]!.AsArray()); }
        var before = File.ReadAllText(Registration(agent));
        await Setup.InstallAsync(agent, false, TextWriter.Null);
        Assert.Equal(before, File.ReadAllText(Registration(agent)));
        Assert.Equal(state, IntakeState.Load(Profile).State);
        if (agent == "codex")
        {
            Assert.Equal(1, codex.Calls.Count(c => c.SequenceEqual(new[] { "plugin", "marketplace", "add", codex.Root })));
            Assert.Equal(3, (int)hooks["SessionEnd"]![0]!["hooks"]![0]!["timeout"]!);
        }
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task A_dry_run_does_not_create_any_files(string agent)
    {
        var before = Listing();
        await Setup.InstallAsync(agent, true, TextWriter.Null);
        Assert.Equal(before, Listing());
        Assert.All(codex.Calls, c => Assert.Equal("list", c[2]));
    }

    [Fact]
    public async Task Settings_setup_uses_the_owned_backend_and_requires_an_explicit_restart()
    {
        var service = new AgentSetupService(Setup, () => null);

        var installed = await service.ApplyAsync(new AgentSetupRequest("agency", "install"));

        Assert.True(installed.Completed);
        Assert.True(installed.RestartRequired);
        Assert.True(service.RestartRequired);
        Assert.True(File.Exists(Owner("copilot")));
        Assert.NotNull(IntakeState.Load(Profile).State);
        Assert.Contains("start new agent sessions", installed.Detail);

        var removed = await service.ApplyAsync(new AgentSetupRequest("copilot", "remove"));

        Assert.True(removed.Completed);
        Assert.False(File.Exists(Registration("copilot")));
        Assert.True(File.Exists(Hook));
    }

    [Theory]
    [InlineData("copilot", "existing")]
    [InlineData("agency", "existing")]
    [InlineData("claude", "existing")]
    [InlineData("codex", "existing")]
    [InlineData("copilot", "fresh")]
    [InlineData("claude", "fresh")]
    [InlineData("codex", "fresh")]
    [InlineData("copilot", "legacy")]
    [InlineData("claude", "legacy")]
    [InlineData("codex", "legacy")]
    public async Task Consented_setup_registers_native_MCP_with_backup_notice_and_no_op_repair(string agent, string mode)
    {
        var home = agent switch { "claude" => Homes.Claude, "codex" => Homes.Codex, _ => Homes.Copilot };
        var config = Path.Combine(home, agent switch { "claude" => ".claude.json", "codex" => "config.toml", _ => "mcp-config.json" });
        var original = agent == "codex" ? "# personal config\nmodel = \"fixture\"\n" : "{\"personal\" : [1, 2]}\r\n";
        if (mode == "legacy")
        {
            if (agent == "codex") { codex.LegacyMcp(McpHost); original += codex.McpTable(); }
            else
            {
                var manual = new JsonObject { ["type"] = agent == "claude" ? "stdio" : "local",
                    ["command"] = McpHost, ["args"] = new JsonArray("mcp") };
                if (agent != "claude") { manual["tools"] = new JsonArray("*"); }
                original = new JsonObject { ["mcpServers"] = new JsonObject { ["agent-bridge"] = manual } }.ToJsonString();
            }
        }
        if (mode != "fresh") { Write(config, original); }
        codex.McpConfig = config;
        var service = new AgentSetupService(Setup, () => null);
        var installed = await service.ApplyAsync(new(agent, "install", RegisterMcp: true));
        Assert.True(installed.Completed, installed.Detail);
        Assert.NotNull(installed.McpRegistration);
        Assert.Equal(config, installed.McpRegistration.ConfigPath);
        Assert.Equal(mode == "legacy", installed.McpRegistration.Migrated);
        if (mode == "fresh") { Assert.Null(installed.McpRegistration.BackupPath); }
        else
        {
            Assert.Equal(original, File.ReadAllText(installed.McpRegistration.BackupPath!));
            Assert.True(DeviceMacFile.IsPrivate(installed.McpRegistration.BackupPath!));
        }
        var registered = File.ReadAllBytes(config);
        if (agent != "codex")
        {
            var entry = Read(config)["mcpServers"]!["slipgates"]!;
            Assert.Equal(McpHost, (string?)entry["command"]);
            Assert.Equal("mcp", (string?)entry["args"]![0]);
            Assert.Equal("default", (string?)entry["env"]!["AGENT_BRIDGE_PROFILE"]);
            Assert.Equal(agent == "claude" ? "stdio" : "local", (string?)entry["type"]);
        }
        var repeated = await service.ApplyAsync(new(agent, "install", RegisterMcp: true));
        Assert.True(repeated.Completed, repeated.Detail);
        Assert.Null(repeated.McpRegistration);
        Assert.Equal(registered, File.ReadAllBytes(config));
        Assert.Equal(mode == "fresh" ? 0 : 1, Directory.GetFiles(home, "*.bak").Length);
    }

    [Theory]
    [InlineData("command", "\"foreign.exe\"", "agent-bridge")]
    [InlineData("command", "\"foreign.exe\"", "slipgates")]
    [InlineData("args", "[\"--foreign\"]", "agent-bridge")]
    [InlineData("args", "[\"--foreign\"]", "slipgates")]
    [InlineData("env", "{\"FOREIGN\":\"1\"}", "agent-bridge")]
    [InlineData("env", "{\"FOREIGN\":\"1\"}", "slipgates")]
    [InlineData("missing", "null", "agent-bridge")]
    [InlineData("hidden", "null", "slipgates")]
    public async Task Codex_MCP_projected_transport_cannot_authorize_a_different_user_config(string field, string value, string name)
    {
        codex.McpConfig = Path.Combine(Homes.Codex, "config.toml");
        codex.LegacyMcp(McpHost);
        codex.Mcp!["name"] = name;
        var projected = codex.Mcp.DeepClone().AsObject();
        if (field is not ("missing" or "hidden")) { codex.Mcp["transport"]![field] = JsonNode.Parse(value); }
        Write(codex.McpConfig, "# personal config\n" + (field == "missing" ? "" : codex.McpTable()));
        codex.Mcp = field == "hidden" ? null : projected;
        var before = Listing();
        var result = await new AgentSetupService(Setup, () => null).ApplyAsync(new("codex", "install", true));
        Assert.False(result.Completed);
        Assert.Contains("edited", result.Detail);
        Assert.Equal(before, Listing());
        Assert.DoesNotContain(codex.Calls, c => c[0] == "mcp" && c[1] is "add" or "remove");
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task Hooks_only_setup_never_adds_an_MCP_server(string agent)
    {
        var result = await new AgentSetupService(Setup, () => null).ApplyAsync(new(agent, "install"));
        Assert.True(result.Completed, result.Detail);
        Assert.Null(result.McpRegistration);
        Assert.DoesNotContain(Directory.GetFiles(root, "*", SearchOption.AllDirectories),
            p => Path.GetFileName(p) is "mcp-config.json" or ".claude.json" or "config.toml");
    }

    [Theory]
    [InlineData("enabled_tools", "[]")]
    [InlineData("disabled_tools", "[\"reply_to_agent_session\"]")]
    [InlineData("startup_timeout_sec", "30")]
    [InlineData("tool_timeout_sec", "120")]
    [InlineData("required", "true", false)]
    [InlineData("default_tools_approval_mode", "\"approve\"", false)]
    [InlineData("tools", "{ reply_to_agent_session = { enabled = false } }", false)]
    [InlineData("\"requ\\u0069red\"", "true", false, "slipgates")]
    public async Task Codex_MCP_customizations_are_refused_before_any_mutation(string field, string value, bool projected = true, string name = "agent-bridge")
    {
        codex.McpConfig = Path.Combine(Homes.Codex, "config.toml");
        Write(codex.McpConfig, $"[mcp_servers.{name}]\n{field} = {value}\n");
        codex.LegacyMcp(McpHost);
        codex.Mcp!["name"] = name;
        if (projected) { codex.Mcp[field] = JsonNode.Parse(value); }
        var before = Listing();
        var result = await new AgentSetupService(Setup, () => null).ApplyAsync(new("codex", "install", true));
        Assert.False(result.Completed);
        Assert.Contains("edited", result.Detail);
        Assert.Equal(before, Listing());
        Assert.DoesNotContain(codex.Calls, c => c[0] == "mcp" && c[1] is "add" or "remove");
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("add")]
    [InlineData("migration")]
    public async Task Codex_MCP_failure_keeps_prior_config_or_a_private_recoverable_backup(string mode)
    {
        codex.McpConfig = Path.Combine(Homes.Codex, "config.toml");
        const string personal = "# unchanged fixture\n";
        var foreign = mode == "foreign";
        if (mode != "add") { codex.LegacyMcp(foreign ? Path.Combine(root, "foreign.exe") : McpHost); }
        var original = personal + (mode == "add" ? "" : codex.McpTable());
        Write(codex.McpConfig, original);
        codex.FailMcpAdd = !foreign;
        var result = await new AgentSetupService(Setup, () => null).ApplyAsync(new("codex", "install", true));
        Assert.False(result.Completed);
        Assert.Null(result.McpRegistration);
        Assert.Equal(mode == "migration" ? personal : original, File.ReadAllText(codex.McpConfig));
        Assert.DoesNotContain("private fixture output", result.Detail);
        Assert.Equal(!foreign, File.Exists(Owner("codex")));
        if (!foreign)
        {
            Assert.NotEqual(true, (bool?)Read(Owner("codex"))["setupCompleted"]);
            var backup = Assert.Single(Directory.GetFiles(Homes.Codex, "*.bak"));
            Assert.Equal(original, File.ReadAllText(backup));
            Assert.True(DeviceMacFile.IsPrivate(backup));
            Assert.Contains(backup, result.Detail);
        }
    }

    // #9015: removing Claude's or Codex's setup left their slipgates entry naming the profile's MCP shim, so uninstall could
    // never delete the shim's folder. Removal now takes this profile's entry with it, as Copilot's already did.
    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task Removing_setup_removes_this_profiles_MCP_entry_and_its_record(string agent)
    {
        var home = agent == "claude" ? Homes.Claude : Homes.Codex;
        var config = Path.Combine(home, agent == "claude" ? ".claude.json" : "config.toml");
        var personal = agent == "claude" ? "{\"personal\": 1, \"mcpServers\": {\"other\": {\"command\": \"mine\"}}}" : "# personal\n";
        Write(config, personal);
        codex.McpConfig = config;
        var service = new AgentSetupService(Setup, () => null);
        Assert.True((await service.ApplyAsync(new(agent, "install", RegisterMcp: true))).Completed);
        var record = Path.Combine(home, "agent-bridge-mcp.json");
        Assert.True(File.Exists(record));

        await Setup.RemoveAsync(agent, false, TextWriter.Null);

        Assert.False(File.Exists(record));
        if (agent == "codex")
        {
            Assert.Null(codex.Mcp);
            Assert.Contains(codex.Calls, c => c.SequenceEqual(new[] { "mcp", "remove", "slipgates" }));
            Assert.Equal(personal, File.ReadAllText(config));
        }
        else
        {
            var servers = Read(config)["mcpServers"]!.AsObject();
            Assert.False(servers.ContainsKey("slipgates"));
            Assert.Equal("mine", (string?)servers["other"]!["command"]);
            Assert.Equal(1, (int)Read(config)["personal"]!);
        }
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task Removing_setup_leaves_an_MCP_entry_it_does_not_own(string agent)
    {
        var home = agent == "claude" ? Homes.Claude : Homes.Codex;
        var config = Path.Combine(home, agent == "claude" ? ".claude.json" : "config.toml");
        await Setup.InstallAsync(agent, false, TextWriter.Null);
        codex.McpConfig = config;
        string original;
        if (agent == "codex") { codex.LegacyMcp(Path.Combine(root, "foreign.exe")); codex.Mcp!["name"] = "slipgates"; original = codex.McpTable(); }
        else { original = "{\"mcpServers\": {\"slipgates\": {\"command\": \"foreign.exe\", \"args\": []}}}"; }
        Write(config, original);

        await Setup.RemoveAsync(agent, false, TextWriter.Null);

        Assert.False(File.Exists(Owner(agent)));
        Assert.Equal(original, File.ReadAllText(config));
        Assert.DoesNotContain(codex.Calls, c => c[0] == "mcp" && c[1] == "remove");
    }

    [Fact]
    public async Task Removing_Codex_setup_refuses_when_its_owned_MCP_entry_was_edited()
    {
        codex.McpConfig = Path.Combine(Homes.Codex, "config.toml");
        Assert.True((await new AgentSetupService(Setup, () => null).ApplyAsync(new("codex", "install", RegisterMcp: true))).Completed);
        codex.Mcp!["transport"]!["command"] = Path.Combine(root, "edited.exe");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.RemoveAsync("codex", false, TextWriter.Null));

        Assert.NotNull(codex.Mcp);
        Assert.True(File.Exists(Path.Combine(Homes.Codex, "agent-bridge-mcp.json")));
        Assert.Equal(true, (bool?)Read(Owner("codex"))["setupCompleted"]);
    }

    string Instructions(string agent) => agent switch
    {
        "copilot" => Path.Combine(Homes.Copilot, "instructions", "agent-bridge.instructions.md"),
        "claude" => Path.Combine(Homes.Claude, "CLAUDE.md"),
        _ => Path.Combine(Homes.Codex, "AGENTS.md"),
    };

    [Fact]
    public async Task Cleanup_uses_saved_homes_and_leaves_unowned_agents_and_user_guidance_alone()
    {
        Write(Instructions("claude"), "User instructions\n");
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        Write(Owner("codex"), new JsonObject { ["version"] = 1, ["profile"] = Path.Combine(root, "other-profile") }.ToJsonString());
        var foreign = File.ReadAllBytes(Owner("codex"));
        using var errors = new StringWriter();

        var result = await HookCommands.CleanupAsync(Profile, homes =>
        {
            Assert.Equal(Homes, homes);
            return new StandaloneHooks(Profile, homes, Source, Legacy, () => active, locator, codex);
        }, TextWriter.Null, errors);

        Assert.Equal(0, result);
        Assert.Equal("", errors.ToString());
        Assert.False(File.Exists(Owner("claude")));
        Assert.Equal("User instructions\n", File.ReadAllText(Instructions("claude")));
        Assert.Equal(foreign, File.ReadAllBytes(Owner("codex")));
        Assert.True(File.Exists(Hook));
        Assert.NotNull(IntakeState.Load(Profile).State);
    }

    [Fact]
    public async Task Cleanup_reports_partial_failure_and_still_disconnects_other_owned_agents()
    {
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        Write(Instructions("copilot"), "<!-- agent-bridge-owner:damaged -->\n");
        var broken = File.ReadAllBytes(Instructions("copilot"));
        using var errors = new StringWriter();

        var result = await HookCommands.CleanupAsync(Profile, _ => Setup, TextWriter.Null, errors);

        Assert.Equal(1, result);
        Assert.Contains("incomplete", errors.ToString());
        Assert.True(File.Exists(Owner("copilot")));
        Assert.Equal(broken, File.ReadAllBytes(Instructions("copilot")));
        Assert.False(File.Exists(Owner("claude")));
        Assert.False(File.Exists(Instructions("claude")));
    }

    [Theory]
    [InlineData("{invalid")]
    [InlineData("[]")]
    [InlineData("{\"version\":\"invalid\"}")]
    [InlineData("{\"version\":1.5}")]
    [InlineData("{\"version\":2147483648}")]
    [InlineData("{\"version\":1,\"profile\":\"relative-profile\"}")]
    public async Task Cleanup_preserves_invalid_ownership_and_still_removes_other_valid_owned_agents(string damaged)
    {
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        Write(Owner("copilot"), damaged);
        var before = File.ReadAllBytes(Owner("copilot"));
        using var errors = new StringWriter();

        var result = await HookCommands.CleanupAsync(Profile, _ => Setup, TextWriter.Null, errors);

        Assert.Equal(1, result);
        Assert.Contains("copilot", errors.ToString());
        Assert.Equal(before, File.ReadAllBytes(Owner("copilot")));
        Assert.True(File.Exists(Registration("copilot")));
        Assert.False(File.Exists(Owner("claude")));
        Assert.False(File.Exists(Instructions("claude")));
    }

    [Fact]
    public async Task Cleanup_reports_an_ownership_directory_as_failure_and_continues_other_valid_agents()
    {
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        File.Delete(Owner("copilot"));
        Directory.CreateDirectory(Owner("copilot"));
        using var errors = new StringWriter();

        var result = await HookCommands.CleanupAsync(Profile, _ => Setup, TextWriter.Null, errors);

        Assert.Equal(1, result);
        Assert.Contains(Owner("copilot"), errors.ToString());
        Assert.True(Directory.Exists(Owner("copilot")));
        Assert.True(File.Exists(Registration("copilot")));
        Assert.False(File.Exists(Owner("claude")));
    }

    [Fact]
    public async Task Cleanup_reports_an_unreadable_owner_and_preserves_it_while_removing_other_valid_agents()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        var before = File.ReadAllBytes(Owner("copilot"));
        using var errors = new StringWriter();
        using (var unreadable = new FileStream(Owner("copilot"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = await HookCommands.CleanupAsync(Profile, _ => Setup, TextWriter.Null, errors);

            Assert.Equal(1, result);
            Assert.Contains("copilot", errors.ToString());
            Assert.True(File.Exists(Registration("copilot")));
            Assert.False(File.Exists(Owner("claude")));
        }
        Assert.Equal(before, File.ReadAllBytes(Owner("copilot")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cleanup_never_guesses_homes_or_takes_over_migrated_hooks(bool migrated)
    {
        if (migrated)
        {
            new IntakeState(Path.Combine(root, "legacy-runtime"), Legacy, "legacy", DateTimeOffset.UtcNow) { Homes = Homes }.Save(Profile);
        }
        var before = Listing();
        using var output = new StringWriter();

        var result = await HookCommands.CleanupAsync(Profile, _ => throw new InvalidOperationException("Must not create a writer"), output, TextWriter.Null);

        Assert.Equal(0, result);
        Assert.Contains(migrated ? "Migrated hooks were left alone" : "no automatic cleanup was attempted", output.ToString());
        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task Cleanup_refuses_unreadable_intake_instead_of_reporting_success()
    {
        Write(Path.Combine(Profile, IntakeState.FileName), "{invalid");
        var before = Listing();
        using var errors = new StringWriter();

        var result = await HookCommands.CleanupAsync(Profile, _ => throw new InvalidOperationException("Must not create a writer"), TextWriter.Null, errors);

        Assert.Equal(1, result);
        Assert.Contains("Hook cleanup incomplete", errors.ToString());
        Assert.Equal(before, Listing());
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task Setup_adds_owned_guidance_and_removal_restores_existing_text_exactly(string agent)
    {
        var path = Instructions(agent);
        Write(path, "User guidance\r\n\r\nDo not change this text.");
        var before = File.ReadAllBytes(path);

        await Setup.InstallAsync(agent, false, TextWriter.Null);

        Assert.StartsWith(Encoding.UTF8.GetString(before), File.ReadAllText(path));
        Assert.Contains("agent@session", File.ReadAllText(path));
        Assert.Contains("Never sweep", File.ReadAllText(path));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(Profile, "hooks", "backups", "instructions", $"{agent}.bin")));
        var installed = File.ReadAllBytes(path);
        await Setup.InstallAsync(agent, false, TextWriter.Null);
        Assert.Equal(installed, File.ReadAllBytes(path));
        await Setup.RemoveAsync(agent, false, TextWriter.Null);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(1, " \r\n\r\n")]
    [InlineData(2, "User guidance\nNo final newline")]
    [InlineData(3, "User guidance\rOnly CR endings\r")]
    public async Task Instruction_round_trips_preserve_BOM_encoding_whitespace_and_line_endings(int format, string text)
    {
        Encoding encoding = format switch
        {
            0 => new UTF8Encoding(true, true),
            1 => new UnicodeEncoding(false, true, true),
            2 => new UnicodeEncoding(true, true, true),
            _ => new UTF32Encoding(false, true, true),
        };
        var path = Instructions("claude");
        Directory.CreateDirectory(Homes.Claude);
        byte[] before = [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
        File.WriteAllBytes(path, before);

        await Setup.InstallAsync("claude", false, TextWriter.Null);
        Assert.Equal(encoding.GetPreamble(), File.ReadAllBytes(path)[..encoding.GetPreamble().Length]);
        Assert.Contains("agent@session", File.ReadAllText(path));
        await Setup.RemoveAsync("claude", false, TextWriter.Null);

        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task A_new_instruction_file_is_removed_but_later_user_additions_survive_repair_and_removal()
    {
        var path = Instructions("claude");
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        Assert.True(File.Exists(path));
        await Setup.RemoveAsync("claude", false, TextWriter.Null);
        Assert.False(File.Exists(path));

        await Setup.InstallAsync("claude", false, TextWriter.Null);
        File.AppendAllText(path, "\nUser additions\n\n");
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        await Setup.RemoveAsync("claude", false, TextWriter.Null);

        Assert.Equal("\nUser additions\n\n", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("<!-- agent-bridge-owner:broken -->")]
    [InlineData("<!-- /agent-bridge-owner -->")]
    [InlineData("<!-- agent-bridge-owner:0000000000000000000000000000000000000000000000000000000000000000;created=1;separator=0 -->\nForeign\n<!-- /agent-bridge-owner -->\n")]
    [InlineData("<!-- agent-ha-bridge-owner:0123456789abcdef0123456789abcdef -->\nLegacy")]
    public async Task Foreign_or_incomplete_guidance_refuses_setup_before_any_mutation(string text)
    {
        Write(Instructions("claude"), text);
        var before = Listing();

        await Assert.ThrowsAnyAsync<InvalidDataException>(() => Setup.InstallAsync("claude", false, TextWriter.Null));

        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task Unsupported_instruction_encoding_is_refused_without_losing_bytes()
    {
        var path = Instructions("claude");
        Directory.CreateDirectory(Homes.Claude);
        File.WriteAllBytes(path, [0xff, 0x80, 0xc0]);
        var before = Listing();

        await Assert.ThrowsAsync<InvalidDataException>(() => Setup.InstallAsync("claude", false, TextWriter.Null));

        Assert.Equal(before, Listing());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retained_legacy_guidance_at_alternate_locations_blocks_all_fresh_setup(bool copilot)
    {
        var path = copilot ? Path.Combine(Homes.Copilot, "instructions", "agent-ha-bridge.instructions.md")
            : Path.Combine(Homes.Codex, "AGENTS.override.md");
        Write(path, "<!-- agent-ha-bridge-owner:0123456789abcdef0123456789abcdef -->\nLegacy\n");
        var before = Listing();

        Exception exception = copilot
            ? await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync("claude", false, TextWriter.Null))
            : await Assert.ThrowsAsync<InvalidDataException>(() => Setup.InstallAsync("claude", false, TextWriter.Null));

        Assert.Contains("legacy", exception.Message);
        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task Codex_setup_refuses_shadowing_user_overrides_without_changing_any_files()
    {
        Write(Path.Combine(Homes.Codex, "AGENTS.override.md"), "User guidance\n");
        var before = Listing();

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => Setup.InstallAsync("codex", false, TextWriter.Null));

        Assert.Contains("overrides AGENTS.md", exception.Message);
        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task Codex_removal_preserves_an_override_created_after_installation()
    {
        await Setup.InstallAsync("codex", false, TextWriter.Null);
        var path = Path.Combine(Homes.Codex, "AGENTS.override.md");
        Write(path, "User guidance\n");

        await Setup.RemoveAsync("codex", false, TextWriter.Null);

        Assert.Equal("User guidance\n", File.ReadAllText(path));
        Assert.False(File.Exists(Instructions("codex")));
        Assert.False(File.Exists(Path.Combine(Homes.Codex, "agent-bridge-owner.json")));
    }

    [Fact]
    public async Task Shared_symbolic_instruction_targets_are_refused_before_any_mutation()
    {
        if (OperatingSystem.IsWindows()) { return; } // File symlinks require privileges on Windows; Linux CI covers this.
        var shared = Path.Combine(root, "shared-instructions.md");
        Write(shared, "User guidance\n");
        Directory.CreateDirectory(Homes.Claude);
        Directory.CreateDirectory(Homes.Codex);
        File.CreateSymbolicLink(Instructions("claude"), shared);
        File.CreateSymbolicLink(Instructions("codex"), shared);
        var before = Listing();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync("claude", false, TextWriter.Null));

        Assert.Contains("shared targets", exception.Message);
        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task Damaged_owned_guidance_refuses_removal_before_hooks_or_ownership_change()
    {
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        var path = Instructions("claude");
        File.WriteAllText(path, File.ReadAllText(path).Replace("<!-- /agent-bridge-owner -->", ""));
        var before = Listing();

        await Assert.ThrowsAnyAsync<InvalidDataException>(() => Setup.RemoveAsync("claude", false, TextWriter.Null));

        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task A_concurrent_instruction_save_is_preserved_and_failed_setup_remains_repairable()
    {
        var path = Instructions("claude");
        Write(path, "Original\n");
        DurableFile.BeforeCommit.Value = target =>
        {
            if (target == path) { File.WriteAllText(path, "Concurrent user save\n"); }
        };
        try
        {
            await Assert.ThrowsAsync<DurableFile.ChangedMeanwhileException>(() => Setup.InstallAsync("claude", false, TextWriter.Null));
        }
        finally { DurableFile.BeforeCommit.Value = null; }
        Assert.Equal("Concurrent user save\n", File.ReadAllText(path));
        Assert.True(File.Exists(Owner("claude")));

        await Setup.InstallAsync("claude", false, TextWriter.Null);
        await Setup.RemoveAsync("claude", false, TextWriter.Null);

        Assert.Equal("Concurrent user save\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task A_failed_Settings_setup_reports_partial_work_and_can_be_repaired()
    {
        var service = new AgentSetupService(Setup, () => null);
        codex.FailPlugin = true;

        var failed = await service.ApplyAsync(new AgentSetupRequest("codex", "install"));

        Assert.False(failed.Completed);
        Assert.Contains("incomplete", failed.Detail);
        Assert.True(File.Exists(Owner("codex")));
        Assert.Null(IntakeState.Load(Profile).State);
        codex.FailPlugin = false;

        Assert.True((await service.ApplyAsync(new AgentSetupRequest("codex", "install"))).Completed);
        Assert.NotNull(IntakeState.Load(Profile).State);
    }

    async Task<AgentReadiness> Readiness(string agent)
    {
        await using var service = new AgentReadinessService(Profile, Homes, LaunchConfig.Default,
            new Locator { Locate = (_, _) => null }, codex, () => null);
        return (await service.RefreshAsync(fresh: true)).Agents.Single(a => a.Id == agent);
    }

    [Fact]
    public async Task Only_a_fully_completed_setup_is_reported_completed_and_a_failed_repair_reverts_it_to_incomplete()
    {
        // Intake is already enabled by another agent, as in the #705 review scenario.
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        Assert.True((bool?)Read(Owner("claude"))["setupCompleted"]);
        codex.FailPlugin = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync("codex", false, TextWriter.Null));

        Assert.True(File.Exists(Owner("codex")));
        Assert.Null(Read(Owner("codex"))["setupCompleted"]);
        var interrupted = await Readiness("codex");
        Assert.Equal(HookSetupState.Incomplete, interrupted.HookSetup);
        Assert.Equal(ReadinessState.Failed, interrupted.Hooks.State);
        Assert.DoesNotContain("owned setup record", interrupted.Hooks.Detail);
        Assert.Equal(HookSetupState.Completed, (await Readiness("claude")).HookSetup);

        codex.FailPlugin = false;
        await Setup.InstallAsync("codex", false, TextWriter.Null);
        var repaired = await Readiness("codex");
        Assert.Equal(HookSetupState.Completed, repaired.HookSetup);
        // Completed setup is not evidence that hooks run in a new session.
        Assert.Equal(ReadinessState.Unknown, repaired.Hooks.State);
        Assert.Equal(ReadinessState.Unknown, repaired.Activation.State);

        codex.FailPlugin = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync("codex", false, TextWriter.Null));

        Assert.Null(Read(Owner("codex"))["setupCompleted"]);
        Assert.Equal(HookSetupState.Incomplete, (await Readiness("codex")).HookSetup);
        Assert.Equal(ReadinessState.Failed, (await Readiness("codex")).Hooks.State);
    }

    [Fact]
    public async Task Settings_setup_refuses_read_only_and_host_shutdown_without_writes()
    {
        var before = Listing();
        var service = new AgentSetupService(Setup, () => "fixture read-only host");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyAsync(new AgentSetupRequest("claude", "install")));
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        var stopped = new AgentSetupService(Setup, () => null, stop.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped.ApplyAsync(new AgentSetupRequest("claude", "install")));

        Assert.Equal(before, Listing());
        Assert.False(service.RestartRequired);
        Assert.False(stopped.RestartRequired);
    }

    [Fact]
    public async Task Settings_setup_serializes_agents_and_rechecks_read_only_after_waiting()
    {
        Directory.CreateDirectory(Homes.Codex);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        codex.WaitOnList = async () => { entered.TrySetResult(); await release.Task; };
        var service = new AgentSetupService(Setup, () => active);
        var first = service.ApplyAsync(new AgentSetupRequest("copilot", "install"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = service.ApplyAsync(new AgentSetupRequest("claude", "install"));
        Assert.False(second.IsCompleted);
        active = "fixture read-only change while queued";
        release.SetResult();

        Assert.False((await first).Completed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second);
        Assert.False(File.Exists(Owner("copilot")));
        Assert.False(File.Exists(Owner("claude")));
    }

    [Theory]
    [InlineData("unknown", "install")]
    [InlineData("claude", "unknown")]
    public async Task Unknown_Settings_setup_actions_do_not_mutate_configuration(string agent, string action)
    {
        var before = Listing();
        var service = new AgentSetupService(Setup, () => null);

        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyAsync(new AgentSetupRequest(agent, action)));
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyAsync(new AgentSetupRequest("claude", "remove", true)));

        Assert.Equal(before, Listing());
        Assert.False(service.RestartRequired);
    }

    [Fact]
    public async Task Claude_setup_and_removal_preserve_other_settings_and_hooks_including_later_edits()
    {
        var original = """
            {"model":"user-model","hooks":{"SessionStart":[{"hooks":[{"type":"command","command":"user-hook"}]}]}}
            """;
        Write(Registration("claude"), original);
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        Assert.Equal(original, File.ReadAllText(Path.Combine(Profile, "hooks", "backups", "claude-settings.json")));
        var settings = Read(Registration("claude"));
        settings["new-setting"] = true;
        // A person's hook in a group that also holds one of ours must survive removal.
        settings["hooks"]!["SessionStart"]![1]!["hooks"]!.AsArray().Add(new JsonObject { ["command"] = "later-hook" });
        Write(Registration("claude"), settings.ToJsonString());
        await Setup.RemoveAsync("claude", false, TextWriter.Null);
        var remaining = Read(Registration("claude"));
        Assert.Equal("user-model", (string?)remaining["model"]);
        Assert.True((bool)remaining["new-setting"]!);
        Assert.Equal(2, remaining["hooks"]!["SessionStart"]!.AsArray().Count);
        Assert.DoesNotContain(Hook, remaining.ToJsonString());
        Assert.False(File.Exists(Owner("claude")));
        Assert.True(File.Exists(Hook)); // Already-running sessions still need their executable.
        Assert.NotNull(IntakeState.Load(Profile).State);
        Assert.Equal(original, File.ReadAllText(Path.Combine(Profile, "hooks", "backups", "claude-settings.json")));
    }

    [Theory]
    [InlineData("{\"model\":\"user-model\",\"hooks\":{\"SessionStart\":[{\"hooks\":[{\"type\":\"command\",\"command\":\"user-hook\"}]}]}}", false)]
    [InlineData("{\r\n    // the person's note\r\n    \"model\": \"user-model\",\r\n    \"permissions\": { \"allow\": [ \"Bash(git status)\", ], },\r\n}\r\n", false)]
    [InlineData("{\n\t\"env\": {\"A\": \"1\"}\n}\n", true)]
    public async Task Claude_removal_restores_unchanged_original_settings_byte_for_byte(string original, bool bom)
    {
        byte[] bytes = [.. bom ? new byte[] { 0xEF, 0xBB, 0xBF } : Array.Empty<byte>(), .. Encoding.UTF8.GetBytes(original)];
        Directory.CreateDirectory(Homes.Claude);
        File.WriteAllBytes(Registration("claude"), bytes);
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        Assert.NotEqual(bytes, File.ReadAllBytes(Registration("claude")));

        await Setup.RemoveAsync("claude", false, TextWriter.Null);

        Assert.Equal(bytes, File.ReadAllBytes(Registration("claude")));
        Assert.False(File.Exists(Owner("claude")));
    }

    [Fact]
    public async Task Claude_removal_keeps_empty_settings_whose_backup_is_missing()
    {
        Write(Registration("claude"), "{}");
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        File.Delete(Path.Combine(Profile, "hooks", "backups", "claude-settings.json"));

        await Setup.RemoveAsync("claude", false, TextWriter.Null);

        Assert.Empty(Read(Registration("claude")));
        Assert.False(File.Exists(Owner("claude")));
    }

    [Fact]
    public async Task Claude_removal_after_later_edits_keeps_them_and_leaves_the_backup_untouched()
    {
        var original = "{\r\n  // the person's note\r\n  \"model\": \"user-model\",\r\n}\r\n";
        var backup = Path.Combine(Profile, "hooks", "backups", "claude-settings.json");
        Write(Registration("claude"), original);
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        var settings = Read(Registration("claude"));
        settings["theme"] = "dark";
        Write(Registration("claude"), settings.ToJsonString());

        await Setup.RemoveAsync("claude", false, TextWriter.Null);

        var remaining = Read(Registration("claude"));
        Assert.Equal("user-model", (string?)remaining["model"]);
        Assert.Equal("dark", (string?)remaining["theme"]);
        Assert.Null(remaining["hooks"]);
        Assert.Equal(original, File.ReadAllText(backup));
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("[]")]
    [InlineData("{\"model\":\"user-model\",\"model\":\"user-model\"}")]
    public async Task Claude_removal_warns_about_an_unreadable_backup_and_still_removes_only_owned_hooks(string damaged)
    {
        var backup = Path.Combine(Profile, "hooks", "backups", "claude-settings.json");
        Write(Registration("claude"), """{"model":"user-model"}""");
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        File.WriteAllText(backup, damaged);
        var output = new StringWriter();

        await Setup.RemoveAsync("claude", false, output);

        Assert.Contains($"Warning: {backup} is unreadable", output.ToString());
        var remaining = Read(Registration("claude"));
        Assert.Equal("user-model", (string?)remaining["model"]);
        Assert.Null(remaining["hooks"]);
        Assert.Equal(damaged, File.ReadAllText(backup));
        Assert.False(File.Exists(Owner("claude")));
    }

    [Fact]
    public async Task Claude_removal_warns_about_a_backup_that_became_a_directory_and_still_removes_only_owned_hooks()
    {
        var backup = Path.Combine(Profile, "hooks", "backups", "claude-settings.json");
        Write(Registration("claude"), """{"model":"user-model"}""");
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        File.Delete(backup);
        Directory.CreateDirectory(backup);
        var output = new StringWriter();

        await Setup.RemoveAsync("claude", false, output);

        Assert.Contains($"Warning: {backup} is unreadable", output.ToString());
        var remaining = Read(Registration("claude"));
        Assert.Equal("user-model", (string?)remaining["model"]);
        Assert.Null(remaining["hooks"]);
        Assert.True(Directory.Exists(backup));
        Assert.False(File.Exists(Owner("claude")));
    }

    sealed class WindowsLockFactAttribute : FactAttribute
    {
        public WindowsLockFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) { Skip = "Windows share modes make a held file unreadable"; }
        }
    }

    [WindowsLockFact]
    public async Task Claude_removal_warns_about_a_locked_backup_and_still_removes_only_owned_hooks()
    {
        var backup = Path.Combine(Profile, "hooks", "backups", "claude-settings.json");
        Write(Registration("claude"), """{"model":"user-model"}""");
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        var before = File.ReadAllBytes(backup);
        var output = new StringWriter();

        using (new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Setup.RemoveAsync("claude", false, output);
        }

        Assert.Contains($"Warning: {backup} is unreadable", output.ToString());
        var remaining = Read(Registration("claude"));
        Assert.Equal("user-model", (string?)remaining["model"]);
        Assert.Null(remaining["hooks"]);
        Assert.Equal(before, File.ReadAllBytes(backup));
        Assert.False(File.Exists(Owner("claude")));
    }

    [Fact]
    public async Task Claude_removal_recognizes_a_differently_cased_Windows_profile_without_orphaning_hooks()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        var sameProfile = new StandaloneHooks(Profile.ToUpperInvariant(), Homes, Source, Legacy, () => active, locator, codex);

        await sameProfile.RemoveAsync("claude", false, TextWriter.Null);

        Assert.Null(Read(Registration("claude"))["hooks"]);
        Assert.False(File.Exists(Owner("claude")));
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        Assert.Single(Read(Registration("claude"))["hooks"]!["SessionStart"]!.AsArray());
    }

    [Fact]
    public async Task Equivalent_agent_home_paths_allow_reinstall_and_removal_without_changing_the_saved_homes()
    {
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        string Equivalent(string path) => (OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path) + Path.DirectorySeparatorChar;
        var equivalent = new IntakeState.AgentHomes(Equivalent(Homes.Copilot), Equivalent(Homes.Claude), Equivalent(Homes.Codex));
        var setup = new StandaloneHooks(Profile, equivalent, Source, Legacy, () => active, locator, codex);

        await setup.InstallAsync("copilot", false, TextWriter.Null);
        await setup.RemoveAsync("claude", false, TextWriter.Null);

        Assert.False(File.Exists(Owner("claude")));
        Assert.Equal(Homes, IntakeState.Load(Profile).State!.Homes);
    }

    [Fact]
    public async Task A_genuinely_different_agent_home_still_refuses_setup_without_mutation()
    {
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        var other = Homes with { Claude = Path.Combine(root, "other-claude") };
        var setup = new StandaloneHooks(Profile, other, Source, Legacy, () => active, locator, codex);
        var before = Listing();

        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.InstallAsync("copilot", false, TextWriter.Null));

        Assert.Equal(before, Listing());
    }

    [Theory]
    [InlineData("copilot", "claude")]
    [InlineData("copilot", "codex")]
    [InlineData("claude", "codex")]
    public async Task Shared_agent_homes_are_refused_before_any_hook_or_ownership_write(string first, string second)
    {
        var homes = Homes;
        var shared = first == "copilot" ? homes.Copilot : homes.Claude;
        shared = (OperatingSystem.IsWindows() ? shared.ToUpperInvariant() : shared) + Path.DirectorySeparatorChar;
        homes = second == "claude" ? homes with { Claude = shared } : homes with { Codex = shared };
        var setup = new StandaloneHooks(Profile, homes, Source, Legacy, () => active, locator, codex);
        var before = Listing();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => setup.InstallAsync(first, false, TextWriter.Null));

        Assert.Contains("separate agent homes", error.Message);
        Assert.Equal(before, Listing());
        Assert.Empty(codex.Calls);
    }

    [WindowsHomeTheory]
    [InlineData(@"\\server\share\agents", @"\\?\UNC\server\share\agents\")]
    [InlineData(@"\\SERVER\SHARE\AGENTS\", @"\\?\unc\server\share\agents")]
    public void Extended_UNC_home_and_marketplace_paths_match_their_normal_form_without_changing_share_identity(string normal, string extended)
    {
        Assert.True(StandaloneHooks.Same(normal, extended));
        Assert.False(StandaloneHooks.Same(@"\\other-server\share\agents", extended));
        Assert.False(StandaloneHooks.Same(@"\\server\other-share\agents", extended));
    }

    sealed class WindowsHomeTheoryAttribute : TheoryAttribute
    {
        public WindowsHomeTheoryAttribute()
        {
            if (!OperatingSystem.IsWindows()) { Skip = "Windows extended UNC path syntax"; }
        }
    }

    [Theory]
    [InlineData("[]", true)]
    [InlineData("{\"hooks\":false}", true)]
    [InlineData("{\"hooks\":false}", false)]
    [InlineData("{\"hooks\":{\"SessionStart\":[{\"hooks\":false}]}}", true)]
    [InlineData("{\"hooks\":{\"SessionStart\":[{\"hooks\":false}]}}", false)]
    [InlineData("{\"hooks\":{\"SessionStart\":[{}]}}", true)]
    [InlineData("{\"hooks\":{\"SessionStart\":[null]}}", false)]
    [InlineData("{\"hooks\":{\"SessionStart\":[{\"hooks\":[false]}]}}", true)]
    public async Task Invalid_Claude_settings_return_a_failed_command_with_a_diagnostic_including_dry_runs(string settings, bool dryRun)
    {
        Write(Registration("claude"), settings);
        var before = Listing();
        using var error = new StringWriter();

        var result = await HookCommands.RunSetupAsync(Setup, ["claude"], true, dryRun, TextWriter.Null, error);

        Assert.Equal(1, result);
        Assert.Contains("Hook setup incomplete:", error.ToString());
        Assert.Contains("it was left alone", error.ToString());
        Assert.Equal(before, Listing());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Malformed_nested_Claude_hooks_block_removal_without_losing_ownership(bool dryRun)
    {
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        var settings = Read(Registration("claude"));
        settings["hooks"]!["SessionStart"]!.AsArray().Add(new JsonObject { ["hooks"] = false });
        Write(Registration("claude"), settings.ToJsonString());
        var before = Listing();
        using var error = new StringWriter();

        var result = await HookCommands.RunSetupAsync(Setup, ["claude"], false, dryRun, TextWriter.Null, error);

        Assert.Equal(1, result);
        Assert.Contains("hooks.SessionStart", error.ToString());
        Assert.Contains("it was left alone", error.ToString());
        Assert.Equal(before, Listing());
    }

    static string GitBash => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe");

    sealed class GitBashFactAttribute : FactAttribute
    {
        public GitBashFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || !File.Exists(GitBash)) { Skip = "Windows Git Bash is required to parse Claude hook commands"; }
        }
    }

    [GitBashFact]
    [Trait("Category", "Process")]
    public async Task Claude_commands_keep_shell_metacharacters_literal_in_the_executable_path()
    {
        var profile = Path.Combine(root, "profile $work $(printf injected) 'quoted' `printf substituted`");
        var hook = Path.Combine(profile, "hooks", "agent-bridge-host-hook.exe");
        var setup = new StandaloneHooks(profile, Homes, Source, Legacy, () => active, locator, codex);
        await setup.InstallAsync("claude", false, TextWriter.Null);
        var command = (string)Read(Registration("claude"))["hooks"]!["SessionStart"]![0]!["hooks"]![0]!["command"]!;
        var start = new ProcessStartInfo(GitBash, ["--noprofile", "--norc", "-c",
            "capture() { printf '%s\\n' \"$@\"; }; capture " + command])
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["work"] = "expanded";
        using var process = Process.Start(start)!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(0, process.ExitCode);
            Assert.Equal("", await error);
            Assert.Equal(hook + "\nclaude\nregister\n", (await output).Replace("\r\n", "\n"));
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
        await setup.InstallAsync("claude", false, TextWriter.Null);
        await setup.RemoveAsync("claude", false, TextWriter.Null);
        Assert.Null(Read(Registration("claude"))["hooks"]);
        Assert.False(File.Exists(Owner("claude")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Existing_double_quoted_Claude_commands_can_be_repaired_or_removed_without_touching_user_hooks(bool repair)
    {
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        var settings = Read(Registration("claude"));
        foreach (var group in settings["hooks"]!.AsObject().SelectMany(p => p.Value!.AsArray()))
        {
            var entry = group!["hooks"]![0]!;
            var command = (string)entry["command"]!;
            entry["command"] = $"\"{Hook}\" claude {command[(command.LastIndexOf(' ') + 1)..]}";
        }
        settings["hooks"]!["SessionStart"]![0]!["hooks"]!.AsArray().Add(new JsonObject { ["command"] = "user-hook" });
        Write(Registration("claude"), settings.ToJsonString());

        if (repair) { await Setup.InstallAsync("claude", false, TextWriter.Null); }
        await Setup.RemoveAsync("claude", false, TextWriter.Null);

        var groups = Read(Registration("claude"))["hooks"]!["SessionStart"]!.AsArray();
        Assert.Single(groups);
        Assert.Equal("user-hook", (string?)Assert.Single(groups[0]!["hooks"]!.AsArray())!["command"]);
        Assert.False(File.Exists(Owner("claude")));
    }

    [Fact]
    public async Task Removing_an_agent_from_preexisting_shared_homes_preserves_the_other_agents_hooks_and_ownership()
    {
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        var homes = Homes with { Copilot = Homes.Claude };
        (IntakeState.Load(Profile).State! with { Homes = homes }).Save(Profile);
        Write(Path.Combine(homes.Copilot, "hooks", "agent-bridge.json"), "{\"version\":1,\"hooks\":{}}");
        var setup = new StandaloneHooks(Profile, homes, Source, Legacy, () => active, locator, codex);
        var before = Listing();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => setup.RemoveAsync("copilot", false, TextWriter.Null));

        Assert.Contains("separate agent homes", error.Message);
        Assert.Equal(before, Listing());
        Assert.True(File.Exists(Owner("claude")));
    }

    [Theory]
    [Trait("Category", "Process")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Homes_beneath_linked_parent_directories_cannot_share_ownership_even_before_the_homes_exist(bool exists)
    {
        var parent = Path.Combine(root, "home-parent");
        var alias = Path.Combine(root, "home-alias");
        Directory.CreateDirectory(parent);
        Link(alias, parent);
        var shared = Path.Combine(parent, "shared");
        if (exists) { Directory.CreateDirectory(shared); }
        var homes = Homes with { Copilot = shared, Claude = Path.Combine(alias, "shared") };
        var setup = new StandaloneHooks(Profile, homes, Source, Legacy, () => active, locator, codex);
        var before = Listing();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => setup.InstallAsync("copilot", false, TextWriter.Null));

        Assert.Contains("separate agent homes", error.Message);
        Assert.Equal(before, Listing());
        var separate = new StandaloneHooks(Profile, homes with { Copilot = homes.Claude, Claude = Homes.Claude },
            Source, Legacy, () => active, locator, codex);
        await separate.InstallAsync("copilot", false, TextWriter.Null);
        await separate.InstallAsync("claude", false, TextWriter.Null);
        await separate.RemoveAsync("copilot", false, TextWriter.Null);
        Assert.True(File.Exists(Owner("claude")));
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task Removing_through_a_link_cannot_orphan_another_agents_ownership()
    {
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        var alias = Path.Combine(root, "claude-alias");
        Link(alias, Homes.Claude);
        var homes = Homes with { Copilot = alias };
        (IntakeState.Load(Profile).State! with { Homes = homes }).Save(Profile);
        Write(Path.Combine(alias, "hooks", "agent-bridge.json"), "{\"version\":1,\"hooks\":{}}");
        var setup = new StandaloneHooks(Profile, homes, Source, Legacy, () => active, locator, codex);
        var before = Listing();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => setup.RemoveAsync("copilot", false, TextWriter.Null));

        Assert.Contains("separate agent homes", error.Message);
        Assert.Equal(before, Listing());
        Assert.True(File.Exists(Owner("claude")));
    }

    void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); }
        else
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        links.Add(link);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CLI_setup_recovers_an_unknown_Claude_mode_only_from_its_matching_invocation_profile(bool explicitConfigDir)
    {
        var current = new SessionSourceOptions
        {
            CopilotHome = Homes.Copilot, ClaudeHome = Homes.Claude + Path.DirectorySeparatorChar, CodexHome = Homes.Codex,
            ClaudeConfigDirExplicit = explicitConfigDir,
        };

        Assert.Equal(explicitConfigDir, HookCommands.ClaudeModeFor(Homes, current, setup: true));
        Assert.Null(HookCommands.ClaudeModeFor(Homes, current, setup: false));
        Assert.Null(HookCommands.ClaudeModeFor(Homes with { Claude = Path.Combine(root, "other-claude") }, current, setup: true));
        Assert.Equal(!explicitConfigDir, HookCommands.ClaudeModeFor(Homes with { ClaudeConfigDirExplicit = !explicitConfigDir }, current, setup: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retrying_setup_records_a_previously_unknown_Claude_mode_and_does_not_reset_it(bool explicitConfigDir)
    {
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        var homes = Homes with { ClaudeConfigDirExplicit = explicitConfigDir };
        var setup = new StandaloneHooks(Profile, homes, Source, Legacy, () => active, locator, codex);

        await setup.InstallAsync("copilot", false, TextWriter.Null);
        await Setup.InstallAsync("copilot", false, TextWriter.Null);

        Assert.Equal(homes, IntakeState.Load(Profile).State!.Homes);
    }

    void ConfigurePath(string agent, string path) => Write(Path.Combine(Profile, HostSettings.FileName),
        new JsonObject { ["launch"] = new JsonObject { ["agents"] = new JsonObject { [agent] = new JsonObject { ["path"] = path } } } }.ToJsonString());

    [Theory]
    [InlineData("copilot", "copilot")]
    [InlineData("copilot", "agency")]
    [InlineData("claude", "claude")]
    [InlineData("codex", "codex")]
    public async Task Hook_setup_uses_the_profiles_configured_CLI_even_when_it_is_not_on_PATH(string agent, string configured)
    {
        ConfigurePath(configured, Path.Combine(root, "custom-cli.exe"));
        locator.Locate = (_, config) => config.Path;

        await Setup.InstallAsync(agent, false, TextWriter.Null);

        Assert.True(File.Exists(Owner(agent)));
        Assert.NotNull(IntakeState.Load(Profile).State);
    }

    [Fact]
    public async Task Codex_removal_uses_the_profiles_configured_CLI_even_when_it_is_not_on_PATH()
    {
        await Setup.InstallAsync("codex", false, TextWriter.Null);
        ConfigurePath("codex", Path.Combine(root, "custom-codex.exe"));
        locator.Locate = (_, config) => config.Path;

        await Setup.RemoveAsync("codex", false, TextWriter.Null);

        Assert.False(codex.Present);
        Assert.False(File.Exists(Owner("codex")));
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("{\"launch\":{\"agents\":false}}")]
    public async Task Broken_profile_settings_do_not_silently_select_a_different_CLI_or_write_hooks(string config)
    {
        Write(Path.Combine(Profile, HostSettings.FileName), config);
        var before = Listing();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync("claude", false, TextWriter.Null));

        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task Refresh_replaces_the_Windows_hook_while_its_previous_image_is_running()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), Source, overwrite: true);
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        var running = runningHook = Process.Start(new ProcessStartInfo(Hook, "/d /c set /p answer=ready")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
        })!;
        Assert.True(await ReadHookReadinessAsync(running) > 0);
        Assert.False(running.HasExited);
        File.WriteAllText(Source, "the next hook version");

        StandaloneHooks.Refresh(Profile, Source);

        Assert.Equal("the next hook version", File.ReadAllText(Hook));
        Assert.False(running.HasExited);
    }

    // Redirected stdout is a synchronous pipe; its blocking read must not queue behind
    // other process tests' occupied thread-pool workers.
    internal static Task<int> ReadHookReadinessAsync(Process running) =>
        Task.Factory.StartNew(() => running.StandardOutput.Read(new char[1], 0, 1),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    [Trait("Category", "Process")]
    public async Task Windows_hook_readiness_does_not_wait_for_a_busy_thread_pool()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(typeof(AgentBridge.Host.Tests.Program).Assembly.Location);
        start.ArgumentList.Add("hook-readiness-contention");
        using var child = Process.Start(start)!;
        try
        {
            var output = child.StandardOutput.ReadToEndAsync();
            var error = child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(child.ExitCode == 0, await output + await error);
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); }
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task Cleanup_waits_for_a_replaced_Windows_hook_that_outlives_the_test_body()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var fixture = new StandaloneHooksTests(output);
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), fixture.Source, overwrite: true);
        await fixture.Setup.InstallAsync("copilot", false, TextWriter.Null);
        using var running = Process.Start(new ProcessStartInfo(fixture.Hook, "/d /c set /p answer=ready")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
        })!;
        using var exitWitness = Process.GetProcessById(running.Id);
        fixture.runningHook = running;
        try
        {
            Assert.True(await ReadHookReadinessAsync(running) > 0);
            File.WriteAllText(fixture.Source, "the next hook version");
            StandaloneHooks.Refresh(fixture.Profile, fixture.Source);
            Assert.True(File.Exists(fixture.Hook + ".old"));
            Assert.False(exitWitness.WaitForExit(TimeSpan.Zero));

            fixture.Dispose();

            Assert.True(exitWitness.WaitForExit(TimeSpan.Zero));
            Assert.False(Directory.Exists(fixture.root));
        }
        finally
        {
            if (!exitWitness.WaitForExit(TimeSpan.Zero)) { exitWitness.Kill(entireProcessTree: true); }
            Assert.True(exitWitness.WaitForExit(TimeSpan.FromSeconds(5)));
            if (Directory.Exists(fixture.root)) { fixture.Dispose(); }
        }
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task Refresh_replaces_the_running_Windows_hook_fifty_consecutive_times()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var elapsed = Stopwatch.StartNew();
        for (var run = 0; run < 50; run++)
        {
            var start = elapsed.Elapsed;
            using var fixture = new StandaloneHooksTests(output);
            var created = elapsed.Elapsed;
            output.WriteLine($"Refresh iteration {run}: create={created - start}; body starting at {created}");
            await fixture.Refresh_replaces_the_Windows_hook_while_its_previous_image_is_running();
            output.WriteLine($"Refresh iteration {run}: body={elapsed.Elapsed - created}");
        }
    }

    [Fact]
    public async Task Startup_refresh_does_not_race_a_hook_setup_or_migration_holding_the_shared_lock()
    {
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        var previous = File.ReadAllBytes(Hook);
        File.WriteAllText(Source, "the next hook version");
        using (new FileStream(Path.Combine(Path.GetDirectoryName(Profile)!, "migration.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => StandaloneHooks.Refresh(Profile, Source));
            Assert.Equal(previous, File.ReadAllBytes(Hook));
        }

        StandaloneHooks.Refresh(Profile, Source);
        Assert.Equal("the next hook version", File.ReadAllText(Hook));
    }

    [Fact]
    public async Task An_interrupted_refresh_restores_the_previous_hook_even_when_the_new_source_is_missing()
    {
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        var previous = File.ReadAllBytes(Hook);
        File.Move(Hook, Hook + ".old");
        File.Delete(Source);

        Assert.Throws<FileNotFoundException>(() => StandaloneHooks.Refresh(Profile, Source));

        Assert.Equal(previous, File.ReadAllBytes(Hook));
    }

    [Fact]
    public async Task Copilot_removal_leaves_other_entries_added_to_the_owned_file_and_can_be_reinstalled()
    {
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        var settings = Read(Registration("copilot"));
        settings["hooks"]!["agentStop"]!.AsArray().Add(new JsonObject { ["type"] = "command", ["exec"] = "other-hook" });
        Write(Registration("copilot"), settings.ToJsonString());
        await Setup.RemoveAsync("copilot", false, TextWriter.Null);
        var entries = Read(Registration("copilot"))["hooks"]!["agentStop"]!.AsArray();
        Assert.Single(entries);
        Assert.Equal("other-hook", (string?)entries[0]!["exec"]);
        Assert.Null(Read(Owner("copilot"))["setupCompleted"]);
        Assert.Equal(HookSetupState.Incomplete, (await Readiness("copilot")).HookSetup);
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        Assert.Equal(2, Read(Registration("copilot"))["hooks"]!["agentStop"]!.AsArray().Count);
        Assert.Equal(HookSetupState.Completed, (await Readiness("copilot")).HookSetup);
    }

    [Fact]
    public async Task Copilot_can_be_reinstalled_after_removing_its_last_hook()
    {
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        await Setup.RemoveAsync("copilot", false, TextWriter.Null);
        Assert.False(File.Exists(Registration("copilot")));
        Assert.False(File.Exists(Owner("copilot")));
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        Assert.Single(Read(Registration("copilot"))["hooks"]!["agentStop"]!.AsArray());
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("active")]
    [InlineData("owner")]
    [InlineData("migration")]
    [InlineData("legacy-hooks")]
    [InlineData("unowned-hooks")]
    public async Task Legacy_or_foreign_ownership_refuses_setup_without_mutation(string reason)
    {
        switch (reason)
        {
            case "legacy": Write(Path.Combine(Legacy, "installation.json"), "{}"); break;
            case "active": active = "probe could not check"; break;
            case "owner": Write(Owner("copilot"), new JsonObject { ["version"] = 1, ["profile"] = Path.Combine(root, "other") }.ToJsonString()); break;
            case "migration": new IntakeState(Path.Combine(Legacy, "runtime"), Legacy, "legacy-id", DateTimeOffset.UtcNow).Save(Profile); break;
            case "legacy-hooks": Write(Path.Combine(Homes.Copilot, "hooks", "decision-notifier.json"), "{}"); break;
            case "unowned-hooks": Write(Registration("copilot"), "{}"); break;
        }
        var before = Listing();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync("copilot", false, TextWriter.Null));
        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task Malformed_settings_are_not_replaced_or_claimed()
    {
        Write(Registration("claude"), "{broken");
        var before = Listing();
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => Setup.InstallAsync("claude", false, TextWriter.Null));
        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task Claude_metadata_mentioning_the_bridge_is_not_mistaken_for_unowned_hooks()
    {
        Write(Registration("claude"), """{"description":"Working on agent-bridge","hooks":{"SessionStart":[{"hooks":[{"command":"user-hook"}]}]}}""");
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        Assert.Equal("Working on agent-bridge", (string?)Read(Registration("claude"))["description"]);
        Assert.Equal(2, Read(Registration("claude"))["hooks"]!["SessionStart"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("claude", "agent-bridge-host-hook.exe claude register")]
    [InlineData("claude", "pwsh -File C:\\tools\\ha-bridge\\register.ps1")]
    [InlineData("copilot", "agent-bridge-host-hook.exe claude register")]
    [InlineData("copilot", "pwsh -File C:\\tools\\ha-bridge\\register.ps1")]
    [InlineData("codex", "agent-bridge-host-hook.exe claude register")]
    [InlineData("codex", "pwsh -File C:\\tools\\ha-bridge\\register.ps1")]
    public async Task Unowned_Claude_bridge_commands_are_refused_even_without_a_legacy_directory(string agent, string command)
    {
        Write(Registration("claude"), new JsonObject
        {
            ["hooks"] = new JsonObject { ["SessionStart"] = new JsonArray(new JsonObject
            {
                ["hooks"] = new JsonArray(new JsonObject { ["command"] = command }),
            }) },
        }.ToJsonString());
        var before = Listing();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync(agent, false, TextWriter.Null));
        Assert.Equal(before, Listing());
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("codex")]
    public async Task Owned_standalone_Claude_commands_do_not_prevent_setting_up_another_agent(string agent)
    {
        await Setup.InstallAsync("claude", false, TextWriter.Null);

        await Setup.InstallAsync(agent, false, TextWriter.Null);

        Assert.True(File.Exists(Owner(agent)));
        Assert.True(File.Exists(Owner("claude")));
    }

    [Fact]
    public async Task A_Claude_ownership_marker_does_not_hide_an_additional_legacy_command()
    {
        await Setup.InstallAsync("claude", false, TextWriter.Null);
        var settings = Read(Registration("claude"));
        settings["hooks"]!["SessionStart"]![0]!["hooks"]!.AsArray().Add(new JsonObject { ["command"] = "pwsh -File C:\\tools\\ha-bridge\\register.ps1" });
        Write(Registration("claude"), settings.ToJsonString());
        var before = Listing();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync("copilot", false, TextWriter.Null));

        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task Codex_failure_is_explicit_and_retry_uses_the_owned_marketplace_without_changing_trust()
    {
        var trust = Path.Combine(Homes.Codex, "config.toml");
        Write(trust, "[hooks.state]\n\"user-hook\" = \"trusted\"\n");
        codex.FailPlugin = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync("codex", false, TextWriter.Null));
        Assert.True(File.Exists(Owner("codex")));
        Assert.Null(IntakeState.Load(Profile).State);
        codex.FailPlugin = false;
        await Setup.InstallAsync("codex", false, TextWriter.Null);
        await Setup.RemoveAsync("codex", false, TextWriter.Null);
        Assert.False(codex.Present);
        Assert.False(File.Exists(Owner("codex")));
        Assert.Equal("[hooks.state]\n\"user-hook\" = \"trusted\"\n", File.ReadAllText(trust));
        Assert.Equal(1, codex.Calls.Count(c => c[2] == "add" && c[1] == "marketplace"));
    }

    [Fact]
    public async Task A_cancelled_removal_clears_completion_before_its_first_cleanup_step_and_stays_repairable()
    {
        await Setup.InstallAsync("codex", false, TextWriter.Null);
        Assert.True((bool?)Read(Owner("codex"))["setupCompleted"]);
        using var stop = new CancellationTokenSource();
        bool? completedAtFirstCleanup = true;
        codex.OnPluginRemove = () => { completedAtFirstCleanup = (bool?)Read(Owner("codex"))["setupCompleted"]; stop.Cancel(); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Setup.RemoveAsync("codex", false, TextWriter.Null, stop.Token));

        Assert.Null(completedAtFirstCleanup);
        Assert.True(codex.Present);
        Assert.Null(Read(Owner("codex"))["setupCompleted"]);
        var interrupted = await Readiness("codex");
        Assert.Equal(HookSetupState.Incomplete, interrupted.HookSetup);
        Assert.Equal(ReadinessState.Failed, interrupted.Hooks.State);
    }

    [Fact]
    public async Task A_removal_that_removes_the_Codex_plugin_but_not_its_marketplace_stays_owned_and_incomplete()
    {
        await Setup.InstallAsync("codex", false, TextWriter.Null);
        codex.FailMarketplace = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.RemoveAsync("codex", false, TextWriter.Null));

        Assert.Contains(codex.Calls, c => c.Length > 1 && c[0] == "plugin" && c[1] == "remove");
        Assert.True(File.Exists(Owner("codex")));
        Assert.Null(Read(Owner("codex"))["setupCompleted"]);
        var partial = await Readiness("codex");
        Assert.Equal(HookSetupState.Incomplete, partial.HookSetup);
        Assert.Equal(ReadinessState.Failed, partial.Hooks.State);

        codex.FailMarketplace = false;
        await Setup.RemoveAsync("codex", false, TextWriter.Null);
        Assert.False(codex.Present);
        Assert.False(File.Exists(Owner("codex")));
    }

    [Fact]
    public async Task Codex_marketplace_errors_identify_the_target_without_echoing_private_CLI_output()
    {
        codex.FailMarketplace = true;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync("codex", false, TextWriter.Null));

        Assert.Contains($"plugin marketplace add {codex.Root}", error.Message);
        Assert.DoesNotContain("private-cli-output", error.Message);
        Assert.Contains("hook operation is incomplete", error.Message);
    }

    [Fact]
    public async Task A_foreign_Codex_marketplace_is_not_claimed()
    {
        Directory.CreateDirectory(Homes.Codex);
        codex.Present = true;
        var before = Listing();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync("codex", false, TextWriter.Null));
        Assert.Equal(before, Listing());
    }

    [Theory]
    [InlineData("codex", "agent-ha-bridge", false)]
    [InlineData("codex", "copilot-ha-bridge", false)]
    [InlineData("codex", "agent-ha-bridge", true)]
    [InlineData("codex", "copilot-ha-bridge", true)]
    [InlineData("copilot", "agent-ha-bridge", false)]
    [InlineData("copilot", "copilot-ha-bridge", false)]
    [InlineData("copilot", "agent-ha-bridge", true)]
    [InlineData("copilot", "copilot-ha-bridge", true)]
    [InlineData("claude", "agent-ha-bridge", false)]
    [InlineData("claude", "copilot-ha-bridge", false)]
    [InlineData("claude", "agent-ha-bridge", true)]
    [InlineData("claude", "copilot-ha-bridge", true)]
    public async Task A_legacy_Codex_marketplace_refuses_setup_even_when_its_old_directory_is_gone(string agent, string marketplace, bool owned)
    {
        if (owned) { await Setup.InstallAsync("codex", false, TextWriter.Null); }
        Directory.CreateDirectory(Homes.Codex);
        codex.LegacyMarketplace = marketplace;
        var before = Listing();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync(agent, false, TextWriter.Null));

        Assert.Equal(before, Listing());
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    public async Task An_existing_Codex_home_must_be_checkable_before_another_agent_is_registered(string agent)
    {
        Directory.CreateDirectory(Homes.Codex);
        locator.Locate = (launcher, _) => launcher.Id == "codex" ? null : "fixture-" + launcher.Id;
        var before = Listing();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync(agent, false, TextWriter.Null));

        Assert.Contains("existing Codex home", error.Message);
        Assert.Equal(before, Listing());
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    public async Task Another_agents_setup_checks_the_configured_Codex_CLI_without_installing_Codex_hooks(string agent)
    {
        Directory.CreateDirectory(Homes.Codex);
        var executable = Path.Combine(root, "configured-codex.exe");
        ConfigurePath("codex", executable);
        locator.Locate = (launcher, config) =>
        {
            if (launcher.Id != "codex") { return "fixture-" + launcher.Id; }
            Assert.Equal(executable, config.Path);
            return config.Path;
        };

        await Setup.InstallAsync(agent, false, TextWriter.Null);

        Assert.NotEmpty(codex.Calls);
        Assert.All(codex.Calls, c => Assert.Equal("list", c[2]));
        Assert.True(File.Exists(Owner(agent)));
        Assert.False(File.Exists(Owner("codex")));
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    public async Task A_failed_Codex_legacy_probe_does_not_register_another_agent(string agent)
    {
        Directory.CreateDirectory(Homes.Codex);
        codex.FailListing = true;
        var before = Listing();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync(agent, false, TextWriter.Null));

        Assert.Equal(before, Listing());
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    public async Task Legacy_Codex_marketplaces_also_block_removing_another_agents_hooks(string agent)
    {
        await Setup.InstallAsync(agent, false, TextWriter.Null);
        Directory.CreateDirectory(Homes.Codex);
        codex.LegacyMarketplace = "agent-ha-bridge";
        var before = Listing();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.RemoveAsync(agent, false, TextWriter.Null));

        Assert.Equal(before, Listing());
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    public async Task Legacy_activity_is_rechecked_after_the_Codex_probe_before_registering_another_agent(string agent)
    {
        Directory.CreateDirectory(Homes.Codex);
        codex.OnList = () => active = "fixture legacy process started during probe";
        var before = Listing();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync(agent, false, TextWriter.Null));

        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task New_hooks_spool_to_the_runtime_the_fresh_host_consumes()
    {
        await Setup.InstallAsync("copilot", false, TextWriter.Null);
        var runtime = IntakeState.Load(Profile).State!.RuntimeRoot;
        await using var intake = new HookIntake(new HookIntakeOptions
        {
            RuntimeRoot = runtime, ClaudeHome = Homes.Claude, AgentHaBridgeActive = () => null, UseFileSystemWatcher = false,
        }, new Processes());
        intake.Pass();
        var notices = intake.Subscribe();
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("""{"sessionId":"fresh-session"}"""));
        using var output = new MemoryStream();
        var exit = HookRunner.Run(["copilot", "agent_stop"], input, output, new HookEnvironment
        {
            ExecutableDirectory = Path.GetDirectoryName(Hook)!,
        });
        Assert.Equal(0, exit);
        Assert.Equal("{}\n", Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal(1, intake.Pass());
        Assert.True(notices.TryRead(out var notice));
        Assert.Equal("fresh-session", notice.SessionId);
    }

    [Theory]
    [InlineData(new[] { "hooks", "install", "copilot" }, 4, 1)]
    [InlineData(new[] { "hooks", "remove", "codex" }, 4, 1)]
    [InlineData(new[] { "hooks", "cleanup" }, 4, 1)]
    [InlineData(new[] { "hooks", "cleanup", "--profile", "test" }, 4, 1)]
    [InlineData(new[] { "hooks", "cleanup", "--profile", "--dry-run" }, 2, 0)]
    [InlineData(new[] { "hooks", "cleanup", "--dry-run" }, 2, 0)]
    [InlineData(new[] { "hooks", "install", "copilot", "--profile", "--dry-run" }, 2, 0)]
    [InlineData(new[] { "hooks", "remove", "codex", "--profile", "--dry-run" }, 2, 0)]
    [InlineData(new[] { "hooks", "install", "claude", "--dry-run", "--bogus" }, 2, 0)]
    public async Task Only_valid_parsed_write_commands_reach_the_management_guard(string[] args, int expected, int guardCalls)
    {
        var calls = 0;
        var before = Listing();
        var result = await HookCommands.SetupAsync(args, Path.Combine(root, "profiles"), new SessionSourceOptions
        {
            CopilotHome = Homes.Copilot, ClaudeHome = Homes.Claude, CodexHome = Homes.Codex,
        }, TextWriter.Null, TextWriter.Null, () => { calls++; return true; });
        Assert.Equal(expected, result);
        Assert.Equal(guardCalls, calls);
        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task A_valid_dry_run_never_asks_to_bypass_the_management_guard()
    {
        var calls = 0;
        var before = Listing();
        await HookCommands.SetupAsync(["hooks", "remove", "copilot", "--dry-run"], Path.Combine(root, "profiles"), new SessionSourceOptions
        {
            CopilotHome = Homes.Copilot, ClaudeHome = Homes.Claude, CodexHome = Homes.Codex,
        }, TextWriter.Null, TextWriter.Null, () => { calls++; return true; });
        Assert.Equal(0, calls);
        Assert.Equal(before, Listing());
    }

    // #3644: a leftover agent-ha-bridge folder no longer blocks Set up for good. A full installation
    // goes to Migrate, an unused one is renamed aside (never deleted) and recorded, and anything
    // unclear still refuses.
    string OldRegistration(string name = "old-session.json")
    {
        var path = Path.Combine(Legacy, "runtime", "agent-bridge-codex", name);
        Write(path, "{}");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        return path;
    }
    string[] RetiredFolders() => Directory.GetDirectories(root, "legacy.legacy-*");
    string[] RetiredRecords() => Directory.Exists(Profile) ? Directory.GetFiles(Profile, "legacy-retired-*.json") : [];
    // No real process scan: a developer machine's own processes must not decide these.
    StandaloneHooks Idle => SetupWithProcess(null);
    StandaloneHooks SetupWithProcess(string? holder) => new(Profile, Homes, Source, Legacy, () => active, locator, codex, _ => holder);

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task A_legacy_folder_that_is_a_full_installation_is_never_renamed_and_says_use_Migrate(string agent)
    {
        OldRegistration();
        Write(Path.Combine(Legacy, "installation.json"), "{}");
        var before = Listing();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Idle.InstallAsync(agent, false, TextWriter.Null));
        Assert.Equal($"agent-ha-bridge folder at {Legacy}: full installation (installation.json); use Migrate", error.Message);
        Assert.Equal(before, Listing());
        Assert.Empty(RetiredFolders());
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task An_unused_legacy_folder_is_renamed_aside_recorded_and_setup_completes(string agent)
    {
        var registration = OldRegistration();
        var output = new StringWriter();
        await Idle.InstallAsync(agent, false, output);

        Assert.False(Directory.Exists(Legacy));
        var moved = Assert.Single(RetiredFolders());
        Assert.Equal("{}", File.ReadAllText(Path.Combine(moved, "runtime", "agent-bridge-codex", Path.GetFileName(registration))));
        var record = Read(Assert.Single(RetiredRecords()));
        Assert.Equal(Legacy, (string?)record["from"]);
        Assert.Equal(moved, (string?)record["to"]);
        Assert.Contains($"Rename-Item -LiteralPath '{moved}' -NewName 'legacy'", (string?)record["rollback"]);
        Assert.Contains($"renamed '{Legacy}' to '{moved}'", output.ToString());
        Assert.True((bool?)Read(Owner(agent))["setupCompleted"]);
    }

    [Theory]
    [InlineData("process", "a running process uses it: PID 42 agent-bridge-daemon.ps1")]
    [InlineData("registration", "1 session registration(s) under runtime")]
    [InlineData("codex-config", "config.toml refers to it")]
    [InlineData("claude-settings", "settings.json refers to it")]
    public async Task A_legacy_folder_that_may_still_be_in_use_refuses_and_changes_nothing(string reason, string said)
    {
        OldRegistration();
        string? holder = null;
        switch (reason)
        {
            case "process": holder = "PID 42 agent-bridge-daemon.ps1"; break;
            case "registration": File.SetLastWriteTimeUtc(OldRegistration("today.json"), DateTime.UtcNow); break;
            case "codex-config": Write(Path.Combine(Homes.Codex, "config.toml"), $"command = '{Legacy}\\hook.ps1'"); break;
            case "claude-settings": Write(Path.Combine(Homes.Claude, "settings.json"), $$"""{"note":"{{Legacy.Replace('\\', '/')}}/hook.ps1"}"""); break;
        }
        var before = Listing();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SetupWithProcess(holder).InstallAsync("codex", false, TextWriter.Null));
        Assert.StartsWith($"agent-ha-bridge folder at {Legacy}: may still be in use (", error.Message);
        Assert.Contains(said, error.Message);
        Assert.Equal(before, Listing());
        Assert.Empty(RetiredFolders());
    }

    [Fact]
    public async Task Only_a_real_Set_up_press_renames_an_unused_legacy_folder()
    {
        OldRegistration();
        var before = Listing();
        var dry = new StringWriter();
        await Idle.InstallAsync("codex", true, dry);
        Assert.Contains($"Would rename {Legacy}", dry.ToString());
        Idle.CheckInstall("codex");
        var removal = await Assert.ThrowsAsync<InvalidOperationException>(() => Idle.RemoveAsync("codex", false, TextWriter.Null));
        Assert.Contains("not while removing", removal.Message);
        Assert.Equal(before, Listing());
        Assert.True(Directory.Exists(Legacy));
        Assert.Empty(RetiredRecords());
    }

    [Fact]
    public async Task Restoring_a_retired_legacy_folder_renames_it_back_and_drops_the_record()
    {
        var registration = OldRegistration();
        await Idle.InstallAsync("codex", false, TextWriter.Null);
        var output = new StringWriter();
        Idle.RestoreLegacy(output);

        Assert.Equal("{}", File.ReadAllText(registration));
        Assert.Empty(RetiredFolders());
        Assert.Empty(RetiredRecords());
        Assert.Contains($"Restored {Legacy}", output.ToString());
    }

    [Fact]
    public async Task Restoring_refuses_when_nothing_was_retired_or_the_original_name_is_back()
    {
        Assert.Contains("nothing", Assert.Throws<InvalidOperationException>(() => Idle.RestoreLegacy(TextWriter.Null)).Message);
        OldRegistration();
        await Idle.InstallAsync("codex", false, TextWriter.Null);
        Directory.CreateDirectory(Legacy);
        var before = Listing();
        Assert.Contains("already exists", Assert.Throws<InvalidOperationException>(() => Idle.RestoreLegacy(TextWriter.Null)).Message);
        Assert.Equal(before, Listing());
        Assert.Single(RetiredFolders());
        Assert.Single(RetiredRecords());
    }

    sealed class Locator : IAgentLocator
    {
        public Func<Launcher, AgentConfig, string?> Locate = (launcher, _) => "fixture-" + launcher.Id;
        public string? Find(Launcher launcher, AgentConfig config) => Locate(launcher, config);
    }

    sealed class Processes : IProcessInspector
    {
        public IReadOnlyList<AgentProcess> GetAgentProcesses(AgentKind agent) => [];
    }

    // What migrate leaves: the legacy root kept for rollback, intake.json on the legacy runtime,
    // and the hook and pointer migrate installed (not this profile's own hooks folder).
    string MigratedHook => Path.Combine(root, "bin", "legacy", "agent-bridge-host-hook.exe");
    string MigratedPointer => Path.Combine(Path.GetDirectoryName(MigratedHook)!, HookRunner.PointerFile);
    void Migrate(string? hook = null)
    {
        hook ??= MigratedHook;
        Directory.CreateDirectory(Legacy);
        new IntakeState(Path.Combine(Legacy, "runtime"), Legacy, "legacy", DateTimeOffset.UtcNow) { Homes = Homes }.Save(Profile);
        Write(hook, "migrated hook");
        Write(MigratedPointer, "migrated pointer");
        new MigrationRecord { InstallationId = "legacy", BridgeHome = Legacy, State = "migrated", Hook = new(hook, MigratedPointer, true, true) }.Save(Profile);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Settings_Codex_setup_on_a_migrated_runtime_does_not_require_restart(bool repair)
    {
        Migrate();
        if (repair) { await Setup.InstallAsync("codex", false, TextWriter.Null); }
        var setup = Setup;
        // Readiness checks must not replace the install's committed mode.
        codex.OnList = () => Assert.Throws<InvalidOperationException>(() => setup.CheckInstall("claude"));
        var service = new AgentSetupService(setup, () => null);
        var notifications = new List<bool>();
        service.Changed += () => notifications.Add(service.RestartRequired);

        var result = await service.ApplyAsync(new AgentSetupRequest("codex", "install"));

        Assert.True(result.Completed);
        Assert.Contains("host keeps running", result.Detail);
        Assert.False(result.RestartRequired);
        Assert.False(service.RestartRequired);
        Assert.Equal(new[] { false }, notifications);
        Assert.True((bool?)Read(Owner("codex"))["setupCompleted"]);
    }

    [Fact]
    public async Task Settings_migrated_Codex_removal_requires_restart_and_a_later_add_keeps_it_pending()
    {
        Migrate();
        await Setup.InstallAsync("codex", false, TextWriter.Null);
        var service = new AgentSetupService(Setup, () => null);

        var removed = await service.ApplyAsync(new AgentSetupRequest("codex", "remove"));

        Assert.True(removed.Completed);
        Assert.True(removed.RestartRequired);
        Assert.False(File.Exists(Owner("codex")));
        var installed = await service.ApplyAsync(new AgentSetupRequest("codex", "install"));
        Assert.True(installed.Completed);
        Assert.True(installed.RestartRequired);
        Assert.True(service.RestartRequired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Settings_migrated_Codex_partial_failure_keeps_restart_pending_even_after_repair(bool throws)
    {
        Migrate();
        var service = new AgentSetupService(Setup, () => null);
        var notifications = new List<bool>();
        service.Changed += () => notifications.Add(service.RestartRequired);
        codex.FailPlugin = !throws;
        DurableFile.BeforeCommit.Value = target =>
        {
            if (throws && target == Owner("codex") && File.Exists(target))
            {
                throw new OperationCanceledException("fixture interruption after registration");
            }
        };
        try
        {
            if (throws)
            {
                await Assert.ThrowsAsync<OperationCanceledException>(() => service.ApplyAsync(new AgentSetupRequest("codex", "install")));
            }
            else
            {
                var failed = await service.ApplyAsync(new AgentSetupRequest("codex", "install"));
                Assert.False(failed.Completed);
                Assert.True(failed.RestartRequired);
                Assert.Contains("incomplete", failed.Detail);
            }
        }
        finally { DurableFile.BeforeCommit.Value = null; }

        Assert.True(service.RestartRequired);
        Assert.Equal(new[] { true }, notifications);
        Assert.True(File.Exists(Owner("codex")));
        Assert.Null(Read(Owner("codex"))["setupCompleted"]);
        codex.FailPlugin = false;
        var repaired = await service.ApplyAsync(new AgentSetupRequest("codex", "install"));
        Assert.True(repaired.Completed);
        Assert.True(repaired.RestartRequired);
        Assert.True(service.RestartRequired);
        Assert.Equal(new[] { true, true }, notifications);
    }

    [Fact]
    public async Task Settings_fresh_Codex_setup_still_requires_restart()
    {
        var service = new AgentSetupService(Setup, () => null);

        var result = await service.ApplyAsync(new AgentSetupRequest("codex", "install"));

        Assert.True(result.Completed);
        Assert.True(result.RestartRequired);
        Assert.True(service.RestartRequired);
    }

    [Fact]
    public async Task Codex_is_added_to_a_migrated_profile_on_its_migrated_runtime_and_is_idempotent()
    {
        Migrate();
        var intake = File.ReadAllBytes(Path.Combine(Profile, IntakeState.FileName));
        var record = File.ReadAllBytes(MigrationRecord.PathIn(Profile));
        var pointer = File.ReadAllBytes(MigratedPointer);
        var legacy = Listing().Where(l => l.StartsWith(Legacy, StringComparison.Ordinal)).ToArray();

        await Setup.InstallAsync("codex", false, TextWriter.Null);
        var once = Listing();
        await Setup.InstallAsync("codex", false, TextWriter.Null);

        Assert.Equal(once, Listing());
        Assert.Equal(intake, File.ReadAllBytes(Path.Combine(Profile, IntakeState.FileName)));
        Assert.Equal(record, File.ReadAllBytes(MigrationRecord.PathIn(Profile)));
        Assert.Equal(pointer, File.ReadAllBytes(MigratedPointer));
        Assert.Equal(legacy, Listing().Where(l => l.StartsWith(Legacy, StringComparison.Ordinal)).ToArray());
        Assert.Equal("native hook fixture", File.ReadAllText(MigratedHook));
        Assert.False(Directory.Exists(Path.Combine(Profile, "runtime")));
        Assert.False(File.Exists(Hook));
        Assert.Contains("agent-bridge-host-hook.exe", File.ReadAllText(Registration("codex")));
        Assert.True(File.Exists(Owner("codex")));
    }

    [Fact]
    public async Task Removing_Codex_from_a_migrated_profile_reverses_only_that_registration()
    {
        Migrate();
        var intake = File.ReadAllBytes(Path.Combine(Profile, IntakeState.FileName));
        var record = File.ReadAllBytes(MigrationRecord.PathIn(Profile));
        await Setup.InstallAsync("codex", false, TextWriter.Null);

        await Setup.RemoveAsync("codex", false, TextWriter.Null);

        Assert.False(File.Exists(Owner("codex")));
        Assert.Equal(intake, File.ReadAllBytes(Path.Combine(Profile, IntakeState.FileName)));
        Assert.Equal(record, File.ReadAllBytes(MigrationRecord.PathIn(Profile)));
        Assert.True(File.Exists(MigratedHook));
        Assert.True(File.Exists(MigratedPointer));
    }

    [Fact]
    public async Task A_read_only_check_for_another_agent_mid_run_does_not_change_a_Codex_add()
    {
        Migrate();
        var setup = Setup;
        codex.OnList = () => Assert.Throws<InvalidOperationException>(() => setup.CheckInstall("claude"));

        await setup.InstallAsync("codex", false, TextWriter.Null);

        Assert.False(File.Exists(Hook));
        Assert.False(Directory.Exists(Path.Combine(Profile, "runtime")));
        Assert.False(IntakeState.Load(Profile).State!.Standalone);
        Assert.Equal("native hook fixture", File.ReadAllText(MigratedHook));
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("claude")]
    public async Task A_migrated_profile_still_refuses_to_add_the_other_agents_here(string agent)
    {
        Migrate();
        var before = Listing();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync(agent, false, TextWriter.Null));
        Assert.Equal(before, Listing());
    }

    [Theory]
    [InlineData("marketplace")]
    [InlineData("foreign-owner")]
    [InlineData("unreadable-list")]
    [InlineData("space")]
    [InlineData("active")]
    public async Task A_migrated_profile_keeps_the_codex_refusals_without_mutation(string reason)
    {
        Migrate(reason == "space" ? Path.Combine(root, "with space", "hook.exe") : null);
        switch (reason)
        {
            case "marketplace": Directory.CreateDirectory(Homes.Codex); codex.LegacyMarketplace = "agent-ha-bridge"; break;
            case "foreign-owner": Write(Owner("codex"), new JsonObject { ["version"] = 1, ["profile"] = Path.Combine(root, "other") }.ToJsonString()); break;
            case "unreadable-list": Directory.CreateDirectory(Homes.Codex); codex.FailListing = true; break;
            case "active": active = "probe could not check"; break;
        }
        var before = Listing();
        await Assert.ThrowsAnyAsync<Exception>(() => Setup.InstallAsync("codex", false, TextWriter.Null));
        Assert.Equal(before, Listing());
    }

    [Fact]
    public async Task An_unmigrated_profile_with_a_legacy_root_still_refuses_Codex()
    {
        // A full installation (installation.json) still refuses; an empty or unused root is retired (#3644).
        Write(Path.Combine(Legacy, "installation.json"), "{}");
        var before = Listing();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Setup.InstallAsync("codex", false, TextWriter.Null));
        Assert.Equal(before, Listing());
    }

    sealed class CodexRunner : ICommandRunner
    {
        public string Root = "";
        public string? McpConfig;
        public JsonObject? Mcp;
        public bool FailMcpAdd;
        public void LegacyMcp(string host) => Mcp = new JsonObject { ["name"] = "agent-bridge", ["enabled"] = true,
            ["transport"] = new JsonObject { ["type"] = "stdio", ["command"] = host, ["args"] = new JsonArray("mcp"),
                ["env"] = null, ["env_vars"] = new JsonArray(), ["cwd"] = null } };
        public string McpTable() => $"[mcp_servers.{Mcp!["name"]}]\ncommand = {Mcp["transport"]!["command"]!.ToJsonString()}\nargs = {Mcp["transport"]!["args"]!.ToJsonString()}\n"
            + (Mcp["transport"]!["env"] is JsonObject env ? "env = { " + string.Join(", ", env.Select(p => $"{p.Key} = {p.Value!.ToJsonString()}")) + " }\n" : "");
        public bool Present;
        public bool FailPlugin;
        public bool FailMarketplace;
        public bool FailListing;
        public Action? OnList;
        public Action? OnPluginRemove;
        public Func<Task>? WaitOnList;
        public string? LegacyMarketplace;
        public readonly List<string[]> Calls = [];
        public async Task<CommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add(arguments.ToArray());
            if (arguments[0] == "mcp")
            {
                if (arguments[1] == "list")
                {
                    var entry = Mcp?.DeepClone().AsObject();
                    entry?.Remove("enabled_tools");
                    entry?.Remove("disabled_tools");
                    return new(true, false, 0, (entry == null ? new JsonArray() : new JsonArray(entry)).ToJsonString());
                }
                if (arguments[1] == "remove")
                {
                    File.WriteAllText(McpConfig!, File.ReadAllText(McpConfig!).Replace(McpTable(), "", StringComparison.Ordinal));
                    Mcp = null;
                    return new(true, false, 0, "");
                }
                if (FailMcpAdd) { return new(true, false, 1, "private fixture output"); }
                var env = new JsonObject();
                for (var i = 3; i < arguments.Count && arguments[i] == "--env"; i += 2)
                {
                    var pair = arguments[i + 1].Split('=', 2);
                    env[pair[0]] = pair[1];
                }
                if (File.Exists(McpConfig)) { Assert.Single(Directory.GetFiles(Path.GetDirectoryName(McpConfig!)!, "*.bak")); }
                Mcp = new JsonObject { ["name"] = "slipgates", ["enabled"] = true, ["transport"] = new JsonObject {
                    ["type"] = "stdio", ["command"] = arguments[^2], ["args"] = new JsonArray("mcp"),
                    ["env"] = env, ["env_vars"] = new JsonArray(), ["cwd"] = null } };
                File.AppendAllText(McpConfig!, McpTable());
                return new(true, false, 0, "");
            }
            if (arguments.SequenceEqual(new[] { "plugin", "marketplace", "list", "--json" }))
            {
                OnList?.Invoke();
                if (WaitOnList is { } wait) { await wait().WaitAsync(cancellationToken); }
                if (FailListing) { return new CommandResult(true, false, 1, "private-cli-output"); }
                var path = OperatingSystem.IsWindows() ? @"\\?\" + Root : Root;
                var entry = new JsonObject { ["name"] = "agent-bridge", ["root"] = path };
                var marketplaces = Present ? new JsonArray(entry) : new JsonArray();
                if (LegacyMarketplace is { } legacy) { marketplaces.Add(new JsonObject { ["name"] = legacy, ["root"] = Path.Combine(Root, "missing-legacy") }); }
                return new CommandResult(true, false, 0,
                    new JsonObject { ["marketplaces"] = marketplaces }.ToJsonString());
            }
            if (arguments[1] == "remove")
            {
                OnPluginRemove?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (arguments[1] == "marketplace")
            {
                if (FailMarketplace) { return new CommandResult(true, false, 1, "private-cli-output"); }
                Present = arguments[2] == "add";
            }
            return new CommandResult(true, false, FailPlugin && arguments[1] == "add" ? 1 : 0, "");
        }
    }
}
