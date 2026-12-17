using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// config.json's messageDelivery section (docs/host-config.md; doorbell + mailbox design, section 5):
//
//   mailbox  which Copilot CLI sessions may have messages put in their mailbox behind a doorbell (MailboxRouting):
//            "off" mailboxes none, "fleet" only fleet-launched sessions, "all" (the default, #6344, so a release
//            update alone turns the doorbell on) every Copilot CLI session. Only `config set messageDelivery.mailbox`
//            at the machine sets it (refused inside an agent session).
//   ttlMinutes  the most an unread agent fyi notice (30 minutes by MessageRetention) waits in a mailbox before it expires:
//            a whole number of minutes from 1 to 10080 (7 days), default 60. Reliable words never expire (#6415). Set the same way.
//
// A value this build does not have, a section that is not an object or a key it does not know is read as off
// (and the TTL as 60), and said so: a section the host cannot read may have said off, so it never falls back to all.
public sealed record MessageDeliverySettings
{
    public const string Off = "off", Fleet = "fleet", All = "all";

    public static readonly MessageDeliverySettings Default = new();

    // What a section with a problem, or a config.json the host cannot trust, reads as.
    public static readonly MessageDeliverySettings Closed = new() { Mailbox = Off };

    public string Mailbox { get; init; } = All;

    // The mailbox keeps a closed message's blob for 7 days, so no unread message may outlive that.
    public const int MaxTtlMinutes = 7 * 24 * 60;

    public int TtlMinutes { get; init; } = 60;

    public static (MessageDeliverySettings Settings, IReadOnlyList<string> Problems) Read(JsonElement? section)
    {
        var problems = new List<string>();
        if (section is not { } s || s.ValueKind == JsonValueKind.Null) { return (Default, problems); }
        if (s.ValueKind != JsonValueKind.Object)
        {
            problems.Add("messageDelivery is not an object, so messageDelivery.mailbox is off");
            return (Closed, problems);
        }
        problems.AddRange(s.EnumerateObject().Where(p => p.Name is not ("mailbox" or "ttlMinutes"))
            .Select(p => $"messageDelivery.{Limits.KeepStart(p.Name, 40)} is not a setting, so messageDelivery.mailbox is off"));
        var read = Default;
        if (s.TryGetProperty("ttlMinutes", out var ttl) && ttl.ValueKind != JsonValueKind.Null)
        {
            if (ttl.ValueKind != JsonValueKind.Number || !ttl.TryGetInt32(out var minutes) || minutes is < 1 or > MaxTtlMinutes)
            { problems.Add($"messageDelivery.ttlMinutes is not a whole number of minutes from 1 to {MaxTtlMinutes}, so messageDelivery.mailbox is off"); }
            else { read = read with { TtlMinutes = minutes }; }
        }
        if (s.TryGetProperty("mailbox", out var mailbox) && mailbox.ValueKind != JsonValueKind.Null)
        {
            if (mailbox.ValueKind != JsonValueKind.String || mailbox.GetString() is not (Off or Fleet or All))
            { problems.Add("messageDelivery.mailbox is not \"off\", \"fleet\" or \"all\", the modes this host has, so it is off"); }
            else { read = read with { Mailbox = mailbox.GetString()! }; }
        }
        return (problems.Count == 0 ? read : Closed, problems);
    }
}