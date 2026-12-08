using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Migration;
using AgentBridge.Local;
using Xunit;

public sealed class CopilotMcpRegistrationTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-mcp-" + Guid.NewGuid().ToString("N"));
    string Profile => Path.Combine(root, "profiles", "default");
    string Config => Path.Combine(root, "copilot", "mcp-config.json");
    string Source => Path.Combine(root, "agent-bridge-host.exe");
    string Owner => Path.Combine(Path.GetDirectoryName(Config)!, "agent-bridge-mcp.json");
    CopilotMcpRegistration Plan(bool install = true, string? source = null, string? profile = null)
        => CopilotMcpRegistration.Plan(Path.GetDirectoryName(Config)!, profile ?? Profile, source ?? Source, install);
    void Install() => Plan().Apply();
    void Remove() => Plan(false).Apply();
    JsonObject Read() => JsonNode.Parse(File.ReadAllText(Config),
        documentOptions: new() { AllowTrailingCommas = true, CommentHandling = System.Text.Json.JsonCommentHandling.Skip })!.AsObject();
    void Write(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Config)!);
        File.WriteAllText(Config, text);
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
    public void Registration_is_native_repeatable_and_restores_original_bytes(string original)
    {
        Write(original);
        var bytes = File.ReadAllBytes(Config);
        Install();
        var entry = Read()["mcpServers"]!["slipgates"]!.AsObject();
        Assert.Equal(Source, (string?)entry["command"]);
        Assert.Equal(new[] { "mcp" }, entry["args"]!.AsArray().Select(n => (string)n!).ToArray());
        Assert.Equal(Path.GetDirectoryName(Profile), (string?)entry["env"]!["AGENT_BRIDGE_ROOT"]);
        Assert.Equal("default", (string?)entry["env"]!["AGENT_BRIDGE_PROFILE"]);
        Assert.Single(entry["env"]!.AsObject(), p => p.Key == "AGENT_BRIDGE_PROFILE");
        Assert.Equal(2, entry["env"]!.AsObject().Count);
        var registered = File.ReadAllBytes(Config);
        Install();
        Assert.Equal(registered, File.ReadAllBytes(Config));
        Remove();
        Assert.Equal(bytes, File.ReadAllBytes(Config));
        Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Config)!, "*.bak"))));
        Assert.False(File.Exists(Owner));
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
    public void Invalid_or_foreign_config_is_unchanged(string original)
    {
        Write(original);
        var bytes = File.ReadAllBytes(Config);
        Assert.Throws<InvalidOperationException>(Install);
        Assert.Equal(bytes, File.ReadAllBytes(Config));
        Assert.False(File.Exists(Owner));
    }

    [Fact]
    public void A_new_config_is_removed_when_no_other_content_was_added()
    {
        Install();
        Remove();
        Assert.False(File.Exists(Config));
    }

    [Theory]
    [InlineData("slipgates")]
    [InlineData("agent-bridge")]
    public void Exact_manual_native_entries_are_adopted_but_unowned_cleanup_is_a_no_op(string name)
    {
        Write(new JsonObject { ["mcpServers"] = new JsonObject { [name] = new JsonObject {
            ["type"] = "local", ["command"] = Source, ["args"] = new JsonArray("mcp"), ["tools"] = new JsonArray("*")
        } } }.ToJsonString());
        var original = File.ReadAllBytes(Config);
        Remove();
        Assert.Equal(original, File.ReadAllBytes(Config));
        Install();
        Assert.NotNull(Read()["mcpServers"]!["slipgates"]!["env"]!["AGENT_BRIDGE_PROFILE"]);
        Remove();
        Assert.Empty(Read()["mcpServers"]!.AsObject());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Failed_creation_does_not_claim_a_concurrently_created_file_or_map(bool map, bool retry)
    {
        if (map) Write("{}");
        var plan = Plan();
        var personal = map ? "{\"mcpServers\":{}}" : "{}";
        try
        {
            DurableFile.BeforeCommit.Value = path => { if (path == Config) Write(personal); };
            Assert.Throws<DurableFile.ChangedMeanwhileException>(plan.Apply);
        }
        finally { DurableFile.BeforeCommit.Value = null; }
        if (retry) Install();
        Remove();
        Assert.Equal(personal, File.ReadAllText(Config));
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
            Assert.Throws<InvalidOperationException>(() => Plan().Apply());
            Assert.Equal(original, File.ReadAllBytes(Config));
            Assert.False(File.Exists(Owner));
            return;
        }
        try
        {
            DurableFile.BeforeCommit.Value = path =>
            {
                if (path == backup || path == Config) Assert.True(DeviceMacFile.IsPrivate(Assert.Single(directory.GetFiles(".*.tmp")).FullName));
            };
            Install();
        }
        finally { DurableFile.BeforeCommit.Value = null; }
        Assert.True(DeviceMacFile.IsPrivate(backup));
        Assert.True(DeviceMacFile.IsPrivate(Config));
        Assert.Equal(original, File.ReadAllBytes(backup));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void No_op_cleanup_refuses_a_concurrent_restore_and_retains_ownership(bool existingFile)
    {
        if (existingFile) Write("{\"unknown\":1}");
        Install();
        var registered = File.ReadAllBytes(Config);
        if (existingFile) Write("{\"unknown\":1}"); else File.Delete(Config);
        var plan = Plan(false);
        File.WriteAllBytes(Config, registered);
        Assert.Throws<DurableFile.ChangedMeanwhileException>(plan.Apply);
        Assert.Equal(registered, File.ReadAllBytes(Config));
        Assert.True(File.Exists(Owner));
    }

    [Theory]
    [InlineData("\"slipgates\":{", "/*removal-note*/")]
    [InlineData("\"slipgates\":{", "//removal-note\r\n")]
    [InlineData("[\"mcp\"", "/*nested*/")]
    [InlineData("\"mcpServers\":", "/*map*/")]
    [InlineData("\"slipgates\":", "//separator\r\n")]
    public void Removal_keeps_comments_in_values_and_separators(string anchor, string comment)
    {
        Install();
        var text = File.ReadAllText(Config);
        var at = text.IndexOf(anchor, StringComparison.Ordinal) + (anchor[0] == '[' ? 1 : anchor.Length);
        Write(text.Insert(at, comment));
        Remove();
        Assert.Equal(anchor == "\"mcpServers\":" ? "{\"mcpServers\":" + comment + "{}}" : "{\"mcpServers\":{" + comment + "}}", File.ReadAllText(Config));
    }

    [Fact]
    public void Repair_and_command_upgrade_preserve_comments_and_formatting()
    {
        Install();
        Write(File.ReadAllText(Config).Replace("{\"type\"", "{ /*repair-note*/\r\n \"type\"", StringComparison.Ordinal)
            .Replace("[\"mcp\"", "[//argument-note\r\n\"mcp\"", StringComparison.Ordinal));
        var edited = File.ReadAllBytes(Config);
        Install();
        Assert.Equal(edited, File.ReadAllBytes(Config));
        var newer = Path.Combine(root, "new", "agent-bridge-host.exe");
        Plan(source: newer).Apply();
        Assert.Contains("/*repair-note*/", File.ReadAllText(Config));
        Assert.Contains("//argument-note\r\n", File.ReadAllText(Config));
        Assert.Equal(newer, (string?)Read()["mcpServers"]!["slipgates"]!["command"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unresolved_config_links_are_refused_and_resolved_links_preserved(bool dangling)
    {
        var target = Path.Combine(root, "dotfiles.json");
        if (dangling) Directory.CreateDirectory(Path.GetDirectoryName(Config)!);
        else { Install(); File.Move(Config, target); }
        File.CreateSymbolicLink(Config, target);
        if (dangling) { Assert.Throws<InvalidOperationException>(Install); Assert.False(File.Exists(target)); }
        else { Remove(); Assert.Equal("{}", File.ReadAllText(target)); }
        Assert.Equal(target, new FileInfo(Config).LinkTarget);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Legacy_migration_backs_up_once_and_refuses_collisions(bool collision)
    {
        Install();
        Write(File.ReadAllText(Config).Replace("\"slipgates\":", "\"agent\\u002dbridge\":/*legacy*/", StringComparison.Ordinal));
        if (collision) Write(File.ReadAllText(Config).Replace("\"mcpServers\":{", "\"mcpServers\":{\"slipgates\":{},", StringComparison.Ordinal));
        var original = File.ReadAllBytes(Config);
        if (collision) { Assert.Throws<InvalidOperationException>(Install); Assert.Equal(original, File.ReadAllBytes(Config)); return; }
        using var output = new StringWriter();
        Plan().Apply(output);
        Assert.Contains("Migrated agent-bridge to slipgates", output.ToString());
        Assert.Contains("/*legacy*/", File.ReadAllText(Config));
        Assert.Null(Read()["mcpServers"]!["agent-bridge"]);
        Assert.NotNull(Read()["mcpServers"]!["slipgates"]);
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Config)!, "*.bak"))));
        using var repeated = new StringWriter();
        Plan().Apply(repeated);
        Assert.Equal("", repeated.ToString());
    }

    [Fact]
    public void Interrupted_upgrade_retries_but_edited_entries_and_foreign_profiles_refuse()
    {
        Install();
        var newer = Path.Combine(root, "new", "agent-bridge-host.exe");
        try
        {
            DurableFile.BeforeCommit.Value = path => { if (path == Config) throw new IOException("fixture interrupted update"); };
            Assert.Throws<IOException>(() => Plan(source: newer).Apply());
        }
        finally { DurableFile.BeforeCommit.Value = null; }
        Plan(source: newer).Apply();
        Assert.Throws<InvalidOperationException>(() => Plan(profile: Path.Combine(root, "other")));
        Write(File.ReadAllText(Config).Replace("\"mcp\"", "\"edited\"", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(Remove);
    }

    [Fact]
    public void Uninstall_preserves_later_personal_servers_and_unknown_values_byte_for_byte()
    {
        Write("{\"mcpServers\":{},\"unknown\" : [ 1 ]}\r\n");
        Install();
        var text = File.ReadAllText(Config);
        const string personal = "\"personal\" : { \"command\" : \"private\", \"unknown\":1e+02 }";
        text = text.Replace("\"mcpServers\":{", "\"mcpServers\":{" + personal + ",", StringComparison.Ordinal);
        Write(text.Replace("[ 1 ]", "[ 1, 2 ]", StringComparison.Ordinal));
        Remove();
        Assert.Equal("{\"mcpServers\":{" + personal + "},\"unknown\" : [ 1, 2 ]}\r\n", File.ReadAllText(Config));
    }
}
