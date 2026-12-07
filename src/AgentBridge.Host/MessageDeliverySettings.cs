using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// config.json's messageDelivery section (docs/host-config.md; doorbell + mailbox design, section 5):
//
//   mailbox  which Copilot CLI sessions may have messages put in their mailbox behind a doorbell (MailboxRouting):
//            "off" (the default) mailboxes none, "fleet" only fleet-launched sessions, "all" every Copilot CLI
//            session. Only `config set messageDelivery.mailbox` at the machine sets it (refused inside an agent session).
//
// A value this build does not have, a section that is not an object or a key it does not know is read as off, and said so.
public sealed record MessageDeliverySettings
{
    public const string Off = "off", Fleet = "fleet", All = "all";

    public static readonly MessageDeliverySettings Default = new();

    public string Mailbox { get; init; } = Off;

    public static (MessageDeliverySettings Settings, IReadOnlyList<string> Problems) Read(JsonElement? section)
    {
        var problems = new List<string>();
        if (section is not { } s || s.ValueKind == JsonValueKind.Null) { return (Default, problems); }
        if (s.ValueKind != JsonValueKind.Object)
        {
            problems.Add("messageDelivery is not an object, so messageDelivery.mailbox is off");
            return (Default, problems);
        }
        problems.AddRange(s.EnumerateObject().Where(p => p.Name != "mailbox")
            .Select(p => $"messageDelivery.{Limits.KeepStart(p.Name, 40)} is not a setting, so messageDelivery.mailbox is off"));
        if (!s.TryGetProperty("mailbox", out var mailbox) || mailbox.ValueKind == JsonValueKind.Null) { return (Default, problems); }
        if (mailbox.ValueKind != JsonValueKind.String || mailbox.GetString() is not (Off or Fleet or All))
        {
            problems.Add("messageDelivery.mailbox is not \"off\", \"fleet\" or \"all\", the modes this host has, so it is off");
            return (Default, problems);
        }
        return (problems.Count == 0 ? new MessageDeliverySettings { Mailbox = mailbox.GetString()! } : Default, problems);
    }
}