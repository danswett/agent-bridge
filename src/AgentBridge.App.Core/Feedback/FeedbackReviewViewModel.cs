using AgentBridge.Protocol;

namespace AgentBridge.App.Core.Feedback;

// One line of "What's included" on the review screen.
public sealed record FeedbackReviewRow(string Label, string Summary, bool Optional);

// The review half of the Send feedback dialog (#738 S3a-1): what will be sent, and the choices that
// change it. Every change to the note, screenshot or session-turns option gathers again for a new
// FeedbackRequest and hands the result to the send view model; a gather that finishes after a newer
// request, or after Close, is dropped. Ordinary feedback is never sent from here; the person presses
// Send, which calls FeedbackSendViewModel.SendAsync. A recovery review sends its strict structured
// report once, as soon as it is gathered, unless the person turned automatic crash reports off (#742).
public sealed class FeedbackReviewViewModel : Observable
{
    readonly IFeedbackBundleSource source;
    readonly FeedbackSendViewModel send;
    readonly IUiDispatcher ui;
    readonly PreviousRun? recovery;
    readonly bool autoSend;
    readonly Action<FeedbackBundle>? declined;
    FeedbackBundle? shown;
    readonly object gate = new();
    CancellationTokenSource? running;
    int generation;
    bool closed;
    bool editedWhileSending;
    string note = "";
    byte[]? screenshot;
    bool includeTurns;
    readonly DateTimeOffset reportedAt = DateTimeOffset.Now;
    bool includeAdditional;
    bool rowsExpanded;
    string previewText = "";
    IReadOnlyList<FeedbackReviewRow> rows = Array.Empty<FeedbackReviewRow>();

