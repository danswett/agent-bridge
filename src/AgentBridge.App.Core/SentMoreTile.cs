namespace AgentBridge.App.Core;

// The "+N" tile of a sent bubble's images (#8391): the images behind it are asked of the host only once it opens,
// and it opens even when the boxes before it show nothing, waiting then for what is behind it.
public sealed class SentMoreTile(IEnumerable<Func<Task?>> behind)
{
    readonly List<Func<Task?>> waiting = [.. behind];
    readonly List<Task> started = [];
    bool opening;

    // Open while something is shown, or while something behind the tile has not yet been asked for or come back;
    // never while an open is still waiting (#8693).
    public bool CanOpen(int shown) => !opening && (shown > 0 || waiting.Count > 0 || started.Any(t => !t.IsCompleted));

    // Starts each image's fetch once; with nothing shown, completes when every one has settled, failed or not.
    // Single-flight: false at once while an earlier open waits, so only that open enlarges (#8693).
    public async Task<bool> OpenAsync(Func<int> shown)
    {
        if (opening) { return false; }
        // One that cannot be asked yet (its host reconnecting, #8392) stays waiting, for the next opening.
        waiting.RemoveAll(start => start() is { } task && Started(task));
        if (shown() == 0 && started.Count > 0)
        {
            opening = true;
            // WhenAny never faults, so a lost image only leaves the gallery shorter.
            try { await Task.WhenAny(Task.WhenAll(started)); }
            finally { opening = false; }
        }

        return true;
    }

    bool Started(Task task) { started.Add(task); return true; }

    // The shared box click (#8718): refused at once while an open waits, before its box is touched, so an unrelated box
    // stays enabled and the waiting +N alone stays disabled; otherwise its box waits disabled while it opens.
    public async Task<bool> ClickAsync(Func<int> shown, Action<bool> enable)
    {
        if (opening) { return false; }
        enable(false);
        return await OpenAsync(shown);
    }
}
