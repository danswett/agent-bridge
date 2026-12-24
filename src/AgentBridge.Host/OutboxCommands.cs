using System.Globalization;
using System.Text.Json;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// #9847: what the sender outbox holds, read-only (message-delivery.md "Sender custody"). It never creates a folder, starts a host
// or releases an item; held, bytes and the caps say how near custodyFull is, and archived/abandoned count the aged-out items.
public static class OutboxCommands
{
    public const string Usage = "agent-bridge-host outbox status [--json] [--profile <name>]";

    public static int Run(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error) =>
        Run(args, root, output, error, DateTimeOffset.UtcNow);

    internal static int Run(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error, DateTimeOffset now)
    {
        var json = false;
        string? profile = null;
        var valid = args.Count >= 2 && args[0] == "outbox" && args[1] == "status";
        for (var i = 2; valid && i < args.Count; i++)
        {
            if (args[i] == "--json" && !json) { json = true; }
            else if (args[i] == "--profile" && profile is null && i + 1 < args.Count) { profile = args[++i]; }
            else { valid = false; }
        }
        profile ??= "default";
        if (!valid || !Identity.IsValidProfile(profile))
        {
            error.WriteLine("usage: " + Usage);
            return 2;
        }
        var s = LiteSenderOutbox.Survey(Path.Combine(root, profile), now);
        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                s.Held, s.Bytes, s.Unreadable, s.Archived, s.Abandoned, OldestSeconds = s.Oldest is { } o ? (long?)o.TotalSeconds : null,
                s.MaxItems, s.MaxBytes, Full = s.Held >= s.MaxItems || s.Bytes >= s.MaxBytes,
            }, ProtocolJson.Options));
            return 0;
        }
        var mb = (double b) => (b / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture);
        output.WriteLine($"Held: {s.Held}/{s.MaxItems} items, {mb(s.Bytes)}/{mb(s.MaxBytes)} MB"
            + (s.Held >= s.MaxItems || s.Bytes >= s.MaxBytes ? " (full: cross-machine sends are refused)" : ""));
        output.WriteLine($"Unreadable: {s.Unreadable}");
        output.WriteLine($"Archived: {s.Archived} ({s.Abandoned} abandoned)");
        output.WriteLine("Oldest held: " + (s.Oldest is { } age ? $"{(int)age.TotalHours}h {age.Minutes}m" : "none"));
        return 0;
    }
}
