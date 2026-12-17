using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core.Intake;
using AgentBridge.Host.Lite;
using AgentBridge.Host.Migration;

namespace AgentBridge.Host;

// #5883: a fresh install starts with lane delivery on. Before serve first makes the profile's device key, a profile with
// no config.json and nothing an earlier install leaves behind gets one with agentMessaging scope "same-person" (the explicit
// on the flags beside lane delivery need) and laneDelivery true. An existing install is never written: its stored value stands,
// and an absent key reads on (#6160). Create-only, so a person's file is never replaced; any failure leaves no file.
internal static class FreshInstallConfig
{
    // What a profile that has run, or that migrate adopted, can hold without a config.json.
    static readonly string[] Markers = [HostSettings.FileName, "key.json", "device-key.json", "device-key.dpapi", "account.json", LiteKill.FileName,
        IntakeState.FileName, MigrationRecord.FileName];

    // serve: the default profile is the install; an added profile (--profile) is never seeded.
    internal static bool SeedForServe(string? profile, string folder, Action<string>? log = null) =>
        (profile ?? "default") == "default" && SeedIfFresh(folder, log);

    internal static bool SeedIfFresh(string folder, Action<string>? log = null)
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        var temp = $"{path}.{Environment.ProcessId}.fresh.tmp";
        try
        {
            if (IsUsed(folder)) { return false; }
            using var held = HostConfigFile.Lock(folder);
            if (IsUsed(folder)) { return false; }
            var root = new JsonObject
            {
                ["version"] = HostSettings.Version,
                ["agentMessaging"] = new JsonObject { ["scope"] = "same-person", ["laneDelivery"] = true },
            };
            File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, overwrite: false);
            log?.Invoke("fresh install: agentMessaging.laneDelivery on (docs/host-config.md)");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            log?.Invoke($"fresh install: config not seeded ({e.GetType().Name})");
            return false;
        }
    }

    static bool IsUsed(string folder) => Markers.Any(name => Path.Exists(Path.Combine(folder, name)));
}
