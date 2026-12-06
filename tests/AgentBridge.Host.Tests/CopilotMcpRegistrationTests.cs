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
        var result = await service.ApplyAsync(new("agency", "install"));
        Assert.True(result.Completed, result.Detail);
        var servers = Read()["mcpServers"]!.AsObject();
        var entry = servers["agent-bridge"]!.AsObject();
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
    public async Task A_new_config_is_removed_only_when_no_other_content_was_added()
    {
        await Install();
        Assert.Single(Read()["mcpServers"]!.AsObject());
        await Remove();
        Assert.False(File.Exists(Config));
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
    public async Task Invalid_or_foreign_config_fails_before_any_registration_is_written(string original)
    {
        Write(original);
        var bytes = File.ReadAllBytes(Config);
        var result = await new AgentSetupService(Setup, () => null).ApplyAsync(new("copilot", "install"));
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
        Write(File.ReadAllText(Config).Replace("{\"agent-bridge\"", "{/*later*/\"agent-bridge\"", StringComparison.Ordinal));
        await Remove();
        Assert.Equal("{\"mcpServers\":{/*later*/}}", File.ReadAllText(Config));
    }

    [Theory]
    [InlineData(true, "/*later*/", "mcpServers")]
    [InlineData(false, "/*later*/", "mcpServers")]
    [InlineData(true, "//later\r\n", "mcpServers")]
    [InlineData(false, "//later\r\n", "mcpServers")]
    [InlineData(true, "/*later*/", "agent-bridge")]
    [InlineData(false, "/*later*/", "agent-bridge")]
    [InlineData(true, "//later\r\n", "agent-bridge")]
    [InlineData(false, "//later\r\n", "agent-bridge")]
    public async Task Later_comments_between_property_names_and_values_are_preserved(bool createdFile, string comment, string key)
    {
        if (!createdFile) Write("{}");
        await Install();
        Write(File.ReadAllText(Config).Replace("\"" + key + "\":", "\"" + key + "\":" + comment, StringComparison.Ordinal));
        await Remove();
        Assert.Equal(key == "mcpServers" ? "{\"mcpServers\":" + comment + "{}}" : "{\"mcpServers\":{" + comment + "}}", File.ReadAllText(Config));
    }

    [Theory]
    [InlineData("\"agent-bridge\":{", "/*removal-note*/")]
    [InlineData("\"agent-bridge\":{", "//removal-note\r\n")]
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
            var result = await new AgentSetupService(Setup, () => null).ApplyAsync(new("copilot", "install"));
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
        Assert.Equal(newer, (string?)Read()["mcpServers"]!["agent-bridge"]!["command"]);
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
