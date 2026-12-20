using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Migration;
using AgentBridge.Local;
using Tomlyn.Model;

namespace AgentBridge.Host;

public sealed partial class StandaloneHooks
{
    async Task<Func<CancellationToken, Task>> PlanMcpAsync(string agent, TextWriter output, CancellationToken ct)
    {
        var host = Path.Combine(Path.GetDirectoryName(hookSource)!, "agent-bridge-host.exe");
        if (!File.Exists(host)) { throw new FileNotFoundException("The packaged MCP host is missing; reinstall the app.", host); }
        var command = Mcp();
        if (agent != "codex")
        {
            var plan = CopilotMcpRegistration.Plan(Home(agent), profile, command.Command, true,
                configPath: UsageOptions.ClaudeAccountFor(homes.Claude, homes.ClaudeConfigDirExplicit), args: command.Args, direct: host);
            return _ =>
            {
                plan.Apply(output);
                McpRegistration = plan.Notice;
                return Task.CompletedTask;
            };
        }
        // Codex owns TOML edits; a complete parser checks what its lossy JSON inventory omits.
        var executable = locator.Find(Launchers.Find("codex")!, LaunchSettings().Agent("codex"))!;
        var config = Path.Combine(homes.Codex, "config.toml");
        var before = File.Exists(config) ? File.ReadAllBytes(config) : null;
        if (new FileInfo(config).LinkTarget != null) { throw new InvalidOperationException("Codex MCP config is a file link; no changes made."); }
        var ownerPath = Path.Combine(homes.Codex, "agent-bridge-mcp.json");
        var ownerBefore = MigrationRecord.Hash(ownerPath);
        var owner = ownerBefore == null ? null : Read(ownerPath);
        if (owner != null && ((string?)owner["profile"] is not { } owned || !Same(owned, profile) || owner["transport"] is not JsonObject))
            throw new InvalidOperationException("Foreign Codex MCP ownership record; no changes made.");
        var transport = JsonSerializer.SerializeToNode(new { type = "stdio", command = command.Command, args = command.Args,
            env = new Dictionary<string, string> { ["AGENT_BRIDGE_ROOT"] = Path.GetDirectoryName(profile)!, ["AGENT_BRIDGE_PROFILE"] = Path.GetFileName(profile) },
            env_vars = Array.Empty<string>(), cwd = (string?)null })!;
        Task<JsonObject[]> Entries(CancellationToken token) => CodexMcpEntriesAsync(executable, token);
        var entries = Directory.Exists(homes.Codex) ? await Entries(ct) : [];
        if (entries.Length > 1) { throw new InvalidOperationException("Both MCP names exist in Codex; inspect them before setup."); }
        var current = entries.SingleOrDefault();
        var manual = transport.DeepClone();
        manual["env"] = null;
        // The host itself, as registered before the MCP shim, adopted like the shim's own transport.
        var direct = transport.DeepClone();
        direct["command"] = host;
        direct["args"] = new JsonArray("mcp");
        var directManual = direct.DeepClone();
        directManual["env"] = null;
        if (current != null && (current["transport"] is not JsonObject || (bool?)current["enabled"] != true
            || !JsonNode.DeepEquals(current["transport"], owner?["transport"])
                && !new[] { transport, manual, direct, directManual }.Any(t => JsonNode.DeepEquals(current["transport"], t))))
            throw new InvalidOperationException("Codex MCP entry is foreign, disabled or edited; no changes made.");
        // Inventory may come from a project override, but mcp add/remove edits the user file.
        bool MatchesUserConfig()
        {
            if (before == null) { return current == null; }
            if (!Tomlyn.TomlSerializer.TryDeserialize<TomlTable>(Registrations.Decode(before), out var full) || full == null) { return false; }
            if (!full.TryGetValue("mcp_servers", out var all)) { return current == null; }
            if (all is not TomlTable servers) { return false; }
            var raw = servers.Where(p => p.Key is "slipgates" or "agent-bridge").ToArray();
            if (current == null) { return raw.Length == 0; }
            if (raw.Length != 1 || raw[0].Key != (string?)current["name"] || raw[0].Value is not TomlTable server
                || server.Keys.Any(k => k is not ("command" or "args" or "env"))) { return false; }
            var saved = JsonSerializer.SerializeToNode(server)!;
            return new[] { "command", "args", "env" }.All(k => JsonNode.DeepEquals(saved[k], current["transport"]![k]));
        }
        if (!MatchesUserConfig()) { throw new InvalidOperationException("Codex MCP entry is foreign, disabled or edited; no changes made."); }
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
                    "--env", "AGENT_BRIDGE_PROFILE=" + Path.GetFileName(profile), "--", command.Command, .. command.Args], token);
                var actual = await Entries(token);
                if (actual.Length != 1 || (string?)actual[0]["name"] != "slipgates"
                    || (bool?)actual[0]["enabled"] != true || !JsonNode.DeepEquals(actual[0]["transport"], transport))
                    throw new InvalidOperationException("Codex did not save the requested MCP entry; inspect its config and backup before retrying.");
                McpRegistration = new(config, backup, migrating);
                output.WriteLine($"Registered slipgates MCP server in {config}.");
            }
            var saved = new JsonObject { ["profile"] = profile, ["transport"] = transport.DeepClone() };
            if (ownerBefore != MigrationRecord.Hash(Bytes(saved))) { DurableFile.Replace(ownerPath, Bytes(saved), ownerBefore); }
            else if (MigrationRecord.Hash(ownerPath) != ownerBefore) { throw new DurableFile.ChangedMeanwhileException(ownerPath); }
        };
    }

    async Task<JsonObject[]> CodexMcpEntriesAsync(string executable, CancellationToken token)
    {
        var text = await RunCodexAsync(executable, ["mcp", "list", "--json"], token);
        if (JsonNode.Parse(text) is not JsonArray list || list.Any(n => n is not JsonObject || n["name"] is not JsonValue)
            || list.Select(n => (string?)n!["name"]).Distinct(StringComparer.Ordinal).Count() != list.Count)
            throw new InvalidDataException("Codex MCP inventory is unreadable; no changes made.");
        return list.OfType<JsonObject>().Where(n => (string?)n["name"] is "slipgates" or "agent-bridge").ToArray();
    }

    // #9015: removing Claude's or Codex's setup takes this profile's MCP entry with it, as Copilot's McpPlan(false) does, so
    // uninstall can delete the shim that entry names. Planned before any change: without an ownership record nothing is
    // touched; a foreign record, or an owned entry someone edited, refuses the whole removal with nothing changed.
    async Task<Func<CancellationToken, Task>?> PlanMcpRemovalAsync(string agent, string? executable, TextWriter output, CancellationToken ct)
    {
        if (agent == "claude")
        {
            var host = McpCommand.Direct(Path.Combine(Path.GetDirectoryName(hookSource)!, "agent-bridge-host.exe"));
            var plan = CopilotMcpRegistration.Plan(Home(agent), profile, host.Command, false,
                configPath: UsageOptions.ClaudeAccountFor(homes.Claude, homes.ClaudeConfigDirExplicit), args: host.Args, direct: host.Command);
            return _ => { plan.Apply(output); return Task.CompletedTask; };
        }
        if (agent != "codex") { return null; }
        var ownerPath = Path.Combine(homes.Codex, "agent-bridge-mcp.json");
        var ownerBefore = MigrationRecord.Hash(ownerPath);
        if (ownerBefore == null) { return null; }
        var owner = Read(ownerPath);
        if ((string?)owner["profile"] is not { } owned || !Same(owned, profile) || owner["transport"] is not JsonObject recorded)
            throw new InvalidOperationException("Foreign Codex MCP ownership record; no changes made.");
        var entries = await CodexMcpEntriesAsync(executable!, ct);
        if (entries.Length > 1 || entries.Length == 1 && !JsonNode.DeepEquals(entries[0]["transport"], recorded))
            throw new InvalidOperationException("Codex MCP entry is foreign or edited, so it is not this profile's MCP server; no changes made.");
        var current = entries.SingleOrDefault();
        return async token =>
        {
            if (current != null)
            {
                var config = Path.Combine(homes.Codex, "config.toml");
                if (File.Exists(config)) { output.WriteLine($"Prior Codex config backup: {CopilotMcpRegistration.Backup(config, File.ReadAllBytes(config))}."); }
                await RunCodexAsync(executable!, ["mcp", "remove", (string)current["name"]!], token);
                if ((await CodexMcpEntriesAsync(executable!, token)).Length != 0)
                    throw new InvalidOperationException("Codex did not remove its slipgates MCP entry; inspect its config and backup before retrying.");
                output.WriteLine($"Removed slipgates MCP server from {config}.");
            }
            DurableFile.Remove(ownerPath, ownerBefore);
        };
    }
}
