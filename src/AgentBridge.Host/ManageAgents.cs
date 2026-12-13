using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// manage.agents.set's change (Phase 1, #6382; docs/protocol/v1-sessions.md, "Managing a machine"): the person's agent switches, sent
// to every host from a phone, browser or another machine's app so that none needs a hand edit. Only these keys, each only if named:
//   enabled        -> agents.enabled
//   launch         -> agents.launch.enabled
//   endWhenIdle    -> agents.endWhenIdle.enabled
//   allowAllLaunch -> agents.inbound.local.launch.allowAllLaunch (an absent grant is made as { workspaces "approved", permissions "ask" })
//   chiefRole      -> agents.chiefRole (null removes it)
// Written only while the agents section reads cleanly and agents.restrictions is off; with restrictions on they stay at the machine.
internal sealed record AgentsChange(bool? Enabled, bool? Launch, bool? EndWhenIdle, bool? AllowAllLaunch, bool ChiefRoleNamed, string? ChiefRole);

internal static class ManageAgents
{
    public const string Usage = "agent settings take one or more of enabled, launch, endWhenIdle, allowAllLaunch (each true or false) and chiefRole (a role name, or null to remove it)";
    static readonly string[] Names = ["enabled", "launch", "endWhenIdle", "allowAllLaunch", "chiefRole"];
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static (AgentsChange? Change, string? Reason, string? Detail) Parse(JsonElement? args)
    {
        if (args is not { ValueKind: JsonValueKind.Object } given) { return (null, ManageReason.BadArgs, Usage); }
        var named = given.EnumerateObject().Select(p => p.Name).ToArray();
        if (named.Length == 0 || named.Any(n => !Names.Contains(n, StringComparer.Ordinal)) || named.Distinct(StringComparer.Ordinal).Count() != named.Length)
        { return (null, ManageReason.BadArgs, Usage); }
        bool? Switch(string name, ref bool bad)
        {
            if (!given.TryGetProperty(name, out var v)) { return null; }
            if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) { return v.GetBoolean(); }
            bad = true;
            return null;
        }
        var invalid = false;
        var change = new AgentsChange(Switch("enabled", ref invalid), Switch("launch", ref invalid), Switch("endWhenIdle", ref invalid),
            Switch("allowAllLaunch", ref invalid), given.TryGetProperty("chiefRole", out var role), null);
        if (change.ChiefRoleNamed)
        {
            if (role.ValueKind == JsonValueKind.String && LaunchProtocol.IsRole(role.GetString())) { change = change with { ChiefRole = role.GetString() }; }
            else if (role.ValueKind != JsonValueKind.Null) { invalid = true; }
        }
        return invalid ? (null, ManageReason.InvalidValue, Usage) : (change, null, null);
    }

    public static (ManageOutcome Outcome, string? Reason, string Detail) Apply(string folder, AgentsChange change)
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        try
        {
            using var held = HostConfigFile.Lock(folder);
            IEnumerable<string> already = [];
            if (File.Exists(path))
            {
                // Under the lock, from the file about to be changed: a section with a problem, or restrictions on, is the machine's to change.
                var (current, problem) = HostSettings.Parse(File.ReadAllText(path), path);
                if (problem is not null || current.AgentsProblems.Count != 0)
                { return (ManageOutcome.Refused, ManageReason.Unavailable, "this machine's agent settings have a problem; fix them at the machine first; nothing was changed"); }
                if (current.Agents.Restrictions)
                { return (ManageOutcome.Refused, ManageReason.NeedsRoster, "agents.restrictions is on here, so its agent settings are changed only at the machine; nothing was changed"); }
                already = current.SectionProblems;
            }
            var root = ConfigCommands.Read(path);
            var before = root.DeepClone();
            // Containers are made only for a value written, so turning off or removing what is absent leaves the file as it is.
            JsonObject Agents() => ConfigCommands.Object(root, "agents");
            if (change.Enabled is { } enabled) { Agents()["enabled"] = enabled; }
            if (change.Launch is { } launch) { ConfigCommands.Object(Agents(), "launch")["enabled"] = launch; }
            if (change.EndWhenIdle is { } endWhenIdle) { ConfigCommands.Object(Agents(), "endWhenIdle")["enabled"] = endWhenIdle; }
            if (change.AllowAllLaunch is true)
            {
                var local = ConfigCommands.Object(ConfigCommands.Object(Agents(), "inbound"), "local");
                if (local["launch"] is JsonObject grant) { grant["allowAllLaunch"] = true; }
                else { local["launch"] = new JsonObject { ["workspaces"] = "approved", ["permissions"] = "ask", ["allowAllLaunch"] = true }; }
            }
            else if (change.AllowAllLaunch is false && root["agents"]?["inbound"]?["local"]?["launch"] is JsonObject granted) { granted["allowAllLaunch"] = false; }
            if (change.ChiefRoleNamed)
            {
                if (change.ChiefRole is { } chief) { Agents()["chiefRole"] = chief; }
                else if (root["agents"] is JsonObject present) { present.Remove("chiefRole"); }
            }
            if (JsonNode.DeepEquals(before, root)) { return (ManageOutcome.Unchanged, null, "already set; nothing was changed"); }
            // Read back as serve would; written only if it adds no problem (another section's own problem stays the machine's), in one step.
            var text = root.ToJsonString(Indented) + Environment.NewLine;
            var (after, broken) = HostSettings.Parse(text, path);
            var added = (broken is null ? after.SectionProblems : after.SectionProblems.Prepend(broken)).Except(already, StringComparer.Ordinal).ToList();
            if (added.Count != 0) { return (ManageOutcome.Refused, ManageReason.InvalidValue, "not written: " + string.Join("; ", added)); }
            var temp = Path.Combine(folder, $".{HostSettings.FileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(temp, text);
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
            return (ManageOutcome.Done, null, Summary(change));
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        { return (ManageOutcome.Refused, ManageReason.Unavailable, $"this machine's config.json cannot be changed from another device ({e.Message}); nothing was changed"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return (ManageOutcome.Failed, ManageReason.Unavailable, "config.json is being changed elsewhere or could not be written; nothing was changed"); }
    }

    static string Summary(AgentsChange c) => string.Join(", ", new[]
    {
        c.Enabled is { } e ? $"agents {On(e)}" : null,
        c.Launch is { } l ? $"agent launch {On(l)}" : null,
        c.EndWhenIdle is { } w ? $"end when idle {On(w)}" : null,
        c.AllowAllLaunch is { } a ? $"allow-all launch {On(a)}" : null,
        c.ChiefRoleNamed ? c.ChiefRole is { } r ? $"chief role {r}" : "no chief role" : null,
    }.OfType<string>());

    static string On(bool on) => on ? "on" : "off";
}
