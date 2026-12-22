using System.Text.Json;
using AgentBridge.Local;

namespace AgentBridge.App.Core;

// Convert to headless (inbox-contract §7.6), in a Copilot session's details: after the person confirms (the view's flyout), the machine
// ends the session's console between turns and resumes it in a keeper with no window; what arrives meanwhile waits in its inbox.
// Ending the console removes the session's card, often before the machine replies: what the reply says, and any recovery it
// asks for, then goes to `gone` (the app's session notice, CardContext.Notice), named by the session's title, not to this card. A reply
// that came first and asks for recovery because the console exited, or may have (the answer was lost), is moved there when the card
// goes (Removed, not a capability's loss), so the card's removal does not take it away. A refusal that left the console alone never is.
public sealed class SessionHeadlessViewModel(Func<Task<JsonElement>> convert, Func<bool> current, Func<string?> machine,
    Func<string>? title = null, Action<string, Tone>? gone = null) : Observable, IDisposable
{
    public const string Capability = "sessions.to-headless";
    public const string Op = "session.to-headless";
    // The host waits up to 30 s for the console to exit, then up to 2 minutes for the keeper to load the session.
    public static readonly TimeSpan Wait = TimeSpan.FromMinutes(3);
    // The machine's refusal codes in the person's words; any other reason is shown as the machine gave it.
    static readonly Dictionary<string, string> Words = new(StringComparer.Ordinal)
    {
        ["in-turn"] = "it is in a turn; try again once it is between turns",
        ["asking"] = "it is asking a question; answer it first",
        ["already-headless"] = "it is already headless",
        ["headless-unavailable"] = "headless sessions are off on that machine",
        ["kill-switch"] = "launching is turned off on that machine",
        ["reply-path-not-ready"] = "Home Assistant's reply path is not set up on that machine",
        ["not-ready"] = "it is not ready for typing yet",
        ["busy"] = "something else is typing into it; try again shortly",
        ["composer-busy"] = "its input box is not empty",
        ["folder-unknown"] = "its folder is not known",
        ["session-ended"] = "it has ended",
        ["other-holder"] = "another Copilot on that machine has it open too; close that one first",
        ["holders-unknown"] = "that machine could not tell whether another Copilot has it open; try again, or convert it at the machine",
    };
    bool pending, disposed, removed;
    // Converted: like the PWA's #converted, the card never offers a second conversion.
    bool converted;
    // A result that asks for recovery after its console exited, said only on this card so far.
    (string Text, Tone Tone)? unsaid;
    string statusText = "";
    Tone statusTone;
    public string MachineName => machine() ?? "this machine";
    public string Confirmation => $"The session's console on {MachineName} closes between turns, and the session goes on there with no window. Messages for it go to its inbox.";
    public bool CanPress => !disposed && !pending && !converted && current();
    public string StatusText { get => statusText; private set { Set(ref statusText, value); Say(); } }
    public Tone StatusTone { get => statusTone; private set => Set(ref statusTone, value); }
    public string Announcement { get; private set; } = "";
    public bool AnnouncementUrgent { get; private set; }
    public void Refresh() => Raise(nameof(CanPress));

    void Say()
    {
        AnnouncementUrgent = StatusTone == Tone.Bad;
        Raise(nameof(AnnouncementUrgent));
        Announcement = "";
        Raise(nameof(Announcement));
        Announcement = StatusText;
        Raise(nameof(Announcement));
    }

    // Called once the person confirmed.
    public async Task<string> PressAsync()
    {
        if (pending || converted) { return StatusText; }
        if (!CanPress) { StatusTone = Tone.Bad; return StatusText = "Not converted: the session is no longer current or connected."; }
        pending = true;
        unsaid = null;
        var exited = false;
        StatusTone = Tone.Progress;
        StatusText = $"Converting on {MachineName}...";
        Refresh();
        try
        {
            var result = await convert();
            var outcome = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
            var reason = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            converted = outcome == "converted";
            StatusTone = converted ? Tone.Ok : Tone.Warn;
            exited = outcome != "converted" && reason?.StartsWith("its console exited", StringComparison.Ordinal) == true;
            StatusText = outcome == "converted" ? $"Converted to headless on {MachineName}."
                : $"Not converted: {(reason is null ? "the machine refused" : Words.GetValueOrDefault(reason, reason))}.";
        }
        catch (Exception e) when (e is TimeoutException or IOException or OperationCanceledException or ObjectDisposedException)
        { StatusTone = Tone.Warn; StatusText = $"Not confirmed: {e.Message}; look at the session on {MachineName}."; exited = true; }
        catch (Exception e) when (e is HostErrorException or InvalidOperationException or JsonException)
        { StatusTone = Tone.Bad; StatusText = $"Not converted: {e.Message}"; }
        finally { pending = false; Refresh(); }
        if (removed) { Spill((StatusText, StatusTone)); } else if (!disposed && exited) { unsaid = (StatusText, StatusTone); }
        return StatusText;
    }

    void Spill((string Text, Tone Tone) said) => gone?.Invoke($"{title?.Invoke() ?? "The session"}: {said.Text}", said.Tone);

    // The card was removed: whatever its press says from now on, and a recovery it said only here, go to the notice.
    public void Removed()
    {
        if (!disposed && unsaid is { } said) { Spill(said); }
        removed = true;
        Dispose();
    }

    // Also when the capability went and the card stays: nothing more is said anywhere.
    public void Dispose() { disposed = true; unsaid = null; Refresh(); }
}
