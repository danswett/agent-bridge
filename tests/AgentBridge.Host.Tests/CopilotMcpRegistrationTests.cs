using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Core.Intake;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Migration;
using AgentBridge.Local;
using Xunit;

public sealed class CopilotMcpRegistrationTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-mcp-" + Guid.NewGuid().ToString("N"));
    string Profile => Path.Combine(root, "profiles", "default");
    string Config => Path.Combine(root, "copilot", "mcp-config.json");
    string Source => Path.Combine(root, "agent-bridge-host-hook.exe");
    StandaloneHooks Setup => new(Profile, new(Path.GetDirectoryName(Config)!, Path.Combine(root, "claude"), Path.Combine(root, "codex")),
        Source, Path.Combine(root, "legacy"), () => null, new Locator(), new Runner());
    Task Install() => Setup.InstallAsync("copilot", false, TextWriter.Null);
    Task Remove() => Setup.RemoveAsync("copilot", false, TextWriter.Null);
    JsonObject Read() => JsonNode.Parse(File.ReadAllText(Config),
        documentOptions: new() { AllowTrailingCommas = true, CommentHandling = System.Text.Json.JsonCommentHandling.Skip })!.AsObject();
    void Write(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Config)!);
        File.WriteAllText(Config, text);
    }
    public CopilotMcpRegistrationTests()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Source, "fixture hook");
    }
    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory]
    [InlineData("{ \"unknown\" : [1, 2], \"mcpServers\" : { \"personal\" : {\"command\":\"private\",\"env\":{\"secret\":\"fixture-only\"}} } }\r\n")]
    [InlineData("{/*keep*/\"unknown\":1,}\n")]
    [InlineData("{\"mcpServers\":{ /*keep*/ },\"unknown\":1}")]
    [InlineData("{\"mcpServers\":{\"personal\":{\"command\":\"private\"}, },\"unknown\":1}")]
    [InlineData(" \r\n{}\r\n")]
    [InlineData("/*leading*/ \r\n{}\r\n")]
    [InlineData("\uFEFF /*leading*/ \r\n{}\r\n")]
    public async Task Settings_adds_one_native_server_repeatably_and_restores_original_bytes(string original)
    {
        Write(original);
        var bytes = File.ReadAllBytes(Config);
        var service = new AgentSetupService(Setup, () => null);
        var result = await service.ApplyAsync(new("agency", "install", RegisterMcp: true));
        Assert.True(result.Completed, result.Detail);
        Assert.Contains("Registered slipgates", result.Detail);
        Assert.Equal(new AgentMcpRegistrationNotice(Config, Config + ".slipgates-" + MigrationRecord.Hash(bytes) + ".bak", false), result.McpRegistration);
        var servers = Read()["mcpServers"]!.AsObject();
        var entry = servers["slipgates"]!.AsObject();
        Assert.Equal(Path.Combine(root, "agent-bridge-host.exe"), (string?)entry["command"]);
        Assert.Equal(new[] { "mcp" }, entry["args"]!.AsArray().Select(n => (string)n!).ToArray());
        Assert.Equal(Path.GetDirectoryName(Profile), (string?)entry["env"]!["AGENT_BRIDGE_ROOT"]);
        Assert.Equal("default", (string?)entry["env"]!["AGENT_BRIDGE_PROFILE"]);
        Assert.Null(entry["env"]!["AGENT_BRIDGE_TOKEN"]);
        var registered = File.ReadAllBytes(Config);
        await Install();
        Assert.Equal(registered, File.ReadAllBytes(Config));
        result = await service.ApplyAsync(new("copilot", "remove"));
        Assert.True(result.Completed, result.Detail);
        Assert.Equal(bytes, File.ReadAllBytes(Config));
    }

    [Fact]
    public async Task Remote_hook_repair_never_registers_or_migrates_user_wide_mcp()
    {
        await Install();
        Write(File.ReadAllText(Config).Replace("\"slipgates\":", "\"agent-bridge\":", StringComparison.Ordinal));
        var before = File.ReadAllBytes(Config);
        var owner = Path.Combine(Path.GetDirectoryName(Config)!, "agent-bridge-mcp.json");
        var ownerBefore = File.ReadAllBytes(owner);
        IntakeState.AgentHomes homes = new(Path.GetDirectoryName(Config)!, Path.Combine(root, "claude"), Path.Combine(root, "codex"));
        var repair = new AgentSetupHookRepair(new AgentSetupService(Setup, () => null), homes, Profile);
        Assert.Null(repair.NotOwned("copilot"));

        var result = await repair.RepairAsync("copilot");

        Assert.True(result.Completed, result.Detail);
        Assert.Equal(before, File.ReadAllBytes(Config));
        Assert.Equal(ownerBefore, File.ReadAllBytes(owner));
        Assert.Null(result.McpRegistration);
        File.Delete(Config);
        File.Delete(owner);
        result = await repair.RepairAsync("copilot");
        Assert.True(result.Completed, result.Detail);
        Assert.False(File.Exists(Config));
        Assert.False(File.Exists(owner));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Config)!, "*.bak"));
    }

    [Fact]
    public async Task A_failed_repair_does_not_repeat_a_previous_registration_notice()
    {
        var service = new AgentSetupService(Setup, () => null);
        Assert.NotNull((await service.ApplyAsync(new("copilot", "install", RegisterMcp: true))).McpRegistration);
        Write("invalid config");
        var result = await service.ApplyAsync(new("copilot", "install", RegisterMcp: true));
        Assert.False(result.Completed);
        Assert.Null(result.McpRegistration);
    }

    [Fact]
    public async Task A_new_config_is_removed_only_when_no_other_content_was_added()
    {
        var result = await new AgentSetupService(Setup, () => null).ApplyAsync(new("copilot", "install", RegisterMcp: true));
        Assert.True(result.Completed, result.Detail);
        Assert.Equal(new AgentMcpRegistrationNotice(Config, null, false), result.McpRegistration);
        Assert.Single(Read()["mcpServers"]!.AsObject());
        await Remove();
        Assert.False(File.Exists(Config));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Legacy_registration_migrates_once_with_a_byte_exact_backup_and_notice(bool owned, bool escaped)
    {
        await Install();
        Write(File.ReadAllText(Config).Replace("\"slipgates\":", "\"agent-bridge\":/*legacy-note*/", StringComparison.Ordinal));
        if (escaped) Write(File.ReadAllText(Config).Replace("agent-bridge\":", "agent\\u002dbridge\":", StringComparison.Ordinal));
        var owner = Path.Combine(Path.GetDirectoryName(Config)!, "agent-bridge-mcp.json");
        if (!owned) File.Delete(owner);
        var original = File.ReadAllBytes(Config);
        var service = new AgentSetupService(Setup, () => null);
        var result = await service.ApplyAsync(new("copilot", "install", RegisterMcp: true));
        Assert.True(result.Completed, result.Detail);
        Assert.Null(Read()["mcpServers"]!["agent-bridge"]);
        Assert.NotNull(Read()["mcpServers"]!["slipgates"]);
        Assert.Contains("Migrated", result.Detail);
        Assert.Contains("backup", result.Detail);
        Assert.Equal(new AgentMcpRegistrationNotice(Config, Config + ".slipgates-" + MigrationRecord.Hash(original) + ".bak", true), result.McpRegistration);
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Config)!, "*.bak"))));
        Assert.Contains("/*legacy-note*/", File.ReadAllText(Config));
        var registered = File.ReadAllBytes(Config);
        var ownership = File.ReadAllBytes(owner);
        result = await service.ApplyAsync(new("copilot", "install", RegisterMcp: true));
        Assert.True(result.Completed, result.Detail);
        Assert.DoesNotContain("Migrated", result.Detail);
        Assert.Null(result.McpRegistration);
        Assert.Equal(registered, File.ReadAllBytes(Config));
        Assert.Equal(ownership, File.ReadAllBytes(owner));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Config)!, "*.bak"));
        await Remove();
        Assert.Null(Read()["mcpServers"]!["slipgates"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupted_migration_keeps_the_original_and_can_retry_without_another_backup(bool backupFails)
    {
        await Install();
        Write(File.ReadAllText(Config).Replace("\"slipgates\":", "\"agent-bridge\":", StringComparison.Ordinal));
        var original = File.ReadAllBytes(Config);
        try
        {
            DurableFile.BeforeCommit.Value = path =>
            {
                if (backupFails ? path.EndsWith(".bak", StringComparison.Ordinal) : path == Config)
                    throw new IOException("fixture interrupted migration");
            };
            await Assert.ThrowsAsync<IOException>(Install);
            Assert.Equal(original, File.ReadAllBytes(Config));
        }
        finally { DurableFile.BeforeCommit.Value = null; }
        await Install();
        Assert.Null(Read()["mcpServers"]!["agent-bridge"]);
        Assert.NotNull(Read()["mcpServers"]!["slipgates"]);
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Config)!, "*.bak"))));
    }

    [Fact]
    public async Task Migration_refuses_a_name_collision_without_changing_either_entry()
    {
        await Install();
        var text = File.ReadAllText(Config);
        Write(text.Replace("\"mcpServers\":{", "\"mcpServers\":{\"agent-bridge\":{\"command\":\"foreign\"},", StringComparison.Ordinal));
        var original = File.ReadAllBytes(Config);
        var result = await new AgentSetupService(Setup, () => null).ApplyAsync(new("copilot", "install", RegisterMcp: true));
        Assert.False(result.Completed);
        Assert.Equal(original, File.ReadAllBytes(Config));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Config)!, "*.bak"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Backup_is_private_before_commit_and_rejects_an_existing_public_copy(bool existing)
    {
        Write("{\"mcpServers\":{\"personal\":{\"env\":{\"secret\":\"fixture-only\"}}}}");
        var directory = new DirectoryInfo(Path.GetDirectoryName(Config)!);
        if (OperatingSystem.IsWindows())
        {
            var acl = directory.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.ReadAndExecute, InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit,
                PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(acl);
            AgentAuditLog.NarrowFileWindows(Config);
        }
        else { File.SetUnixFileMode(Config, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        var original = File.ReadAllBytes(Config);
        var backup = Config + ".slipgates-" + MigrationRecord.Hash(original) + ".bak";
        if (existing)
        {
            File.WriteAllBytes(backup, original);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(backup, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
            Assert.False(DeviceMacFile.IsPrivate(backup));
            Assert.Throws<InvalidOperationException>(() => CopilotMcpRegistration.Plan(directory.FullName, Profile, Source, true).Apply());
            Assert.Equal(original, File.ReadAllBytes(Config));
            Assert.False(File.Exists(Path.Combine(directory.FullName, "agent-bridge-mcp.json")));
            return;
        }
        try
        {
            DurableFile.BeforeCommit.Value = path =>
            {
                if (path == backup || path == Config) Assert.True(DeviceMacFile.IsPrivate(Assert.Single(directory.GetFiles(".*.tmp")).FullName));
            };
            CopilotMcpRegistration.Plan(directory.FullName, Profile, Source, true).Apply();
        }
        finally { DurableFile.BeforeCommit.Value = null; }
        Assert.True(DeviceMacFile.IsPrivate(backup));
        Assert.True(DeviceMacFile.IsPrivate(Config));
        Assert.Equal(original, File.ReadAllBytes(backup));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Failed_creation_does_not_claim_a_concurrently_created_file_or_map(bool map, bool retry)
    {
        if (map) Write("{}");
        var plan = CopilotMcpRegistration.Plan(Path.GetDirectoryName(Config)!, Profile, Source, true);
        var personal = map ? "{\"mcpServers\":{}}" : "{}";
        try
        {
            DurableFile.BeforeCommit.Value = path => { if (path == Config) Write(personal); };
            Assert.Throws<DurableFile.ChangedMeanwhileException>(plan.Apply);
        }
        finally { DurableFile.BeforeCommit.Value = null; }
        if (retry) CopilotMcpRegistration.Plan(Path.GetDirectoryName(Config)!, Profile, Source, true).Apply();
        CopilotMcpRegistration.Plan(Path.GetDirectoryName(Config)!, Profile, Source, false).Apply();
        Assert.Equal(personal, File.ReadAllText(Config));
    }

    [Theory]
    [InlineData("slipgates")]
    [InlineData("agent-bridge")]
    public async Task Previously_documented_manual_native_registration_is_adopted_with_backup(string name)
    {
        Write(new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                [name] = new JsonObject
                {
                    ["type"] = "local", ["command"] = Path.Combine(root, "agent-bridge-host.exe"),
                    ["args"] = new JsonArray("mcp"), ["tools"] = new JsonArray("*")
                }
            }
        }.ToJsonString());
        var original = File.ReadAllBytes(Config);
        var result = await new AgentSetupService(Setup, () => null).ApplyAsync(new("copilot", "install", RegisterMcp: true));
        Assert.True(result.Completed, result.Detail);
        Assert.NotNull(Read()["mcpServers"]!["slipgates"]!["env"]!["AGENT_BRIDGE_PROFILE"]);
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Config)!, "*.bak"))));
        await Remove();
        Assert.Empty(Read()["mcpServers"]!.AsObject());
    }

    [Fact]
    public async Task Dry_run_discloses_mcp_registration_and_backup_without_writing()
    {
        Write("{}");
        using var output = new StringWriter();
        await Setup.InstallAsync("copilot", true, output);
        Assert.Contains("Would register slipgates", output.ToString());
        Assert.Contains("backup", output.ToString());
        Assert.Equal("{}", File.ReadAllText(Config));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Config)!, "*.bak"));
    }

    [Fact]
    public async Task Command_path_upgrade_preserves_comments_inside_the_owned_entry()
    {
        await Install();
        Write(File.ReadAllText(Config).Replace("{\"type\"", "{/*upgrade-note*/\"type\"", StringComparison.Ordinal)
            .Replace("[\"mcp\"", "[//argument-note\r\n\"mcp\"", StringComparison.Ordinal));
        var original = File.ReadAllBytes(Config);
        var newer = Path.Combine(root, "new", "agent-bridge-host.exe");
        CopilotMcpRegistration.Plan(Path.GetDirectoryName(Config)!, Profile, newer, true).Apply();
        Assert.Contains("/*upgrade-note*/", File.ReadAllText(Config));
        Assert.Contains("//argument-note\r\n", File.ReadAllText(Config));
        Assert.Equal(newer, (string?)Read()["mcpServers"]!["slipgates"]!["command"]);
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Config)!, "*.bak"))));
    }

    [Fact]
    public async Task Uninstall_preserves_later_personal_servers_and_unknown_values_byte_for_byte()
    {
        Write("{\"mcpServers\":{},\"unknown\" : [ 1 ]}\r\n");
        await Install();
        var text = File.ReadAllText(Config);
        const string personal = "\"personal\" : { \"command\" : \"private\", \"unknown\":1e+02 }";
        text = text.Replace("\"mcpServers\":{", "\"mcpServers\":{" + personal + ",", StringComparison.Ordinal);
        Write(text.Replace("[ 1 ]", "[ 1, 2 ]", StringComparison.Ordinal));
        await Remove();
        Assert.Equal("{\"mcpServers\":{" + personal + "},\"unknown\" : [ 1, 2 ]}\r\n", File.ReadAllText(Config));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{broken")]
    [InlineData("[]")]
    [InlineData("{\"mcpServers\":null}")]
    [InlineData("{\"mcpServers\":{},\"mcpServers\":{}}")]
    [InlineData("{\"mcpServers\":{\"personal\":{\"command\":\"one\",\"command\":\"two\"}}}")]
    [InlineData("{\"mcpServers\":{\"agent-bridge\":{\"command\":\"foreign\"}}}")]
    [InlineData("{\"mcpServers\":{\"slipgates\":{\"command\":\"foreign\"}}}")]
    public async Task Invalid_or_foreign_config_fails_before_any_registration_is_written(string original)
    {
        Write(original);
        var bytes = File.ReadAllBytes(Config);
        var result = await new AgentSetupService(Setup, () => null).ApplyAsync(new("copilot", "install", RegisterMcp: true));
        Assert.False(result.Completed);
        Assert.Equal(bytes, File.ReadAllBytes(Config));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(Config)!, "agent-bridge-owner.json")));
        Assert.DoesNotContain(original.Length == 0 ? "unrelated-secret" : original, result.Detail);
    }

    [Fact]
    public async Task Edited_registration_is_left_alone_and_cleanup_reports_failure()
    {
        await Install();
        Write(File.ReadAllText(Config).Replace("\"mcp\"", "\"edited\"", StringComparison.Ordinal));
        var bytes = File.ReadAllBytes(Config);
        var result = await new AgentSetupService(Setup, () => null).ApplyAsync(new("copilot", "remove"));
        Assert.False(result.Completed);
        Assert.Equal(bytes, File.ReadAllBytes(Config));
    }

    [Theory]
    [InlineData("{malformed unowned config")]
    [InlineData("{\"mcpServers\":{\"agent-bridge\":{\"command\":\"foreign\"}}}")]
    public async Task Legacy_hook_removal_does_not_inspect_or_change_unowned_mcp_config(string original)
    {
        await Install();
        File.Delete(Path.Combine(Path.GetDirectoryName(Config)!, "agent-bridge-mcp.json"));
        Write(original);
        await Remove();
        Assert.Equal(original, File.ReadAllText(Config));
    }

    [Fact]
    public async Task Later_comments_are_not_deleted_with_a_setup_created_map()
    {
        await Install();
        Write(File.ReadAllText(Config).Replace("{\"slipgates\"", "{/*later*/\"slipgates\"", StringComparison.Ordinal));
        await Remove();
        Assert.Equal("{\"mcpServers\":{/*later*/}}", File.ReadAllText(Config));
    }

    [Theory]
    [InlineData(true, "/*later*/", "mcpServers")]
    [InlineData(false, "/*later*/", "mcpServers")]
    [InlineData(true, "//later\r\n", "mcpServers")]
    [InlineData(false, "//later\r\n", "mcpServers")]
    [InlineData(true, "/*later*/", "slipgates")]
    [InlineData(false, "/*later*/", "slipgates")]
    [InlineData(true, "//later\r\n", "slipgates")]
    [InlineData(false, "//later\r\n", "slipgates")]
    public async Task Later_comments_between_property_names_and_values_are_preserved(bool createdFile, string comment, string key)
    {
        if (!createdFile) Write("{}");
        await Install();
        Write(File.ReadAllText(Config).Replace("\"" + key + "\":", "\"" + key + "\":" + comment, StringComparison.Ordinal));
        await Remove();
        Assert.Equal(key == "mcpServers" ? "{\"mcpServers\":" + comment + "{}}" : "{\"mcpServers\":{" + comment + "}}", File.ReadAllText(Config));
    }

    [Theory]
    [InlineData("\"slipgates\":{", "/*removal-note*/")]
    [InlineData("\"slipgates\":{", "//removal-note\r\n")]
    [InlineData("[\"mcp\"", "/*nested*/")]
    public async Task Removal_keeps_comments_added_inside_the_owned_entry(string anchor, string comment)
    {
        await Install();
        var text = File.ReadAllText(Config);
        var at = text.IndexOf(anchor, StringComparison.Ordinal) + (anchor[0] == '[' ? 1 : anchor.Length);
        Write(text.Insert(at, comment));
        await Remove();
        Assert.Equal("{\"mcpServers\":{" + comment + "}}", File.ReadAllText(Config));
    }

    [Fact]
    public async Task Repair_of_a_correct_registration_keeps_its_comments_and_formatting()
    {
        await Install();
        Write(File.ReadAllText(Config).Replace("{\"type\"", "{ /*repair-note*/\r\n  \"type\"", StringComparison.Ordinal));
        var edited = File.ReadAllBytes(Config);
        await Install();
        Assert.Equal(edited, File.ReadAllBytes(Config));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_op_cleanup_refuses_a_concurrent_restore_and_retains_ownership(bool existingFile)
    {
        if (existingFile) Write("{\"unknown\":1}");
        await Install();
        var registered = File.ReadAllBytes(Config);
        if (existingFile) Write("{\"unknown\":1}"); else File.Delete(Config);
        var plan = CopilotMcpRegistration.Plan(Path.GetDirectoryName(Config)!, Profile, Source, false);
        File.WriteAllBytes(Config, registered);
        Assert.Throws<DurableFile.ChangedMeanwhileException>(plan.Apply);
        Assert.Equal(registered, File.ReadAllBytes(Config));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(Config)!, "agent-bridge-mcp.json")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unresolved_config_links_are_refused_and_later_resolved_links_are_preserved(bool dangling)
    {
        var target = Path.Combine(root, "dotfiles.json");
        if (dangling) Directory.CreateDirectory(Path.GetDirectoryName(Config)!);
        else { await Install(); File.Move(Config, target); }
        File.CreateSymbolicLink(Config, target);
        if (dangling)
        {
            var result = await new AgentSetupService(Setup, () => null).ApplyAsync(new("copilot", "install", RegisterMcp: true));
            Assert.False(result.Completed);
            Assert.False(File.Exists(target));
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(Config)!, "agent-bridge-owner.json")));
        }
        else
        {
            await Remove();
            Assert.Equal("{}", File.ReadAllText(target));
        }
        Assert.Equal(target, new FileInfo(Config).LinkTarget);
    }

    [Fact]
    public async Task An_interrupted_upgrade_can_be_repaired_without_claiming_an_edited_entry()
    {
        await Install();
        var newer = Path.Combine(root, "new", "agent-bridge-host.exe");
        try
        {
            DurableFile.BeforeCommit.Value = path => { if (path == Config) throw new IOException("fixture interrupted update"); };
            Assert.Throws<IOException>(() => CopilotMcpRegistration.Plan(Path.GetDirectoryName(Config)!, Profile, newer, true).Apply());
        }
        finally { DurableFile.BeforeCommit.Value = null; }
        CopilotMcpRegistration.Plan(Path.GetDirectoryName(Config)!, Profile, newer, true).Apply();
        Assert.Equal(newer, (string?)Read()["mcpServers"]!["slipgates"]!["command"]);
        await Remove();
        Assert.False(File.Exists(Config));
    }

    [Fact]
    public async Task Utf8_bom_and_a_concurrent_save_are_preserved()
    {
        Write("{}");
        File.WriteAllBytes(Config, [0xef, 0xbb, 0xbf, .. File.ReadAllBytes(Config)]);
        var original = File.ReadAllBytes(Config);
        await Install();
        await Remove();
        Assert.Equal(original, File.ReadAllBytes(Config));
        try
        {
            DurableFile.BeforeCommit.Value = path => { if (path == Config) { Write("{\"later\":true}"); } };
            await Assert.ThrowsAsync<DurableFile.ChangedMeanwhileException>(Install);
            Assert.Equal("{\"later\":true}", File.ReadAllText(Config));
        }
        finally { DurableFile.BeforeCommit.Value = null; }
    }

    sealed class Locator : IAgentLocator
    {
        public string? Find(Launcher launcher, AgentConfig config) => "fixture-" + launcher.Id;
    }
    sealed class Runner : ICommandRunner
    {
        public Task<CommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
            => throw new InvalidOperationException("No real CLI may run in this fixture.");
    }
}