    // sessionId and sessionTitle name the session whose last turns the option would attach; with no
    // session the option is unavailable.
    public FeedbackReviewViewModel(IFeedbackBundleSource source, FeedbackSendViewModel send, string? sessionId = null, string? sessionTitle = null, IUiDispatcher? ui = null, PreviousRun? recovery = null,
        bool autoSend = true, Action<FeedbackBundle>? declined = null)
    {
        this.source = source;
        this.send = send;
        this.ui = ui ?? InlineDispatcher.Instance;
        this.recovery = recovery;
        this.autoSend = autoSend;
        this.declined = declined;
        SessionId = recovery is null ? sessionId : null;
        SessionTitle = recovery is null ? sessionTitle : null;
        rowsExpanded = recovery is not null;
        send.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(FeedbackSendViewModel.State)) { RegatherAfterSend(); } };
    }

    public string? SessionId { get; }
    public string? SessionTitle { get; }
    public bool HasSession => !string.IsNullOrEmpty(SessionId);
    public string TurnsLabel => $"Include the last turns of \"{SessionTitle ?? SessionId}\"";

    public IReadOnlyList<FeedbackReviewRow> Rows { get => rows; private set => Set(ref rows, value); }
    public string PreviewText { get => previewText; private set => Set(ref previewText, value); }

    // The rows are collapsed until the person opens "What's included".
    public bool RowsExpanded { get => rowsExpanded; set => Set(ref rowsExpanded, value); }

    public string Note
    {
        get => note;
        set { if (note != value) { note = value; Raise(nameof(Note)); Regather(settle: true); } }
    }

    // Typing gathers once the note settles, not per keystroke.
    internal TimeSpan NoteSettle { get; init; } = TimeSpan.FromMilliseconds(400);

    public byte[]? ScreenshotPng
    {
        get => screenshot;
        set { if (!ReferenceEquals(screenshot, value)) { screenshot = value; Raise(nameof(ScreenshotPng)); Regather(); } }
    }

    // Off by default; it names one session and only applies when there is one.
    public bool IncludeSessionTurns
    {
        get => includeTurns;
        set
        {
            if (value && !HasSession) { value = false; }
            if (includeTurns != value) { includeTurns = value; Raise(nameof(IncludeSessionTurns)); Regather(); }
        }
    }

    // "Include additional diagnostic data" (Eng ruling m266): off by default.
    public bool IncludeAdditional
    {
        get => includeAdditional;
        set { if (includeAdditional != value) { includeAdditional = value; Raise(nameof(IncludeAdditional)); Regather(); } }
    }

    public const string AdditionalLabel = "Include additional diagnostic data";
    public static string AdditionalHelp => $"Adds up to {FeedbackLimits.MaxAdditionalLogLines} earlier lines ({FeedbackLimits.MaxAdditionalLogBytes / 1024} KB) of the activity log, masked the same way, recent Windows error reports and event-log entries about the {Product.Name} programs (closed fields only), the last {FeedbackLimits.MaxStateLogLines} lines of the update log, masked the same way, and the host's recent state changes (no names or messages).";

    // First gather, when the dialog opens.
    public void Start() => Regather();

    public void Close()
    {
        CancellationTokenSource? cancel;
        lock (gate)
        {
            if (closed) { return; }
            closed = true;
            generation++;
            cancel = running;
            running = null;
        }
        try { cancel?.Cancel(); } catch (ObjectDisposedException) { }
        // With automatic crash reports off, closing a report the person never sent declines it: it is not offered again (#742).
        var unsent = recovery is not null && !autoSend && send.State == FeedbackSendState.Ready ? shown : null;
        // Closing the recovery dialog must not abandon its automatic upload.
        if (recovery is null || !send.IsSending) { send.Close(); }
        if (unsent is not null) { declined?.Invoke(unsent); }
        PreviewText = "";
    }

    void Regather(bool settle = false)
    {
        FeedbackRequest request;
        CancellationTokenSource cancel;
        CancellationTokenSource? previous;
        int mine;
        lock (gate)
        {
            if (closed) { return; }
            // What is being sent, or was sent, is fixed. An edit during Sending is remembered, so a Cancel or failure gathers again rather than leaving the old bundle sendable.
            if (send.State == FeedbackSendState.Sending) { editedWhileSending = true; return; }
            if (send.State == FeedbackSendState.Sent) { return; }
            editedWhileSending = false;
            mine = ++generation;
            previous = running;
            cancel = running = new CancellationTokenSource();
            request = recovery is not null
                ? new FeedbackRequest { Recovery = new(recovery, "", null, []) }
                : new FeedbackRequest { Note = note, ScreenshotPng = screenshot, SessionTurnsFor = includeTurns ? SessionId : null, ReportedAt = reportedAt, IncludeAdditional = includeAdditional };
        }
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }
        send.BeginGathering();
        PreviewText = "";
        _ = GatherAsync(request, mine, cancel, settle && recovery is null ? NoteSettle : TimeSpan.Zero);
    }

    void RegatherAfterSend()
    {
        if (send.IsClosed || send.State is FeedbackSendState.Sending or FeedbackSendState.Sent) { return; }
        lock (gate) { if (!editedWhileSending) { return; } }
        Regather();
    }

    async Task GatherAsync(FeedbackRequest request, int mine, CancellationTokenSource cancel, TimeSpan settle)
    {
        FeedbackGatherResult? result = null;
        if (settle > TimeSpan.Zero)
        {
            try { await Task.Delay(settle, cancel.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
        try { result = await source.GatherAsync(request, null, cancel.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
        catch { }
        ui.Post(() =>
        {
            lock (gate) { if (closed || generation != mine) { return; } }
            switch (result)
            {
                case FeedbackGatherResult.Ready ready:
                    PreviewText = ready.Bundle.Text;
                    Rows = ready.Bundle.Items.Select(i => new FeedbackReviewRow(i.Label, i.Summary, i.Optional)).ToList();
                    send.Ready(ready.Bundle);
                    shown = ready.Bundle;
                    // The previous run's strict structured report goes without a click (#6741), unless turned off (#742).
                    if (recovery is not null && autoSend) { _ = send.SendAsync(); }
                    break;
                case FeedbackGatherResult.Refused refused:
                    PreviewText = "";
                    Rows = Array.Empty<FeedbackReviewRow>();
                    send.GatherRefused(refused.Reason);
                    break;
                default:
                    PreviewText = "";
                    Rows = Array.Empty<FeedbackReviewRow>();
                    send.GatherFailed();
                    break;
            }
        });
    }
}
