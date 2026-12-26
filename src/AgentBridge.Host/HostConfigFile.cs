using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Writing the person's choices into the profile's config.json (HostSettings reads it), and
// the machine's name, which the app sets. Everything else in the file is kept as it is: the
// file is the person's, and other settings live beside these.
public static class HostConfigFile
{
    public const int MaxName = 64;

    // File sharing, unlike a session-local named mutex, also fences writers in other Windows sessions.
    internal static FileStream Lock(string folder) =>
        AgentAuditLog.Lock(Path.Combine(Path.GetFullPath(folder), HostSettings.FileName));

    // The name this machine is shown by, if one was chosen. Unreadable or absent is none.
    public static string? ReadName(string folder)
    {
        try
        {
            var path = Path.Combine(folder, HostSettings.FileName);
            if (!File.Exists(path)) { return null; }
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                ? CleanName(n.GetString())
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    // Trimmed, control characters gone, at most MaxName bytes; null if nothing is left.
    public static string? CleanName(string? name)
    {
        if (name is null) { return null; }
        var clean = new string([.. name.Where(c => !char.IsControl(c))]).Trim();
        if (clean.Length == 0) { return null; }
        while (Encoding.UTF8.GetByteCount(clean) > MaxName) { clean = clean[..^(char.IsLowSurrogate(clean[^1]) && clean.Length > 1 ? 2 : 1)]; }
        return clean.TrimEnd();
    }

    // Sets permissions.remoteApproval and phoneSignIn, launch.remoteFolderTrust(Devices) and copilotAuth, devBox.keepAwake and name (an
    // empty name removes it). A file that is not valid JSON is left alone and the change refused, rather than
    // replaced by one that has lost whatever the person meant it to say. check, if given, sees the
    // text about to be written and throws to refuse it, leaving the file as it was.
    public static void Patch(string folder, bool? remoteApproval, string? name, bool? remoteFolderTrust = null, IReadOnlyList<string>? remoteFolderTrustDevices = null,
        bool? devBoxKeepAwake = null, Action<string, string>? check = null, bool? phoneSignIn = null, string? fleetLaunchRule = null, string? agentMessagingScope = null,
        FleetRoleLaunchPolicy? fleetRoleLaunch = null, JsonNode? fleetRoles = null, Action<string?>? remoteSetOwnAccount = null, string? copilotAuth = null)
    {
        if (copilotAuth is not (null or "auto" or "pat" or "cli")) { throw new ArgumentException("launch.copilotAuth must be auto, pat or cli"); }
        if (fleetLaunchRule is not (null or "on" or "off")) { throw new ArgumentException("fleetNames.launchRule must be on or off"); }
        if (agentMessagingScope is not (null or "same-person" or "off")) { throw new ArgumentException("agentMessaging.scope must be same-person or off"); }
        using var held = Lock(folder);
        var path = Path.Combine(folder, HostSettings.FileName);
        JsonObject root;
        string? original = null;
        string? remoteWas = null;
        var remoteChanged = false;
        if (File.Exists(path))
        {
            try
            {
                original = File.ReadAllText(path);
                root = JsonNode.Parse(original, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                    ?? throw new InvalidOperationException($"{path} is not a JSON object; fix it by hand first");
            }
            catch (JsonException e) { throw new InvalidOperationException($"{path} is not valid JSON ({e.Message}); fix it by hand first"); }
        }
        else { root = new JsonObject { ["version"] = HostSettings.Version }; }
        // A newer schema is not this host's to edit: it reads that file as all off anyway.
        if (root["version"] is JsonValue v && v.TryGetValue<int>(out var version) && version > HostSettings.Version)
        {
            throw new InvalidOperationException($"{path} is version {version}, written by a newer {Product.Name}; update this one first");
        }
        if (remoteApproval is not null || phoneSignIn is not null)
        {
            if (root["permissions"] is not JsonObject permissions)
            {
                if (root["permissions"] is not null) { throw new InvalidOperationException($"permissions in {path} is not an object; fix it by hand first"); }
                root["permissions"] = permissions = [];
            }
            if (remoteApproval is { } approve) { permissions["remoteApproval"] = approve; }
            if (phoneSignIn is { } phone) { permissions["phoneSignIn"] = phone; }
        }
        if (remoteFolderTrust is not null || remoteFolderTrustDevices is not null || copilotAuth is not null)
        {
            if (root["launch"] is not JsonObject launch)
            {
                if (root["launch"] is not null) { throw new InvalidOperationException($"launch in {path} is not an object; fix it by hand first"); }
                root["launch"] = launch = [];
            }
            if (remoteFolderTrust is { } trust) { launch["remoteFolderTrust"] = trust; }
            if (remoteFolderTrustDevices is { } devices) { launch["remoteFolderTrustDevices"] = new JsonArray([.. devices.Select(d => (JsonNode)JsonValue.Create(d))]); }
            // #8887 review: a broken saved choice is refused, not overwritten by the one being made.
            if (copilotAuth is not null && launch.TryGetPropertyValue("copilotAuth", out var was) && !(was is JsonValue wv && wv.TryGetValue<string>(out var ws) && ws is "auto" or "pat" or "cli"))
            {
                throw new InvalidOperationException($"launch.copilotAuth in {path} is not auto, pat or cli; fix it by hand first");
            }
            if (copilotAuth is not null) { launch["copilotAuth"] = copilotAuth; }
        }
        if (devBoxKeepAwake is { } keepAwake)
        {
            if (root["devBox"] is not JsonObject devBox)
            {
                if (root["devBox"] is not null) { throw new InvalidOperationException($"devBox in {path} is not an object; fix it by hand first"); }
                root["devBox"] = devBox = [];
            }
            devBox["keepAwake"] = keepAwake;
        }
        if (fleetLaunchRule is not null)
        {
            if (root["fleetNames"] is not JsonObject fleetNames)
            {
                if (root.ContainsKey("fleetNames")) { throw new InvalidOperationException($"fleetNames in {path} is not an object; fix it by hand first"); }
                root["fleetNames"] = fleetNames = [];
            }
            fleetNames["launchRule"] = fleetLaunchRule;
        }
        if (agentMessagingScope is not null)
        {
            if (root["agentMessaging"] is not JsonObject messaging)
            {
                if (root.ContainsKey("agentMessaging")) { throw new InvalidOperationException($"agentMessaging in {path} is not an object; fix it by hand first"); }
                root["agentMessaging"] = messaging = [];
            }
            messaging["scope"] = agentMessagingScope;
            // Owner ruling Dec 12 17:0x PT: the person turning messaging on in the app also sets remote own-account, which clears a
            // recorded kill. This path is the local app's only (HostControl); agents, the CLI's agent sessions and relay callers never reach it.
            // remoteSetOwnAccount hears what remote was, read under this lease, once the write that changed it has committed.
            if (agentMessagingScope == "same-person")
            {
                remoteWas = messaging["remote"] is JsonValue r && r.TryGetValue<string>(out var was) ? was : null;
                remoteChanged = remoteWas != "own-account";
                messaging["remote"] = "own-account";
            }
        }
        if (name is not null)
        {
            if (CleanName(name) is { } n) { root["name"] = n; }
            else { root.Remove("name"); }
        }
        if (fleetRoleLaunch is not null)
        {
            // Checked again under the lease: another writer may have saved an invalid policy after the
            // caller read the file, and replacing it would turn that refusal into a success.
            if (original is not null && HostSettings.Parse(original, path) is var (saved, problem) && (problem is not null || saved.AgentsProblems.Count != 0))
            { throw new InvalidOperationException("refused: fix the host configuration before changing role launch settings"); }
            if (root["agents"] is not JsonObject agents)
            {
                if (root.ContainsKey("agents")) { throw new InvalidOperationException("refused: agents must be an object"); }
                root["agents"] = agents = [];
            }
            agents["fleetRoleLaunch"] = JsonSerializer.SerializeToNode(fleetRoleLaunch, ProtocolJson.Options);
        }
        if (fleetRoles is not null)
        {
            if (root["fleet"] is not JsonObject fleet)
            {
                if (root.ContainsKey("fleet")) { throw new InvalidOperationException($"fleet in {path} is not an object; fix it by hand first"); }
                root["fleet"] = fleet = [];
            }
            fleet["roles"] = fleetRoles;
        }
        // Written beside and moved over, so a crash mid-write never leaves half a file.
        var text = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        check?.Invoke(path, text);
        var temp = path + ".tmp";
        DurableText.Replace(temp, path, text);
        if (remoteChanged) { remoteSetOwnAccount?.Invoke(remoteWas); }
    }
}
