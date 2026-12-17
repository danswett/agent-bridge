namespace AgentBridge.Host.Delivery.Launch;

// What a launch's prompt says first when messageDelivery.mailbox covers it (#5942, docs/design/doorbell-mailbox-delivery.md
// section 5 "Proven reader"): the session's own id, the one inbox read to run at start, and that the owner section is its user's
// own words. One line, as every launch prompt is (LaunchProtocol.Flatten). The words live in Host.Core's InboxLaunchPrompt, so
// SessionDrivers can take the line off again when it matches the launch's own prompt.
public static class FleetInboxPrompt
{
    public static string For(string sessionId, string profile, string prompt) =>
        AgentBridge.Host.Core.InboxLaunchPrompt.For(sessionId, profile, prompt);
}