namespace AgentBridge.Protocol;

// Why the target's host last refused to type a relay message (the roster's deliveryRefused.code): a closed set, compared
// ordinally, never any screen or message text.
public static class DeliveryRefusedCodes
{
    public const string Screen = "screen";     // the screen could not be read
    public const string NoBox = "noBox";       // no input box found on it
    public const string Occupied = "occupied"; // the box holds characters, a suggestion that cannot be told from a draft included
    public const string NotReady = "notReady"; // a box that is not safe to type into (footer, shell or vim mode)
    public const string Held = "held";         // an earlier relay message still holds the session's queue slot
    public const string Unknown = "unknown";   // refused for the box, with no finer reason

    public static bool IsKnown(string? code) => code is Screen or NoBox or Occupied or NotReady or Held or Unknown;
}
