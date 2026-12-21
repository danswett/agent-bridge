using System.Text.Json;
using AgentBridge.Local;

namespace AgentBridge.App.Core;

// The PWA's Clear input box (#7484) in the app (#6806): the owner frees a lane parked on stale or someone's typing.
public sealed class ClearInputViewModel(Func<string?, Task<JsonElement>> clear, Func<bool> current, Func<string?> machine) : Observable, IDisposable
{
    bool pending, disposed;
    string statusText = "";
    Tone statusTone;
    public string MachineName => machine() ?? "this machine";
    public bool CanPress => !disposed && !pending && current();
    public string StatusText { get => statusText; private set { Set(ref statusText, value); Say(); } }
    public Tone StatusTone { get => statusTone; private set => Set(ref statusTone, value); }
    public string Announcement { get; private set; } = "";
    public bool AnnouncementUrgent { get; private set; }
    public void Refresh() => Raise(nameof(CanPress));

    public static string ConfirmWords(int chars, string machine) =>
        $"This session's input box on {machine} holds {chars} character{(chars == 1 ? "" : "s")} that may be someone's typing. Clearing deletes them; they can't be recovered.";

    void Say()
    {
        AnnouncementUrgent = StatusTone == Tone.Bad;
        Raise(nameof(AnnouncementUrgent));
        Announcement = "";
        Raise(nameof(Announcement));
        Announcement = StatusText;
        Raise(nameof(Announcement));
    }

    string Show(Tone tone, string text) { StatusTone = tone; return StatusText = text; }

    // confirm gets this session's words (its own machine and count) and answers whether the owner chose Clear.
    public async Task<string> PressAsync(Func<string, Task<bool>> confirm)
    {
        if (pending) { return StatusText; }
        if (!CanPress) { return Show(Tone.Bad, "Not cleared: the session is no longer current or connected."); }
        pending = true;
        Refresh();
        try
        {
            Show(Tone.Progress, $"Asking {MachineName}...");
            var result = await clear(null);
            if (Text(result, "outcome") == "confirm" && Text(result, "confirm") is { } digest
                && result.TryGetProperty("chars", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var chars))
            {
                if (!await Confirmed(confirm, ConfirmWords(chars, MachineName))) { return Show(Tone.Ok, "Not cleared."); }
                if (disposed || !current()) { return Show(Tone.Bad, "Not cleared: the session is no longer current or connected."); }
                Show(Tone.Progress, $"Clearing on {MachineName}...");
                result = await clear(digest);
            }
            var reason = Text(result, "reason");
            return Text(result, "outcome") switch
            {
                "cleared" => Show(Tone.Ok, $"Input box cleared on {MachineName}."),
                "empty" => Show(Tone.Ok, "The input box is already empty."),
                "confirm" or "refused" => Show(Tone.Warn, $"Not cleared: {reason ?? "the machine refused"}."),
                _ => Show(Tone.Bad, $"Not confirmed: {reason ?? "the machine returned no recognised outcome"}; the input box may have been cleared."),
            };
        }
        catch (HostErrorException e) { return Show(Tone.Bad, $"Not cleared: {e.Message.TrimEnd('.')}."); }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or JsonException)
        { return Show(Tone.Warn, $"Not confirmed: {e.Message.TrimEnd('.')}; the input box may have been cleared."); }
        finally { pending = false; Refresh(); }
    }

    // A dialog that can't open (another one already is) is Cancel, as RestartDialog does, not an unknown clear.
    static async Task<bool> Confirmed(Func<string, Task<bool>> confirm, string words)
    {
        try { return await confirm(words); }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException) { return false; }
    }

    static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public void Dispose() { disposed = true; Refresh(); }
}
