using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentBridge.Host;

// The retired Home Assistant connector (#7684): serve removes its config.json section and its stored token once, before the settings
// are read, and says so in one fixed line that carries no value from either. A config.json that is absent, unreadable or not an object
// is left as it is, for the settings to report; nothing to remove is a no-op that says nothing.
public static class RetiredConnector
{
    public const string Section = "homeAssistant";
    public const string Removed = "removed what was left of the retired Home Assistant connector: its config.json section and stored token, where present";
    public const string Failed = "the retired Home Assistant connector's config.json section or stored token could not be removed; the next start tries again";
    // The token's files, as the connector kept them: DPAPI on Windows, an owner-only file elsewhere.
    static readonly string[] TokenFiles = ["ha-token.dpapi", "ha-token"];

    public static bool Migrate(string folder, Action<string> log)
    {
        // The token first, so a config.json held or unwritable never keeps it.
        var removed = false;
        try
        {
            foreach (var path in TokenFiles.Select(name => Path.Combine(folder, name)).Where(File.Exists))
            {
                File.Delete(path);
                removed = true;
            }
            removed |= RemoveSection(Path.Combine(folder, HostSettings.FileName));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log(Failed);
            return false;
        }
        if (removed) { log(Removed); }
        return removed;
    }

    // Under the config lock ConfigCommands and HostConfigFile hold, so a change written meanwhile is never lost.
    static bool RemoveSection(string path)
    {
        if (!File.Exists(path)) { return false; }
        using var held = HostConfigFile.Lock(Path.GetDirectoryName(path)!);
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        try
        {
            // A JsonObject builds its dictionary on first use, so a repeated key throws at Remove, not at Parse.
            if (JsonNode.Parse(text, documentOptions: HostSettings.Options) is not JsonObject root || !root.Remove(Section)) { return false; }
            return Write(path, root);
        }
        // InvalidOperationException: a value the DOM cannot write back (an unpaired surrogate), which Load reads.
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return false; }
    }

    static bool Write(string path, JsonObject root)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".{HostSettings.FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, root.ToJsonString(ConfigCommands.Pretty) + Environment.NewLine);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
        return true;
    }
}
