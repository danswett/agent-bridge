using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public static class AuditArchiveCommand
{
    public static int Run(IReadOnlyList<string> args, string profileRoot, TextWriter output, TextWriter error)
    {
        var profile = "default";
        if (args.Count != 2 && (args.Count != 4 || args[2] != "--profile"
            || !Identity.IsValidProfile(args[3])))
        {
            error.WriteLine("usage: agent-bridge-host audit archive [--profile <name>]");
            return 2;
        }
        if (args.Count == 4) { profile = args[3]; }
        try
        {
            var folder = Path.Combine(profileRoot, profile);
            // The stop index is MACed with the device key: use an existing one, never provision one just to archive.
            using var key = File.Exists(Path.Combine(folder, "key.json")) || DeviceKeys.Exists(folder)
                ? Identity.Load(profile, root: profileRoot).Key : null;
            var count = new AgentAuditLog(folder, log: error.WriteLine) { DeviceKey = key }.Archive(DateTimeOffset.UtcNow);
            output.WriteLine($"Archived {count} audit files.");
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            error.WriteLine("audit archive: refused; audit evidence could not be verified or archiving could not be completed.");
            return 1;
        }
    }
}
