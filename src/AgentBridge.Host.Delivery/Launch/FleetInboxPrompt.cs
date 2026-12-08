namespace AgentBridge.Host.Delivery.Launch;

// What a fleet launch's prompt says first when messageDelivery.mailbox covers it (#5942, docs/design/doorbell-mailbox-delivery.md
// section 5 "Proven reader"): the session's own id, the one inbox read to run at start, and that the owner section is its user's
// own words. One line, as every launch prompt is (LaunchProtocol.Flatten).
public static class FleetInboxPrompt
{
    // inbox read reaches the "default" profile's host unless told otherwise, so a host serving a named profile names it.
    public static string For(string sessionId, string profile, string prompt) =>
        $"Your agent-bridge session id is {sessionId}. Run `agent-bridge-host inbox read --session-id {sessionId}{(profile == "default" ? "" : $" --profile {profile}")}` "
        + $"once now, and later run the command any [ab:inbox ...] line gives you; in what it prints, the owner section carries your user's own words. {prompt}";
}
