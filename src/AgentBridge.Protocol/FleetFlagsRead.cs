namespace AgentBridge.Protocol;

// hello's machine.fleetFlags (#6873, docs/design/fleet-flags.md): what this host's own fleet flags read says now, as it enforces it.
// State: "set" (a valid record), "unset" (none ever: no restriction) or "unreadable" (both off until a valid record is written).
// A client shows a switch on only when the state is set or unset and the switch says "on"; anything else, unknown included, is off.
public sealed record FleetFlagsRead(string State, long Version, string Messaging, string Relay, string? Origin = null)
{
    public const string SetOp = "fleet.flags.set";
    bool Valid => State is "set" or "unset";
    [System.Text.Json.Serialization.JsonIgnore] public bool MessagingOn => Valid && Messaging == "on";
    [System.Text.Json.Serialization.JsonIgnore] public bool RelayOn => Valid && Relay == "on";
}
