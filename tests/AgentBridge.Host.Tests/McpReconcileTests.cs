using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Transport.Tests;
using Xunit;

// #8397: after an update changed the MCP shim, one agent's config still named the removed copy and its MCP server could not
// start for a day; another's was refused as "foreign or edited" at every start. Entries are now reconciled from what the
// configs hold, each agent on its own. Temp folders only; nothing here is executed.
public sealed class McpReconcileTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-mcp-reconcile-" + Guid.NewGuid().ToString("N"));
    string Profile => Path.Combine(root, "profiles", "default");
    string Install => Path.Combine(root, "AgentBridgeApp");
    string Copilot => Path.Combine(root, "copilot", "mcp-config.json");
    string Claude => UsageOptions.ClaudeAccountFor(Path.Combine(root, "claude"));
    string Staged => Path.Combine(Profile, "runtime", "mcp");
    string Old(char digit = 'a') => Path.Combine(Staged, new string(digit, 64), "agent-bridge-mcp.exe");

    public McpReconcileTests()
    {
        Directory.CreateDirectory(Path.Combine(Install, "current"));
        Directory.CreateDirectory(Profile);
        Directory.CreateDirectory(Path.GetDirectoryName(Copilot)!);
        Directory.CreateDirectory(Path.Combine(root, "claude"));
        File.WriteAllText(Path.Combine(Install, "Update.exe"), "fixture");
        foreach (var name in new[] { "agent-bridge-host.exe", "agent-bridge-host.dll", "agent-bridge-mcp.exe", "agent-bridge-host-hook.exe" })
        { File.WriteAllText(Path.Combine(Install, "current", name), "fixture " + name); }
        File.WriteAllText(Path.Combine(Profile, "config.json"), """{"mcp":{"shim":true}}""");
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

    // A host as it is after a start: nothing remembered from the one before.
    StandaloneHooks Host() => new(Profile, new(Path.GetDirectoryName(Copilot)!, Path.Combine(root, "claude"), Path.Combine(root, "codex")),
        Path.Combine(Install, "current", "agent-bridge-host-hook.exe"), Path.Combine(root, "legacy"), () => null, new Locator(), new Runner());

    // An entry as the host wrote it for an earlier shim, with whatever else a person or the agent's CLI put beside it.
    string Entry(string command, string extra = "") => "{\"type\":\"stdio\",\"command\":" + JsonSerializer.Serialize(command)
        + ",\"args\":[\"--pointer\"," + JsonSerializer.Serialize(Path.Combine(Staged, "host.json")) + ",\"--install\"," + JsonSerializer.Serialize(Install) + "]" + extra + "}";
    static JsonNode Slipgates(string config) => JsonNode.Parse(File.ReadAllText(config))!["mcpServers"]!["slipgates"]!;

    [WindowsFact("the MCP shim is registered only on Windows")]
    public void A_start_repairs_Claudes_entry_that_names_a_shim_copy_an_update_removed()
    {
        File.WriteAllText(Claude, "{\"numStartups\": 3,\n  \"mcpServers\": {\"other\": {\"command\": \"mine\"}, \"slipgates\": "
            + Entry(Old(), ",\"env\":{\"MINE\":\"1\"}") + "},\n  \"projects\": {}}\n");
        var host = Host();

        var lines = host.ReconcileMcp();

        var entry = Slipgates(Claude);
        Assert.Equal(host.Mcp().Command, (string?)entry["command"]);
        Assert.True(File.Exists((string?)entry["command"]));
        Assert.Equal("1", (string?)entry["env"]!["MINE"]);
        var whole = JsonNode.Parse(File.ReadAllText(Claude))!;
        Assert.Equal(3, (int)whole["numStartups"]!);
        Assert.Equal("mine", (string?)whole["mcpServers"]!["other"]!["command"]);
        Assert.StartsWith("{\"numStartups\": 3,\n  \"mcpServers\": {\"other\": {\"command\": \"mine\"}", File.ReadAllText(Claude));
        Assert.StartsWith("[mcp-reconcile] claude: ", Assert.Single(lines));
        // The next start finds it current: nothing is written and nothing is said.
        var bytes = File.ReadAllBytes(Claude);
        Assert.Empty(Host().ReconcileMcp());
        Assert.Equal(bytes, File.ReadAllBytes(Claude));
    }

    [WindowsFact("the MCP shim is registered only on Windows")]
    public void Copilots_entry_with_keys_someone_added_is_repaired_and_keeps_them()
    {
        Assert.NotNull(Host().MessagingMcp(true));
        var config = JsonNode.Parse(File.ReadAllText(Copilot))!;
        var entry = config["mcpServers"]!["slipgates"]!;
        entry["command"] = Old();
        entry["env"]!["EXTRA"] = "1";
        entry["tools"] = new JsonArray("read_inbox");
        entry["custom"] = new JsonObject { ["k"] = 1 };
        File.WriteAllText(Copilot, config.ToJsonString());
        var host = Host();

        // Before: "Copilot Slipgates MCP entry is foreign or edited; no changes made.", at every start.
        Assert.NotNull(host.MessagingMcp(true, ownedOnly: true));

        entry = Slipgates(Copilot);
        Assert.Equal(host.Mcp().Command, (string?)entry["command"]);
        Assert.Equal("1", (string?)entry["env"]!["EXTRA"]);
        Assert.Equal(["read_inbox"], entry["tools"]!.AsArray().Select(t => (string?)t));
        Assert.Equal(1, (int)entry["custom"]!["k"]!);
        Assert.Null(host.MessagingMcp(true, ownedOnly: true));
        Assert.Equal("1", (string?)Slipgates(Copilot)["env"]!["EXTRA"]);
        Assert.Empty(host.ReconcileMcp());
    }

    [WindowsFact("the MCP shim is registered only on Windows")]
    public void A_current_entry_ours_by_shape_without_a_record_is_recorded_so_messaging_off_removes_it()
    {
        Assert.NotNull(Host().MessagingMcp(true));
        File.Delete(Path.Combine(root, "copilot", "agent-bridge-mcp.json"));
        var bytes = File.ReadAllBytes(Copilot);

        // Before, a current entry had no notice, so its record was never written and messaging off left the entry installed.
        Assert.Empty(Host().ReconcileMcp());
        Assert.Equal(bytes, File.ReadAllBytes(Copilot));
        Assert.True(File.Exists(Path.Combine(root, "copilot", "agent-bridge-mcp.json")));
        Host().MessagingMcp(false, ownedOnly: true);
        Assert.False(JsonNode.Parse(File.ReadAllText(Copilot))!["mcpServers"]?.AsObject().ContainsKey("slipgates") ?? false);
    }

    [WindowsFact("the MCP shim is registered only on Windows")]
    public void An_entry_repaired_to_the_host_itself_keeps_the_keys_someone_added_on_every_later_pass()
    {
        File.WriteAllText(Path.Combine(Profile, "config.json"), """{"mcp":{"shim":false}}""");
        File.WriteAllText(Claude, "{\"mcpServers\":{\"slipgates\":" + Entry(Old(), ",\"env\":{\"MINE\":\"1\"},\"custom\":true") + "}}");
        var host = Host();

        var line = Assert.Single(host.ReconcileMcp());

        // Before, the read-back found an entry owned only by its record and rewrote it whole, dropping env and custom.
        Assert.Contains("now runs", line);
        var entry = Slipgates(Claude);
        Assert.Equal(host.Mcp().Command, (string?)entry["command"]);
        Assert.Equal("1", (string?)entry["env"]!["MINE"]);
        Assert.True((bool)entry["custom"]!);
        var bytes = File.ReadAllBytes(Claude);
        Assert.Empty(Host().ReconcileMcp());
        Assert.Equal(bytes, File.ReadAllBytes(Claude));
    }

    [WindowsFact("the MCP shim is registered only on Windows")]
    public void A_Claude_config_with_no_slipgates_entry_is_said_once_and_left_as_it_is()
    {
        // Seen on a test machine (#8542): Claude's config had no slipgates entry at all, so its sessions had no mailbox, silently.
        const string config = "{\"numStartups\": 3, \"mcpServers\": {\"other\": {\"command\": \"mine\"}}}";
        File.WriteAllText(Claude, config);
        var host = Host();

        var line = Assert.Single(host.ReconcileMcp());

        Assert.StartsWith("[mcp-reconcile] claude: ", line);
        Assert.Contains("no slipgates entry", line);
        Assert.Equal(config, File.ReadAllText(Claude));
        Assert.Empty(host.ReconcileMcp());
    }

    [WindowsFact("the MCP shim is registered only on Windows")]
    public void A_config_that_does_not_parse_is_never_written_and_does_not_stop_another_agents_repair()
    {
        File.WriteAllText(Copilot, "{\"mcpServers\":{\"slipgates\":{broken");
        File.WriteAllText(Claude, "{\"mcpServers\":{\"slipgates\":" + Entry(Old()) + "}}");
        var host = Host();

        var lines = host.ReconcileMcp();

        Assert.Equal("{\"mcpServers\":{\"slipgates\":{broken", File.ReadAllText(Copilot));
        Assert.Equal([Copilot], Directory.GetFiles(Path.GetDirectoryName(Copilot)!));
        Assert.Equal(host.Mcp().Command, (string?)Slipgates(Claude)["command"]);
        Assert.Contains(lines, l => l.StartsWith("[mcp-reconcile] copilot: ", StringComparison.Ordinal) && l.Contains("was left as it is"));
        Assert.Contains(lines, l => l.StartsWith("[mcp-reconcile] claude: ", StringComparison.Ordinal) && l.Contains("now runs"));
    }

    // Somewhere else entirely, and a file in this profile's shim folder that is not run through its pointer: neither is ours.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_slipgates_entry_that_runs_something_else_is_left_alone_and_said_once(bool underShimFolder)
    {
        // The MCP shim is registered only on Windows.
        if (!OperatingSystem.IsWindows()) { return; }
        // A command line can carry a secret; the line names the agent, the file and why, never what the entry runs.
        var command = (underShimFolder ? Path.Combine(Staged, "elsewhere", "server.exe") : @"C:\elsewhere\server.exe") + " --token sk-FAKE-SECRET-8553";
        var foreign = "{\"mcpServers\":{\"slipgates\":{\"command\":" + JsonSerializer.Serialize(command) + ",\"args\":[\"--pointer\",\"C:\\\\elsewhere\\\\host.json\"]}}}";
        File.WriteAllText(Claude, foreign);
        var host = Host();

        var line = Assert.Single(host.ReconcileMcp());

        Assert.Contains("foreign or edited", line);
        Assert.Contains($"Claude {AgentBridge.Protocol.Product.Name} MCP entry in {Claude} ", line);
        Assert.DoesNotContain("FAKE-SECRET", line);
        Assert.DoesNotContain("elsewhere", line);
        Assert.Empty(host.ReconcileMcp());
        Assert.Equal(foreign, File.ReadAllText(Claude));
        Assert.False(File.Exists(Path.Combine(root, "claude", "agent-bridge-mcp.json")));
    }

    [WindowsFact("the MCP shim is staged only on Windows")]
    public void An_older_shim_copy_a_config_still_names_is_kept_though_no_ownership_record_names_it()
    {
        _ = Host().Mcp();
        foreach (var copy in new[] { Old('b'), Old('c') })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.WriteAllText(copy, "an earlier shim");
        }
        Directory.CreateDirectory(Path.Combine(root, "codex"));
        File.WriteAllText(Path.Combine(root, "codex", "config.toml"), "[mcp_servers.slipgates]\ncommand = '" + Old('b') + "'\n");

        _ = Host().Mcp();

        Assert.True(File.Exists(Old('b')));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Old('c'))));
    }
}
