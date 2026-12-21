using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.App.Core;

// Settings > Agents on every host (Phase 1, #6382), as the PWA's: the person's agent switches, the Chief's role and, optionally, the
// role catalog, set on every machine the app reaches in one press. This machine through its host's person-only host.agents.switches;
// each other machine with a manage.agents.set press this app signs for the key its channel proved. Each row is that machine's own
// answer, never what was sent: done, already set, or not set and why.
public sealed class AgentSwitchesModel
{
    public const int MaxRoles = 48 * 1024;
    // Every machine the app shows: its name, whether it is this one, its host connection and whether that is connected now.
    public Func<IEnumerable<(string Name, string Key, bool IsLocal, HostConnection Host, bool Live)>> Hosts { get; set; } = () => [];
    // The press for another machine, signed for its key and device id; null when it cannot be signed now.
    public Func<byte[]?, string, JsonElement, string, SignedCommand?> Sign { get; set; } = (_, _, _, _) => null;
    public string? Notice { get; private set; }
    public IReadOnlyList<string> Rows { get; private set; } = [];
    public bool Working { get; private set; }

    // The signed args: every switch named, the role removed when empty, and the catalog's hash when one is sent beside them.
    public static (JsonElement Args, string? Roles) Press(bool enabled, bool launch, bool allowAllLaunch, bool endWhenIdle, string? chiefRole, string? roles)
    {
        var role = chiefRole?.Trim() ?? "";
        if (role.Length > 0 && !LaunchProtocol.IsRole(role)) { throw new ArgumentException("a role is letters, digits and hyphens, up to 64"); }
        var args = new JsonObject
        {
            ["enabled"] = enabled, ["launch"] = launch, ["allowAllLaunch"] = allowAllLaunch, ["endWhenIdle"] = endWhenIdle,
            ["chiefRole"] = role.Length > 0 ? role : null,
        };
        var catalog = roles?.Trim();
        if (string.IsNullOrEmpty(catalog)) { return (JsonSerializer.SerializeToElement(args), null); }
        if (catalog.Length > MaxRoles) { throw new ArgumentException($"the role catalog is over {MaxRoles} characters"); }
        try
        {
            using var doc = JsonDocument.Parse(catalog);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { throw new ArgumentException("the role catalog is an object of roles"); }
        }
        catch (JsonException) { throw new ArgumentException("the role catalog is not valid JSON"); }
        args["rolesSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(catalog)));
        return (JsonSerializer.SerializeToElement(args), catalog);
    }

    public async Task SetAsync(bool enabled, bool launch, bool allowAllLaunch, bool endWhenIdle, string? chiefRole, string? roles)
    {
        if (Working) { return; }
        Notice = null;
        JsonElement args;
        string? catalog;
        try { (args, catalog) = Press(enabled, launch, allowAllLaunch, endWhenIdle, chiefRole, roles); }
        catch (ArgumentException e) { Notice = e.Message; return; }
        Working = true;
        try
        {
            var targets = Hosts().Where(h => h.Live).ToList();
            var lines = await Task.WhenAll(targets.Select(async h => $"{h.Name}: {await OneAsync(h.IsLocal, h.Key, h.Host, args, catalog)}"));
            Rows = lines;
            Notice = targets.Count == 0 ? "No machine is connected." : null;
        }
        finally { Working = false; }
    }

    async Task<string> OneAsync(bool local, string key, HostConnection host, JsonElement args, string? catalog)
    {
        try
        {
            JsonElement reply;
            if (local) { reply = await host.CallAsync(HostOps.AgentSwitches, new { args, roles = catalog }); }
            else
            {
                if (!host.Can(ManageProtocol.AgentsCapability)) { return "Not set: it does not take this (an older host, agents.restrictions on, or a problem in its agent settings)"; }
                if (Sign(host.PeerKey, key, args, Guid.NewGuid().ToString("D")) is not { } command) { return "Not set: not connected to it"; }
                reply = await host.CallAsync(ManageProtocol.AgentsSet, new { command, roles = catalog });
            }
            return Line(reply);
        }
        // Whatever one machine's call throws (too large a message for the channel, a dropped link, a refusal) is that machine's row,
        // never an exception out of the button's handler.
        catch (Exception e) when (e is not OutOfMemoryException)
        { return $"Not set: {(e is MessageTooLargeException ? "the role catalog is too large to send" : e.Message)}"; }
    }

    // A reply this app cannot read is a failure, never done.
    public static string Line(JsonElement reply)
    {
        string? Text(string name) => reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var why = Text("detail") ?? Text("reason");
        return Text("outcome") switch
        {
            "done" => why is null ? "Set" : $"Set: {why}",
            "unchanged" => "Already set",
            _ => why is null ? "Not set" : $"Not set: {why}",
        };
    }
}
