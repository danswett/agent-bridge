using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Migration;
using AgentBridge.Local;

namespace AgentBridge.Host;

public sealed partial class StandaloneHooks
{
    public McpSetupNotice? McpNotice { get; private set; }

    async Task<Func<CancellationToken, Task>> PlanMcpAsync(string agent, TextWriter output, CancellationToken ct)
    {
        var host = Path.Combine(Path.GetDirectoryName(hookSource)!, "agent-bridge-host.exe");
        if (!File.Exists(host)) { throw new FileNotFoundException("The packaged MCP host is missing; reinstall the app.", host); }
        if (agent != "codex")
        {
            var plan = CopilotMcpRegistration.Plan(Home(agent), profile, host, true,
                agent == "claude" ? UsageOptions.ClaudeAccountFor(homes.Claude, homes.ClaudeConfigDirExplicit) : null);
            return _ =>
            {
                plan.Apply(output);
                if (plan.Changed) { McpNotice = new(plan.Path, plan.BackupPath, plan.Migrating); }
                return Task.CompletedTask;
            };
        }
        // Let Codex parse and edit its TOML; never maintain a second, partial TOML parser.
        var executable = locator.Find(Launchers.Find("codex")!, LaunchSettings().Agent("codex"))!;
        var config = Path.Combine(homes.Codex, "config.toml");
        var before = File.Exists(config) ? File.ReadAllBytes(config) : null;
        if (new FileInfo(config).LinkTarget != null) { throw new InvalidOperationException("Codex MCP config is a file link; no changes made."); }
        var ownerPath = Path.Combine(homes.Codex, "agent-bridge-mcp.json");
        var ownerBefore = MigrationRecord.Hash(ownerPath);
        var owner = ownerBefore == null ? null : Read(ownerPath);
        if (owner != null && ((string?)owner["profile"] is not { } owned || !Same(owned, profile) || owner["transport"] is not JsonObject))
            throw new InvalidOperationException("Foreign Codex MCP ownership record; no changes made.");
        var transport = JsonSerializer.SerializeToNode(new { type = "stdio", command = host, args = new[] { "mcp" },
            env = new Dictionary<string, string> { ["AGENT_BRIDGE_ROOT"] = Path.GetDirectoryName(profile)!, ["AGENT_BRIDGE_PROFILE"] = Path.GetFileName(profile) },
            env_vars = Array.Empty<string>(), cwd = (string?)null })!;
        async Task<JsonObject[]> Entries(CancellationToken token)
        {
            var text = await RunCodexAsync(executable, ["mcp", "list", "--json"], token);
            if (JsonNode.Parse(text) is not JsonArray list || list.Any(n => n is not JsonObject || n["name"] is not JsonValue)
                || list.Select(n => (string?)n!["name"]).Distinct(StringComparer.Ordinal).Count() != list.Count)
                throw new InvalidDataException("Codex MCP inventory is unreadable; no changes made.");
            return list.OfType<JsonObject>().Where(n => (string?)n["name"] is "slipgates" or "agent-bridge").ToArray();
        }
        var entries = Directory.Exists(homes.Codex) ? await Entries(ct) : [];
        if (entries.Length > 1) { throw new InvalidOperationException("Both MCP names exist in Codex; inspect them before setup."); }
        var current = entries.SingleOrDefault();
        if (current != null)
        {
            // Inventory omits tool restrictions; get must prove add will not discard custom settings.
            var detail = JsonNode.Parse(await RunCodexAsync(executable, ["mcp", "get", (string)current["name"]!, "--json"], ct));
            var expected = new JsonObject { ["name"] = current["name"]!.DeepClone(), ["enabled"] = true,
                ["transport"] = current["transport"]?.DeepClone(), ["disabled_reason"] = null, ["enabled_tools"] = null,
                ["disabled_tools"] = null, ["startup_timeout_sec"] = null, ["tool_timeout_sec"] = null };
            if (!JsonNode.DeepEquals(detail, expected))
                throw new InvalidOperationException("Codex MCP entry is foreign, disabled or edited; no changes made.");
        }
        var manual = transport.DeepClone();
        manual["env"] = null;
        if (current != null && (current["transport"] is not JsonObject || (bool?)current["enabled"] != true
            || !JsonNode.DeepEquals(current["transport"], transport)
                && !JsonNode.DeepEquals(current["transport"], owner?["transport"])
                && !JsonNode.DeepEquals(current["transport"], manual)))
            throw new InvalidOperationException("Codex MCP entry is foreign, disabled or edited; no changes made.");
        var migrating = (string?)current?["name"] == "agent-bridge";
        var changed = current == null || migrating || !JsonNode.DeepEquals(current["transport"], transport);
        return async token =>
        {
            if (new FileInfo(config).LinkTarget != null || MigrationRecord.Hash(config) != (before == null ? null : MigrationRecord.Hash(before)))
                throw new DurableFile.ChangedMeanwhileException(config);
            if (changed)
            {
                var backup = before == null ? null : CopilotMcpRegistration.Backup(config, before);
                if (backup != null) { output.WriteLine($"Prior Codex config backup: {backup}."); }
                if (migrating) { await RunCodexAsync(executable, ["mcp", "remove", "agent-bridge"], token); }
                await RunCodexAsync(executable, ["mcp", "add", "slipgates",
                    "--env", "AGENT_BRIDGE_ROOT=" + Path.GetDirectoryName(profile),
                    "--env", "AGENT_BRIDGE_PROFILE=" + Path.GetFileName(profile), "--", host, "mcp"], token);
                var actual = await Entries(token);
                if (actual.Length != 1 || (string?)actual[0]["name"] != "slipgates"
                    || (bool?)actual[0]["enabled"] != true || !JsonNode.DeepEquals(actual[0]["transport"], transport))
                    throw new InvalidOperationException("Codex did not save the requested MCP entry; inspect its config and backup before retrying.");
                McpNotice = new(config, backup, migrating);
                output.WriteLine($"Registered slipgates MCP server in {config}.");
            }
            var saved = new JsonObject { ["profile"] = profile, ["transport"] = transport.DeepClone() };
            if (ownerBefore != MigrationRecord.Hash(Bytes(saved))) { DurableFile.Replace(ownerPath, Bytes(saved), ownerBefore); }
            else if (MigrationRecord.Hash(ownerPath) != ownerBefore) { throw new DurableFile.ChangedMeanwhileException(ownerPath); }
        };
    }
}
