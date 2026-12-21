using AgentBridge.Local;
using System.Text.Json;

namespace AgentBridge.App.Core;

public enum FleetNameDuplicateStatus { Unknown, Present, Absent }

public sealed class FleetNameViewModel(Func<string, Task<FleetNameDuplicateStatus>> save, Func<bool> eligible) : Observable, IDisposable
{
    bool pending, disposed;
    string name = "", statusText = "";
    FleetNameDuplicateStatus? savedDuplicateStatus;
    Tone statusTone;
    public string Disclosure => "The relay sees this label. Choose a public-safe label, such as a role name. Do not include private task details, account names, email addresses, repository names or paths. Blank clears the label.";
    public string Name
    {
        get => name;
        set
        {
            if (!Set(ref name, value)) { return; }
            SavedDuplicateStatus = null;
            StatusText = "";
        }
    }
    public bool CanSave => !disposed && !pending && eligible();
    // A label typed and not saved (#7004): a quit would lose it.
    public bool HasDraft => name.Length > 0 && savedDuplicateStatus is null;
    public FleetNameDuplicateStatus? SavedDuplicateStatus { get => savedDuplicateStatus; private set => Set(ref savedDuplicateStatus, value); }
    public string StatusText { get => statusText; private set => Set(ref statusText, value); }
    public Tone StatusTone { get => statusTone; private set => Set(ref statusTone, value); }
    public void Refresh() => Raise(nameof(CanSave));

    public async Task SaveAsync()
    {
        if (pending) { return; }
        SavedDuplicateStatus = null;
        if (!CanSave)
        {
            StatusTone = Tone.Bad;
            StatusText = "Label not saved: only a current, connected local person session can enroll.";
            return;
        }
        var requested = Name.Trim();
        pending = true;
        StatusTone = Tone.Progress;
        StatusText = "Saving label...";
        Refresh();
        try
        {
            var result = await save(requested);
            if (disposed) { return; }
            SavedDuplicateStatus = result;
            StatusTone = result == FleetNameDuplicateStatus.Absent ? Tone.Ok : Tone.Warn;
            StatusText = (requested.Length == 0 ? "Label cleared. " : "Saved label. ") + (result switch
            {
                FleetNameDuplicateStatus.Present => "Another live session uses this label; lookup may refuse or select a newer session.",
                FleetNameDuplicateStatus.Absent => "No duplicate was found in the checked view.",
                _ => "Duplicate status is unknown; the host could not confirm whether another live session uses this label.",
            });
        }
        catch (Exception e) when (e is IOException or HostErrorException or HostRestartedException or TimeoutException
            or OperationCanceledException or ObjectDisposedException or InvalidOperationException or JsonException)
        {
            StatusTone = Tone.Bad;
            StatusText = $"Label not saved: {e.Message}";
        }
        finally { pending = false; Refresh(); }
    }

    public void Dispose() { disposed = true; Refresh(); }
}
