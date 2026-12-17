using AgentBridge.Transport;

namespace AgentBridge.App.Core.Feedback;

// Why the app can or cannot send feedback right now. Only Available opens the dialog with Send.
public enum FeedbackAvailability
{
    Available,
    // The person turned feedback upload off in the app's settings.
    UploadOff,
    // No feedback public key (and key id) is configured: nothing to seal to.
    NoRecipientKey,
    // The app has no relay connection.
    NoRelay,
    // Connected, but the relay says it takes no feedback bundles.
    RelayNotAccepting,
}

// Builds the sender the Send feedback dialog uses, or says why it cannot (#738 S3c). Product's rule:
// when unavailable the dialog is read-only with Send disabled and Text is shown; there is no
// plaintext fallback and no email. Nothing is cached: the relay connection comes and goes, so
// each call looks at the app's settings and relay as they are now.
public sealed class FeedbackSenderFactory(Func<AppPreferences> preferences, Func<RelayClient?> relay, HttpClient http, TimeProvider? clock = null)
{
    // The only words the dialog shows when Availability is not Available.
    public const string UnavailableText = "Sending feedback isn't available right now";

    // The production recipient (docs/feedback-custody.md, the owner's packet of Dec 13): its key id and its X25519 public key
    // (unpadded base64url, 32 bytes). Change both together, never remapping the id to other key material.
    public const string ProductionKeyId = "fb-prod-2026-12";
    public const string ProductionPublicKey = "gxsI2BCS9jpFbI86RY-SUR8J5k1ZJXd0vqjmGajrWVc";

    // The custody gate (docs/feedback-custody.md): on by the owner's ruling of Dec 14 for the beta ("way too overprotective, needs it
    // in days"), which replaces the earlier proof gates. Send and crash-on-next-launch seal to the compiled production key; the matching-key
    // proof is the first live Send the inbox worker opens. A staging override (both settings set) still wins.
    public const bool ProductionCustodyVerified = true;

    public FeedbackAvailability Availability => Evaluate().Availability;

    public bool IsAvailable => Availability == FeedbackAvailability.Available;

    // The sender for the relay as it is now, or null when Availability is not Available.
    public FeedbackSender? TryCreate() => Evaluate().Sender;

    // The settings are a staging override: used only when both are set, otherwise the compiled-in key once its custody is verified.
    static bool Overridden(AppPreferences p) => !string.IsNullOrWhiteSpace(p.FeedbackKeyId) && !string.IsNullOrWhiteSpace(p.FeedbackPublicKey);
    static string? KeyId(AppPreferences p) => Overridden(p) ? p.FeedbackKeyId : Compiled(ProductionKeyId);
    static string? PublicKey(AppPreferences p) => Overridden(p) ? p.FeedbackPublicKey : Compiled(ProductionPublicKey);
    static string? Compiled(string value) => ProductionCustodyVerified ? value : null;

    (FeedbackAvailability Availability, FeedbackSender? Sender) Evaluate()
    {
        var prefs = preferences();
        if (!prefs.FeedbackUpload) { return (FeedbackAvailability.UploadOff, null); }
        if (FeedbackRecipient.TryParse(KeyId(prefs), PublicKey(prefs)) is not { } recipient) { return (FeedbackAvailability.NoRecipientKey, null); }
        if (relay() is not { } client) { return (FeedbackAvailability.NoRelay, null); }
        if (client.FeedbackMaxBytes <= 0) { return (FeedbackAvailability.RelayNotAccepting, null); }
        return (FeedbackAvailability.Available, new FeedbackSender(new RelayFeedbackUplink(client, http), recipient, clock));
    }
}
