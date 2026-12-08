using System.Text.Json;
using AgentBridge.Local;

namespace AgentBridge.App.Core;

public sealed class SessionWindowViewModel(Func<Task<JsonElement>> show, Func<bool> current, Func<string> title, Func<string?> machine) : Observable, IDisposable
{
    public const string Capability = "sessions.window.show";
    public const string Op = "session.window.show";
    bool pending, disposed;
    string statusText = "";
    Tone statusTone;
    public string Title => title();
    public string MachineName => machine() ?? "this machine";
    public bool CanPress => !disposed && !pending && current();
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

    public async Task<string> PressAsync()
    {
        if (pending) { return StatusText; }
        if (!CanPress) { StatusTone = Tone.Bad; return StatusText = "Window not shown: the session is no longer current or connected."; }
        pending = true;
        StatusTone = Tone.Progress;
        StatusText = $"Showing the window on {MachineName}...";
        Refresh();
        try
        {
            var result = await show();
            var outcome = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
            var reason = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            StatusTone = outcome == "shown" ? reason is null ? Tone.Ok : Tone.Warn : Tone.Bad;
            StatusText = outcome == "shown" ? reason ?? $"Window shown on {MachineName}."
                : $"Window not shown: {reason ?? "the machine returned no recognised outcome"}.";
        }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or JsonException)
        { StatusTone = Tone.Bad; StatusText = $"Window not shown: {e.Message}"; }
        finally { pending = false; Refresh(); }
        return StatusText;
    }

    public void Dispose() { disposed = true; Refresh(); }
}
