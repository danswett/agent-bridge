using System.Collections.ObjectModel;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// What every card shares: who answers, the host's capabilities, where folds are kept.
public sealed class CardContext
{
    public required Deliveries Deliveries { get; init; }
    public required FoldStore Folds { get; init; }
    public required Func<IReadOnlyList<string>> Capabilities { get; init; }
    public Func<string?> MachineName { get; init; } = () => null;
    // Whether a card names its machine: once the app shows more than one.
    public Func<bool> ShowMachine { get; init; } = () => false;
    // The name the app shows for a machine, by its relay device id or a unique start of it (an agent's message names
    // its sender's machine by id); null for one it does not know.
    public Func<string, string?> MachineNameOf { get; init; } = _ => null;
    public Func<string?> ReadOnlyWhy { get; init; } = () => null;
    public Func<bool> ShowDetail { get; init; } = () => true;
    public Func<bool> ReturnSends { get; init; } = () => false;
    public HostConnection? Host { get; init; }
    internal EnrollmentOrigin EnrollmentOrigin { get; set; }
    public IImageShrinker? Shrinker { get; init; }
    // Another machine's: the relay's blob store, and that machine's relay device id, for files over
    // 256 KiB (sessions.attach.blob). Null for this machine, whose pipe takes them.
    public IBlobStore? Blobs { get; init; }
    public string? BlobsFor { get; init; }
    // The machine's key, which names what its host made for this device (sent-image thumbnails).
    public string MachineKey { get; init; } = "";
    public Func<string, Task<Session?>>? FetchDetail { get; init; }
    // session.get { id, agent }: one delegate in full (Attribution.FetchDelegateAsync); null once
    // it has gone. Throws as the connection does.
    public Func<string, string, Task<Subagent?>>? FetchDelegate { get; init; }
    // Where what a fetch brings back is applied: the UI thread. Inline when unset.
    public IUiDispatcher? Ui { get; init; }
    public TimeProvider Time { get; init; } = TimeProvider.System;
    // Set by the card's Machine (#269): whether its rows are its host's word now, to be acted on;
    // and what a row says while the machine is away, null while it is not.
    public Func<bool> Current { get; internal set; } = () => true;
    // Show window needs a confirmed, complete snapshot even for this machine's own rows.
    public Func<bool> SnapshotCurrent { get; internal set; } = () => false;
    // Signs an escaped approval's confirmation (session, question, shown, request) for this card's
    // machine, through the relay (#803); null for this machine's own, reached through its pipe.
    public Func<string, string, string, string, DateTimeOffset, SignedCommand?>? SignEscaped { get; init; }
    public Func<DateTimeOffset, StatusLine?> Away { get; internal set; } = _ => null;
    // Set by MainViewModel: what an action on a session says once its card has gone (Convert to headless), over every page.
    public Action<string, Tone> Notice { get; internal set; } = (_, _) => { };
    // Set by MainViewModel: a card's next time change moved sooner than the timer was armed for (a delegate chosen).
    public Action TimesMoved { get; internal set; } = () => { };
}

public sealed record ToolRow(StatusGlyph Glyph, string Status, string Name, string? Summary, string When);

// One session's card (pwa/js/ui/session-card.js, which follows agent-ha-bridge's card): its
// status as a glyph and words (docs/design/ui.md §2.2, StatusRules), a header that stays when
// folded, and below it the question, the response, reasoning, the last message, the reply box,
// the tool history, the facts and End session.
public sealed partial class SessionCardViewModel : Observable
{
    static readonly Dictionary<AgentKind, string> AgentNames = new() { [AgentKind.Copilot] = "Copilot", [AgentKind.Claude] = "Claude", [AgentKind.Codex] = "Codex", [AgentKind.Unknown] = "Agent" };
    // Keep the original card's list and per-session selection in step with the PWA.
    static readonly string[] SpinnerVerbs = [
        "Thinking", "Pondering", "Slithering", "Brewing", "Conjuring", "Noodling", "Percolating",
        "Mulling", "Cogitating", "Simmering", "Ruminating", "Tinkering", "Churning", "Musing",
        "Crafting", "Forging", "Marinating", "Synthesizing", "Deliberating", "Puttering",
    ];

    readonly CardContext ctx;
    Session session;
    long displayTitleRevision;
    bool folded;
    QuestionViewModel? question;
    ReplyViewModel? reply;
    EndSessionViewModel? end;
    SessionWindowViewModel? window;
    SessionHeadlessViewModel? headless;
    ClearInputViewModel? clearInput;
    FleetNameViewModel? fleetName;
    string? orphanText;
    string? orphanNote;
    string? receiptKey;
    // Times the receipt's words as the question's own did, on the same request's history: an
    // answer left at Passed to the agent still stalls here, a handoff inside the quiet window or a
    // dwell still waits it out, and nothing is said twice or more than once a second.
    Receipt? receipt;
    ITimer? closedTimer;
    string? lastHistoryAt;
    bool historyLoading;
    string historyNote = "";
    string capabilitiesSeen = "";
    IReadOnlyList<string> lastCaps = [];
    ReplyViewModel? parkedReply;
    bool synced;
    // #1010: the question as listed that the question view model was built from, and the whole of a
    // listed question cut to fit (session.question): its digest, or why it could not be had.
    Question? shownListed;
    string wholeShown = "|";
    Question? wholeListed;
    Question? wholeQuestion;
    string? wholeDigest;
    string? wholeWhy;
    long wholeAskedOn = -1;
    long wholeRetriedOn = -1;
    // The connection the whole or its failure came on: another one may be another host process.
    long wholeOn = -1;
    // What became of the last ask for the whole, for a test's timeout to say (#10581).
    internal string WholeFetch { get; private set; } = "not asked";
    // The whole question's form as it was when a reconnect dropped back to the cut listing, which may
    // have no fields at all: its draft goes back on when the same question comes whole again (#9122).
    QuestionViewModel? heldDraft;

    public SessionCardViewModel(Session session, CardContext ctx)
    {
        this.session = session;
        this.ctx = ctx;
        Queue = new SessionQueueViewModel(FetchQueueAsync, () => ctx.Current() && ctx.Host?.State == LinkState.Connected,
            () => ctx.Host?.ConnectionNumber ?? 0, ctx.Ui ?? ctx.Deliveries.Ui);
        Queue.PropertyChanged += OnQueueChanged;
        folded = ctx.Folds.IsFolded(session.Id);
        Delegates = new DelegatesViewModel(session, ctx, () => reply);
        ctx.Deliveries.Changed += OnDelivery;
        Update(session);
    }

    public Session Session => session;
    public SessionQueueViewModel Queue { get; }
    async Task<SessionQueue?> FetchQueueAsync()
    {
        if (ctx.Host is not { } host) { throw new IOException("the machine is not connected"); }
        var result = await host.CallAsync(Ops.SessionGet, new { id = session.Id, include = "queue" }, TimeSpan.FromSeconds(15));
        if (result.ValueKind != System.Text.Json.JsonValueKind.Object) { throw new System.Text.Json.JsonException("the machine returned a malformed session"); }
        if (result.TryGetProperty("missing", out var missing) && missing.ValueKind == System.Text.Json.JsonValueKind.True)
        { throw new IOException("the session ended"); }
        return Received.Read<Session>(result).Queue;
    }
    void OnQueueChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Raise(nameof(RowLabel));
    public bool ReplyReturnSends(bool ctrl, bool shift, bool composing) => !composing && (ctrl || (ctx.ReturnSends() && !shift));
    public string ReplySendTooltip => ctx.ReturnSends() ? "Send (Enter)" : "Send (Ctrl+Enter)";
    SessionHistory? stored;
    // The turns the host stores for this session (#292), read as the pane draws them; null with no host to ask.
    public SessionHistory? Stored => stored ??= CreateHistory();
    SessionHistory? CreateHistory()
    {
        if (ctx.Host is not { } host) { return null; }
        var result = new SessionHistory(host, session.Id);
        result.Observe(session);
        result.Changed += OnStoredChanged;
        return result;
    }
    // A sent image's thumbnail from the host (reference: "@<path>"); null when it cannot be asked.
    public Task<SentThumbnail>? AskThumbnail(string reference) =>
        ThumbnailsAskable && ctx.Host is { } host
            ? SentThumbnailFetcher.Shared.FetchAsync(host, reference, ct => host.CallAsync<ThumbnailResult?>(ThumbnailProtocol.Op,
                new ThumbnailRequest { Session = session.Id, Ref = reference }, TimeSpan.FromSeconds(15), ct))
            : null;
    bool ThumbnailsAskable => ctx.Host is { State: LinkState.Connected } host && host.Can(ThumbnailProtocol.Capability);
    // Runs then once the host can be asked for thumbnails (#8392): now if it can, else on the change that lets it. Dispose to stop waiting.
    public IDisposable WhenThumbnailsAskable(Action then)
    {
        if (ThumbnailsAskable) { then(); return new Unwait(null); }
        if (ctx.Host is not { } host) { return new Unwait(null); }
        OnceWait? wait = null;
        void Changed() => wait!.Notify();
        wait = new OnceWait(() => ThumbnailsAskable, then, () => host.Changed -= Changed);
        // Subscribed before it looks again (Copilot on #8687): a host that became askable between the first look and the
        // subscription raised its only notification unheard; the wait keeps the two from both running it.
        host.Changed += Changed;
        wait.Notify();
        return wait;
    }
    // A wait for the host to become askable. Disposed during a notification already under way (Copilot on #8690), it
    // still never runs.
    internal sealed class OnceWait(Func<bool> ready, Action then, Action unsubscribe) : IDisposable
    {
        int claimed;
        // Test seam: runs after a notification has looked and before it claims the wait.
        internal static readonly AsyncLocal<Action?> AfterLook = new();
        public void Notify()
        {
            if (Volatile.Read(ref claimed) != 0 || !ready()) { return; }
            AfterLook.Value?.Invoke();
            // Only the first claim, by a notification or by disposal, acts.
            if (Interlocked.Exchange(ref claimed, 1) != 0) { return; }
            unsubscribe();
            then();
        }
        public void Dispose() { if (Interlocked.Exchange(ref claimed, 1) == 0) { unsubscribe(); } }
    }
    sealed class Unwait(Action? stop) : IDisposable { public void Dispose() => stop?.Invoke(); }
    public string HostKey => ctx.MachineKey;
    // Its delegates (ui.md §6.3): the strip, the Delegates tab, the inspector and the
    // conversation's one-line events.
    public DelegatesViewModel Delegates { get; }
    public string Id => session.Id;
    public AgentKind Agent => session.Agent;
    public string AgentName => AgentNames.GetValueOrDefault(session.Agent, "Agent");
    public bool HasDisplayTitle => !string.IsNullOrWhiteSpace(session.DisplayTitle);
    public string Title => HasDisplayTitle ? session.DisplayTitle! : string.IsNullOrWhiteSpace(session.Title) ? "Untitled session" : session.Title;
    public string? MachineNameOf(string id) => ctx.MachineNameOf(id);

    public string Meta => string.Join(" · ", new[] { ctx.ShowMachine() ? ctx.MachineName() : null, AgentName, session.Repository ?? Words.LastSegment(session.Cwd), session.Branch, session.Model }.Where(s => !string.IsNullOrEmpty(s)));

    public async Task<string> RenameAsync(string? title, string? initialTitle = null)
    {
        var text = title?.Trim() ?? "";
        if (initialTitle is not null && text == initialTitle.Trim()) { return ""; }
        if (text == (session.DisplayTitle ?? "") || text == Title) { return ""; }
        if (text.Length > 120) { return "Use 120 characters or fewer for the session title."; }
        if (!ctx.Current() || ctx.Host is not { State: LinkState.Connected } host)
        { return "The machine is not connected. Nothing was sent."; }
        try
        {
            var revision = displayTitleRevision;
            var saved = await host.SetSessionTitleAsync(session.Id, text);
            if (displayTitleRevision == revision)
            {
                session = session with { DisplayTitle = saved };
                displayTitleRevision++;
                RaiseAll();
            }
            return "";
        }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException or OperationCanceledException
            or ObjectDisposedException or System.Text.Json.JsonException)
        { return $"Title not changed: {e.Message}"; }
    }

    // What the card says about the session: ui.md §2.2's glyph and words (StatusRules); while its
    // machine is away, that it is offline (or reconnecting) instead, since what it last said may
    // no longer be so (#269).
    public StatusLine Line => ctx.Away(ctx.Time.GetUtcNow()) ?? MovingLine ?? Rules;

    // An upsert raises every property and a row binds a dozen that read Line, so the rules ran a
    // dozen times or more per card per update on the UI thread (#6831). They depend only on the
    // record (and its AuthState, attached before the upsert), so they run once for each record.
    StatusLine Rules
    {
        get
        {
            var current = ctx.Current();
            if (!ReferenceEquals(rulesFor, session) || rulesCurrent != current) { rules = StatusRules.For(session, current); rulesFor = session; rulesCurrent = current; }
            return rules!;
        }
    }
    Session? rulesFor;
    bool rulesCurrent;
    StatusLine? rules;

    StatusLine? MovingLine => move is { IsMoving: true } m ? new StatusLine(StatusRules.Moving, StatusGlyph.Working, "working", [m.RowText], StatusTone.Plain, false) : null;
    MoveProgressViewModel? move;
    public MoveProgressViewModel? Move
    {
        get => move;
        set { if (move is not null) { move.PropertyChanged -= OnMoveChanged; } if (!Set(ref move, value)) { return; } if (move is not null) { move.PropertyChanged += OnMoveChanged; } OnMoveChanged(null, null!); }
    }

    void OnMoveChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        RaiseStatus();
        if (Reply is { } r) { r.RefreshSend(); }
    }
    // Its machine is away: the row is what the session last said, and nothing on it can be done.
    public bool Away => Line.Rule == StatusRules.Away;
    public (string View, string Text) State => (Line.View, Line.Text);

    public string View => Line.View;
    public string StatusText => Line.Text;
    public string HeaderStatusText
    {
        get
        {
            var line = Line;
            var facts = line.Facts.ToList();
            if (line.Rule == 3)
            {
                var index = 0;
                foreach (var c in session.Id) { index = (index + c) % SpinnerVerbs.Length; }
                facts[0] = SpinnerVerbs[index];
            }
            if (Words.Compactions(session.Activity.Compactions) is { } compactions)
            {
                facts.Add(compactions);
            }
            return string.Join(StatusLine.Separator, facts);
        }
    }
    public StatusGlyph Glyph => Line.Glyph;
    public StatusTone StatusTone => Line.Tone;
    // The glyph's accessible name, as a row reads (ui.md §9).
    public string GlyphLabel => Line.Label(Title, ctx.MachineName());

    // An agent launched it, or answered or replied to it, and nobody has taken it back since: the
    // violet diamond on the glyph (rule 7), said in words too. An older host never says so, and
    // then it is the person's.
    public bool Driven => session.Driver == DriverKind.Agent && !Away;
    public string DriverText => Driven ? "Driven by an agent" : "";
    // Which agent, when the host knows ("homeassistant:<user id>").
    public string? DriverPrincipal => Driven ? session.DriverPrincipal : null;
    public string SinceText { get; private set; } = "";
    public string UpdatedText { get; private set; } = "";

    public bool HasTool => session.Activity.CurrentTool is not null;
    public string ToolName => session.Activity.CurrentTool?.Name ?? "";
    public string ToolSummary => session.Activity.CurrentTool?.Summary ?? "";
    // A running tool turns, as working does; a finished one is done or failed.
    public StatusGlyph ToolGlyph => ToolGlyphOf(session.Activity.CurrentTool?.Status ?? ToolStatus.Running);
    // The tool glyph's accessible name: the words beside it are the tool's name and summary, so
    // only the glyph says whether it is running, done or failed (ui.md §9), as a history row's does.
    public string ToolState => (session.Activity.CurrentTool?.Status ?? ToolStatus.Running).ToString().ToLowerInvariant();
    internal static StatusGlyph ToolGlyphOf(ToolStatus s) => s switch { ToolStatus.Running => StatusGlyph.Working, ToolStatus.Failed => StatusGlyph.Failed, _ => StatusGlyph.Done };

    // The main agent's own words, which the session pane labels "Main agent" (§6.4). The top-level
    // text is whoever wrote last: where activity.source names a delegate for it, activity.own
    // carries the main agent's, and own's stands in when the top-level text is absent
    // (docs/design/subagents.md, "New clients"; Attribution.MainVoiceOf, the PWA's rule). A
    // delegate's words are only ever on its own row, strip item or inspector (Delegates).
    // Read by most of the pane's properties, so once for each record, as Rules (#7703 P8).
    MainVoice Voice
    {
        get
        {
            if (!ReferenceEquals(voiceFor, session)) { voice = Attribution.MainVoiceOf(session); voiceFor = session; }
            return voice!;
        }
    }
    Session? voiceFor;
    MainVoice? voice;
    bool ResponseByDelegate => !string.IsNullOrEmpty(session.Activity.Source?.Response) || string.IsNullOrEmpty(session.Activity.Response);
    // Whether the host says whose the words are (pwa/js/attribution.js): source, own or a delegate
    // list. A host that doesn't (Claude and Codex until #84's later slices, an older host on another
    // machine) may send a delegate's words as the top-level response (v1-sessions.md), so they are
    // labelled with the agent's name, never "Main agent": a delegate's text, after reading something
    // untrusted, must not pass as the main agent's.
    public bool Attributed => Voice.Attributed;
    public string Speaker => Attributed ? "Main agent" : AgentName;
    HistoryPart? HeldReply => stored?.ReplyFor(session.Activity.ResponseTurn ?? session.Activity.Turn);
    public string Response => !string.IsNullOrEmpty(session.Activity.ResponseId) && stored is not null
        ? (stored.RepliesFor(session.Activity.ResponseTurn ?? session.Activity.Turn) is { Length: > 0 } replies ? replies : Voice.Response ?? "")
        : Voice.Response ?? HeldReply?.Text ?? "";
    // The replies Response joins, each with when it was sent (none for words only the live session holds),
    // so the live turn draws them apart (#4581).
    public IReadOnlyList<(string Text, DateTimeOffset? At)> Replies =>
        !string.IsNullOrEmpty(session.Activity.ResponseId) && stored?.ReplyPartsFor(session.Activity.ResponseTurn ?? session.Activity.Turn) is { Count: > 1 } parts
            ? [.. parts.Select(p => (p.Text!, p.At == default ? null : (DateTimeOffset?)p.At))]
            : [(Response, null)];
    public bool HasResponse => Response.Length > 0;
    public bool ResponseTruncated => Voice.Response is null ? HeldReply?.Truncated == true : Voice.ResponseTruncated;
    // The main agent had a response, but the session budget left it out to make room for its
    // delegates (own.response dropped, own.responseTruncated kept): said so, rather than looking
    // like no answer, and never filled with the delegate's text.
    public bool ResponseDropped => !HasResponse && Voice.ResponseDropped;
    // The label line shows for the main agent's words, or for the note that they were left out.
    public bool HasVoice => !Archived && (HasResponse || ResponseDropped) && !(stored is not null && HasResponse
        && session.Activity is { Turn: { Length: > 0 } turn, ResponseTurn: { Length: > 0 } answered } && turn != answered);
    // When the main agent last wrote what is shown: own.at for its own text beside a delegate's,
    // which moves the session's updatedAt without touching the main agent's answer; else the
    // session's age, as on its row.
    public string ResponseAgeText => Words.Age(ResponseAt, ctx.Time.GetUtcNow());
    DateTimeOffset ResponseAt => ResponseByDelegate && session.Activity.Own?.At is { } at ? at : session.UpdatedAt;
    // Since when a Not responding session (rule 12) has been silent: when the host last heard from
    // the agent (lastEventAt), else since it said so; null for any other row (#878, ui.md §6.13).
    public DateTimeOffset? SilentSince => View == "stalled" && AuthState.Of(session) is { Kind: AuthState.NotResponding } a ? a.LastEventAt ?? a.Since : null;
    // When the row's trailing age counts from: for Not responding, since it went silent, so the age
    // says since when; otherwise the session's last update. The response's age stays the session's.
    public DateTimeOffset RowAt => SilentSince ?? session.UpdatedAt;
    public string Reasoning => Voice.Reasoning ?? "";
    public bool HasReasoning => ctx.ShowDetail() && Reasoning.Length > 0;
    public string? LiveTurn => Archived ? null : session.Activity.Turn;
    public string UserMessage => Archived ? "" : DeliveryEnvelope.ForDisplay(!string.IsNullOrEmpty(session.Activity.UserMessage) ? session.Activity.UserMessage : stored?.PromptFor(session.Activity.Turn)?.Text ?? "");
    // The person's own last message, as a bubble; a prompt they didn't type is the Prompt line
    // instead (#489).
    bool Archived => stored?.HasAfter(session.Activity.Turn) == true;
    public bool HasUserMessage => !Archived && UserMessage.Length > 0 && Prompt is null;
    // A message sent mid-turn is the latest turn's, but the words still being written answer an
    // earlier one (ResponseTurn, v1-history): it stays below them, by time sent, until the agent
    // starts answering it (#1613).
    public bool UserMessageBelow => HasUserMessage && (HasResponse || ResponseDropped)
        && session.Activity is { Turn: { Length: > 0 } turn, ResponseTurn: { Length: > 0 } answered } && turn != answered;
    public bool UserMessageAbove => HasUserMessage && !UserMessageBelow;

    // A prompt the person didn't type (#489, ui.md §6.4): never a bubble, but a label line in agent
    // colour at the column's start (a clock for a schedule, the driven diamond otherwise), two
    // lines of it, and Show prompt. What this card saw of the session's prompts folds a schedule's
    // repeat and dates it (PromptMemory).
    readonly PromptMemory prompts = new();
    PromptMemory.Seen promptSeen;
    bool promptOpen;
    string? promptTurn;
    // Worked out once an update, not on every binding: it reveals and trims the whole prompt.
    PromptOrigin? prompt;
    public PromptOrigin? Prompt => prompt;
    public bool HasPrompt => !Archived && Prompt is not null;
    public bool PromptIsSchedule => Prompt?.Schedule == true;
    public bool PromptIsDriven => Prompt is { Schedule: false, Unverified: false };
    public bool PromptIsUnverified => Prompt?.Unverified == true;
    public string PromptLabel => Prompt?.Label ?? "";
    public string PromptBy => Prompt?.By ?? "";
    public bool HasPromptBy => Prompt?.By is not null;
    // A repeat says so instead of a preview: its words are the last's, which the person has seen.
    public string PromptPreview => Prompt is { Repeat: false } p ? p.Preview : "";
    public bool HasPromptPreview => Prompt is { Repeat: false, HasText: true } && !promptOpen;
    public bool HasPromptText => Prompt?.HasText == true;
    public string PromptText => Prompt?.Text ?? "";
    public string PromptAgeText => promptSeen.At is { } at ? Words.Age(at, ctx.Time.GetUtcNow()) : "";
    public bool HasPromptAge => promptSeen.At is not null;
    public string PromptToggleName => Prompt?.DisclosureName(promptOpen) ?? "";
    // Show prompt: a new prompt starts collapsed; an update to the same one keeps it as the person
    // left it.
    public bool PromptOpen
    {
        get => promptOpen;
        set
        {
            if (!Set(ref promptOpen, value)) { return; }
            Raise(nameof(HasPromptPreview));
            Raise(nameof(PromptToggleName));
            Raise(nameof(PromptToggleText));
        }
    }
    public string PromptToggleText => promptOpen ? "Hide prompt" : "Show prompt";
    public bool ShowHistory => ctx.ShowDetail();

    public string Facts
    {
        get
        {
            var facts = new List<string>();
            var b = session.Activity.Background;
            if (b?.Agents > 0) { facts.Add(Words.Plural(b.Agents, "background agent", "background agents")); }
            if (b?.Shells > 0) { facts.Add(Words.Plural(b.Shells, "background command", "background commands")); }
            if (session.Activity.TurnCount is { } t) { facts.Add($"{t} turns"); }
            if (session.ProcessId is { } pid) { facts.Add($"pid {pid}"); }
            if (session.Cwd is { Length: > 0 } cwd) { facts.Add(cwd); }
            return string.Join(" · ", facts);
        }
    }

    public bool Folded
    {
        get => folded;
        set
        {
            if (!Set(ref folded, value)) { return; }
            ctx.Folds.SetFolded(session.Id, value);
        }
    }

    public QuestionViewModel? Question { get => question; private set => Set(ref question, value); }
    public ReplyViewModel? Reply { get => reply; private set => Set(ref reply, value); }
    public EndSessionViewModel? End { get => end; private set => Set(ref end, value); }
    public SessionWindowViewModel? Window { get => window; private set => Set(ref window, value); }
    public SessionHeadlessViewModel? Headless { get => headless; private set => Set(ref headless, value); }
    public ClearInputViewModel? ClearInput { get => clearInput; private set => Set(ref clearInput, value); }
    public FleetNameViewModel? FleetName { get => fleetName; private set => Set(ref fleetName, value); }

    // An answer typed for a question that changed or went before it was sent: kept, not lost.
    public string? OrphanText { get => orphanText; private set { if (Set(ref orphanText, value)) { Raise(nameof(HasOrphan)); } } }
    public string? OrphanNote { get => orphanNote; private set => Set(ref orphanNote, value); }
    public bool HasOrphan => orphanText is not null;
    // Whether a quit would lose anything typed on this card (#7004): its reply or answer, a reply
    // parked while the host took none, words kept from a question that went, or an unsaved fleet label.
    public bool HasDraft => orphanText is not null || parkedReply?.HasDraft == true || reply?.HasDraft == true || question?.HasDraft == true
        || heldDraft?.HasDraft == true || fleetName?.HasDraft == true;
    public void DismissOrphan() { OrphanText = null; OrphanNote = null; }

    // What became of an answer whose question has gone from the card.
    public string ReceiptText { get; private set; } = "";
    public Tone ReceiptTone { get; private set; }
    public ReceiptMark ReceiptMark { get; private set; }
    public bool HasReceipt => receipt is not null || closedTimer is not null;
    // What a screen reader is to hear of the receipt now (Receipt); the view raises it.
    public string ReceiptAnnouncement { get; private set; } = "";
    // Whether that is a failure or a refusal, said assertively; set before ReceiptAnnouncement.
    public bool ReceiptAnnouncementUrgent { get; private set; }
    // The longest answer outcome's words, which the view keeps room for (QuestionViewModel.Room).
    public string ReceiptRoom => $"Your answer: {QuestionViewModel.Room(ctx.MachineName())}";

    // Why nothing on this card can be answered, replied to or ended from here, if so.
    public string? ReadOnlyWhy => ctx.ReadOnlyWhy();

    public ObservableCollection<ToolRow> History { get; } = [];
    public string HistoryNote { get => historyNote; private set => Set(ref historyNote, value); }
    public bool HistoryOpen { get; set; }

    // Someone is typing in this card (its reply or answer box has focus): the list holds still.
    public bool Editing { get => editing; set => Set(ref editing, value); }
    bool editing;

    // Its place in the person's order (#164), set by MainViewModel: "Pinned" or "Sessions" over the
    // first card of each group once anything is pinned; whether it is pinned; and whether its
    // session has news since the card was last open (the "new activity" dot).
    string? groupHeader;
    bool pinned;
    bool unread;
    bool wantsFocus;
    bool wantsRowFocus;
    public string? GroupHeader { get => groupHeader; internal set { if (Set(ref groupHeader, value)) { Raise(nameof(HasGroupHeader)); } } }
    public bool HasGroupHeader => groupHeader is not null;
    // The headers of the groups that begin here (G5a): a group's header sits over its first listed row, and a group with no row
    // to sit on (empty, or folded away) hands its header to the next row.
    IReadOnlyList<GroupHeader> groupHeaders = [];
    public IReadOnlyList<GroupHeader> GroupHeaders
    {
        get => groupHeaders;
        internal set { if (!groupHeaders.SequenceEqual(value)) { groupHeaders = value; Raise(nameof(GroupHeaders)); Raise(nameof(HasGroupHeaders)); } }
    }
    public bool HasGroupHeaders => groupHeaders.Count > 0;
    public bool Pinned { get => pinned; internal set => Set(ref pinned, value); }
    public bool Unread
    {
        get => unread;
        internal set
        {
            if (!Set(ref unread, value)) { return; }
            Raise(nameof(ShowAge));
            Raise(nameof(RowLabel));
        }
    }
    public RowActions? Row { get; internal set; }
    // Opened to be answered (Needs you): keyboard focus goes into the session, so the next Tab is
    // in its question, not back in the lane. The session pane takes it, and clears it once it has.
    public bool WantsFocus { get => wantsFocus; set => Set(ref wantsFocus, value); }
    // A keyboard or menu move, or a drag: the row's list item takes focus again once it is drawn in
    // its new place, so the next Alt+Up/Down moves the same row. Apart from WantsFocus: below 760 px
    // the list is hidden while a session is open, and focusing a row there went nowhere.
    public bool WantsRowFocus { get => wantsRowFocus; set => Set(ref wantsRowFocus, value); }

    public void Update(Session next)
    {
        var first = !synced;
        synced = true;
        if (next.DisplayTitle != session.DisplayTitle) { displayTitleRevision++; }
        session = next;
        Queue.RefreshAvailability();
        Stored?.Observe(next);
        RefreshPrompt();
        var before = question?.Key ?? receiptKey;
        Sync();
        RecheckAnswer(before);
        Delegates.Update(next, ctx.Time.GetUtcNow());
        // A new question opens a folded card: it waits on you, and must not stay folded away.
        if (ctx.Folds.NoteQuestion(next.Id, next.Question?.Id) || first) { Set(ref folded, ctx.Folds.IsFolded(next.Id), nameof(Folded)); }
        RefreshTimes();
        RaiseAll();
        if (HistoryOpen && lastHistoryAt != next.UpdatedAt.ToString("O")) { _ = LoadHistoryAsync(); }
    }

    // #8467: a queued answer (a headless session's inbox holds it) is taken at the session's next step and the host says nothing of
    // it: each move of the session (its status, or its question) asks again with the same request, which the host answers from the
    // outcome it retained and never types twice. Bounded by Deliveries.QueuedRecheckFor; once delivered nothing more is asked.
    // The first update since it queued asks too, as the PWA does (#8489 Q12): a move while the answer was still being sent is not lost.
    // Only an inbox's queued; the answer it last chased, or the question it answered before this update, though the session has
    // since moved straight on to another (#8489).
    void RecheckAnswer(string? before)
    {
        foreach (var key in (string?[])[queuedSeen?.Key, before, question?.Key, receiptKey])
        {
            if (key is null || ctx.Deliveries.Get(key) is not { State: DeliveryState.Done, Outcome: "queued", Payload: AnswerRequest asked, Reason: { } why }
                || !why.StartsWith(ReplyResult.InboxQueued, StringComparison.Ordinal)) { continue; }
            var seen = (key, session.Status, session.Question?.Id);
            if (queuedSeen == seen) { return; }
            queuedSeen = seen;
            _ = ChaseAsync(key, asked);
            return;
        }
        queuedSeen = null;
    }

    (string Key, SessionStatus Status, string? Question)? queuedSeen;

    // One re-ask at a time; a move while one is out asks once more after it settles (#8489).
    readonly object chase = new();
    bool chasing;
    (string Key, AnswerRequest Asked)? chaseNext;

    async Task ChaseAsync(string key, AnswerRequest asked)
    {
        lock (chase) { chaseNext = (key, asked); if (chasing) { return; } chasing = true; }
        try
        {
            while (true)
            {
                (string Key, AnswerRequest Asked) next;
                lock (chase) { if (chaseNext is not { } n) { chasing = false; return; } next = n; chaseNext = null; }
                await ctx.Deliveries.RecheckAsync(next.Key, Ops.SessionAnswer, r => next.Asked with { Request = r }, inbox: true);
            }
        }
        catch { lock (chase) { chasing = false; chaseNext = null; } }
    }

    void RefreshPrompt()
    {
        var shown = Shown();
        promptSeen = prompts.Observe(shown);
        prompt = PromptOrigin.Of(shown, promptSeen.Repeat, ctx.MachineNameOf);
        if (promptSeen.Fresh || promptTurn != shown.Activity.Turn) { promptOpen = false; }
        promptTurn = shown.Activity.Turn;
    }

    Session Shown()
    {
        var shown = session;
        if (string.IsNullOrEmpty(shown.Activity.UserMessage) && stored?.PromptFor(shown.Activity.Turn) is { } held)
        {
            shown = shown with { Activity = shown.Activity with { UserMessage = held.Text, UserMessageFrom = held.From, UserMessageLabel = held.Label } };
        }
        return shown;
    }

    // Bumped when the machines' names change, so history drawn with the old names is drawn again.
    public int MachineNames { get; private set; }

    // A machine arrived or was named since this card's prompt was read: an agent's message from it names it now. The prompt is not
    // observed again, which would count it as a repeat.
    public void MachineNamesChanged()
    {
        prompt = PromptOrigin.Of(Shown(), promptSeen.Repeat, ctx.MachineNameOf);
        MachineNames++;
        Raise(nameof(MachineNames));
        foreach (var name in ConversationProperties) { Raise(name); }
    }

    void OnStoredChanged() => (ctx.Ui ?? ctx.Deliveries.Ui).Post(() =>
    {
        RefreshPrompt();
        foreach (var name in ConversationProperties) { Raise(name); }
    });

    static readonly string[] ConversationProperties =
    [
        nameof(Response), nameof(HasResponse), nameof(ResponseTruncated), nameof(ResponseDropped), nameof(HasVoice),
        nameof(UserMessage), nameof(HasUserMessage), nameof(UserMessageAbove), nameof(UserMessageBelow),
        nameof(Prompt), nameof(HasPrompt), nameof(PromptIsSchedule), nameof(PromptIsDriven), nameof(PromptIsUnverified), nameof(PromptLabel),
        nameof(PromptBy), nameof(HasPromptBy), nameof(PromptPreview), nameof(HasPromptPreview), nameof(HasPromptText), nameof(PromptText),
        nameof(PromptAgeText), nameof(HasPromptAge), nameof(PromptToggleName), nameof(PromptToggleText), nameof(PromptOpen),
    ];

    // The host's capabilities changed (it restarted, or agent-ha-bridge started or stopped).
    public void CapabilitiesChanged()
    {
        Sync();
        Delegates.Update(session, ctx.Time.GetUtcNow());
        RaiseAll();
    }

    // Its machine went away, came back, or its new snapshot confirmed this card (#269): what the
    // row says, and whether its question, reply and End session can be used.
    internal void CurrentChanged()
    {
        // A connection that came ready with the capabilities already known is the only news a cut
        // question gets: it is asked for whole now (#9122).
        if (session.Question is { Truncated: true }) { Sync(); }
        Queue.RefreshAvailability();
        question?.Refresh();
        reply?.Refresh();
        end?.Refresh();
        window?.Refresh();
        clearInput?.Refresh();
        fleetName?.Refresh();
        RaiseAll();
    }

    // A question the listed session cut to fit (truncated) is asked for whole, once per connection,
    // from a host that offers it; until it comes, or when it cannot, the cut one shows as it is.
    (Question? Question, string? Digest, string? Why) WholeOf(Question? listed)
    {
        if (listed is not { Truncated: true })
        {
            wholeListed = wholeQuestion = null;
            wholeDigest = wholeWhy = null;
            return (listed, null, null);
        }
        if (wholeListed is null || wholeListed.Id != listed.Id || !QuestionViewModel.SaysTheSame(listed, wholeListed)
            // The digest covers Waiting, so a change there makes the whole asked for again.
            || listed.Waiting != wholeListed.Waiting)
        {
            wholeListed = listed;
            wholeQuestion = null;
            wholeDigest = wholeWhy = null;
            wholeAskedOn = -1;
        }
        if ((wholeQuestion is not null || wholeWhy is not null) && ctx.Host is { } now && now.ConnectionNumber != wholeOn)
        {
            wholeQuestion = null;
            wholeDigest = wholeWhy = null;
        }
        if (wholeQuestion is not null)
        {
            return (wholeQuestion with { Waiting = listed.Waiting, AnswerAtMachine = listed.AnswerAtMachine, AnswerAtMachineReason = listed.AnswerAtMachineReason }, wholeDigest, null);
        }
        if (wholeWhy is null && ctx.Host is { State: LinkState.Connected } host && host.Can(QuestionProtocol.Capability) && wholeAskedOn != host.ConnectionNumber)
        {
            wholeAskedOn = host.ConnectionNumber;
            WholeFetch = $"asked on {wholeAskedOn}";
            _ = FetchWholeAsync(host, wholeListed, wholeAskedOn);
        }
        return (listed, null, wholeWhy);
    }

    async Task FetchWholeAsync(HostConnection host, Question listed, long on)
    {
        QuestionResult? result;
        try { result = await host.ReadAsync<QuestionResult>(QuestionProtocol.Op, new QuestionRequest { Id = session.Id, Question = listed.Id }, TimeSpan.FromSeconds(15)); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // An ask that failed is not an answer: the next change asks again, once a connection, rather than only on the
            // next connection; a host that keeps failing it is not asked at every change (#10581).
            (ctx.Ui ?? ctx.Deliveries.Ui).Post(() =>
            {
                if (ReferenceEquals(wholeListed, listed) && wholeAskedOn == on && wholeRetriedOn != on) { wholeRetriedOn = on; wholeAskedOn = -1; }
                WholeFetch = $"failed on {on}: {e.GetType().Name}: {e.Message}";
            });
            return;
        }
        WholeFetch = $"answered on {on}";
        (ctx.Ui ?? ctx.Deliveries.Ui).Post(() =>
        {
            // A reply on a connection since replaced is dropped: the next one asks again.
            if (!ReferenceEquals(wholeListed, listed) || result is null || host.ConnectionNumber != on)
            {
                WholeFetch = $"dropped on {on}: listing changed {!ReferenceEquals(wholeListed, listed)}, empty {result is null}, now on {host.ConnectionNumber}";
                return;
            }
            // Only the same question, whole, and no more than the app draws (ReceivedLimits, #493).
            // The digest covers Waiting, so a whole for another Waiting is a different answer target (#9122).
            if (result.Question is { } whole && result.Digest is { Length: > 0 } digest && whole.Id == listed.Id && whole.Truncated != true
                && whole.Waiting == listed.Waiting
                && ReferenceEquals(ReceivedLimits.Fit(session with { Question = whole }).Question, whole))
            { wholeQuestion = whole; wholeDigest = digest; }
            else if (result.Outcome == QuestionProtocol.TooLarge && result.Bytes is { } bytes && result.MaxBytes is { } max)
            { wholeWhy = $"Whole, this question is {Kb(bytes)}, more than the {Kb(max)} one message from the machine can carry, so it can't be answered from here."; }
            else if (result.Outcome == QuestionProtocol.Cut)
            { wholeWhy = "The machine itself gave only part of this question, so it can't be answered from here."; }
            else
            {
                WholeFetch = $"not taken on {on}: question {result.Question?.Id ?? "none"}, waiting {result.Question?.Waiting} for {listed.Waiting}, digest {(result.Digest is { Length: > 0 } ? "yes" : "no")}, outcome {result.Outcome ?? "none"}";
                return;
            }
            WholeFetch = $"taken on {on}";
            wholeOn = on;
            Sync();
            RaiseAll();
        });
    }

    static string Joined(string? first, string second) =>
        string.IsNullOrEmpty(first) ? second : second.Length == 0 || second == first ? first : $"{first}\n{second}";

    static string Kb(long bytes) => ((bytes + 1023) / 1024).ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " KB";

    void Sync()
    {
        var caps = ctx.Capabilities();
        // A host away for a moment (restarting, updating) says nothing about what it takes: the
        // card keeps what it had, drafts and all, until the host says otherwise.
        if (caps.Count == 0 && lastCaps.Count > 0) { caps = lastCaps; }
        lastCaps = caps;
        var capsKey = string.Join(",", caps);
        var capsChanged = capsKey != capabilitiesSeen;
        capabilitiesSeen = capsKey;
        var name = ctx.MachineName();

        var listed = session.Question;
        var (q, digest, why) = WholeOf(listed);
        var wholeKey = $"{digest}|{why}";
        var wholeChanged = wholeKey != wholeShown;
        QuestionViewModel? rebuilt = null;
        var carried = "";
        // The same question can come back saying something else, or answerable differently: a host
        // updated to refuse what it used to offer (#220). Its controls are rebuilt from what it says
        // now, never kept from what it said. Compared as listed: its whole arriving (#1010) is not a
        // rewording, only a rebuild.
        var reworded = question is not null && listed is not null && shownListed is not null && listed.Id == question.Id && !QuestionViewModel.SaysTheSame(listed, shownListed);
        if (question is not null && (q is null || q.Id != question.Id || capsChanged || reworded || wholeChanged))
        {
            // The question changed or went: text typed and not sent stays on the card, and an
            // answer that went keeps saying what became of it. The same question rebuilt for new
            // capabilities takes its draft along instead.
            var draft = question.UnsentText();
            if (q is not null && q.Id == question.Id) { rebuilt = question; carried = draft; }
            else
            {
                // Words typed into a whole question held across a reconnect go with it (#9122 review).
                draft = Joined(heldDraft?.UnsentText(), draft);
                heldDraft = null;
                if (draft.Length > 0)
                {
                    OrphanText = draft;
                    OrphanNote = "The question changed before you sent your answer. It was answered at the machine, or the agent moved on. What you typed is kept here.";
                }
                if (ctx.Deliveries.Get(question.Key) is not null) { receiptKey = question.Key; }
            }
            question.Detach();
            Question = null;
        }
        if (q is not null && question is null)
        {
            var next = new QuestionViewModel(q, session.Id, session.Agent, caps, ctx.Deliveries, name, ctx.Current) { SignEscaped = ctx.SignEscaped, SessionTitle = session.Title, Whole = digest, WholeWhy = why, Host = ctx.Host, Shrinker = ctx.Shrinker };
            shownListed = listed;
            wholeShown = wholeKey;
            // Only the same question rebuilt for new capabilities takes its draft along. One that came
            // back saying something else takes nothing chosen for what it said: an option kept by its
            // value could now be "Delete files" where it was "Keep files". What was typed stays on the
            // card instead, and an answer that failed to go is not sent again (Reworded).
            // A held whole draft is taken only by the whole question it was typed for: one that came back
            // saying something else (its options relabelled behind an unchanged listing) is treated as
            // reworded, and its typed words are kept on the card (#9122 review).
            var heldChanged = digest is not null && heldDraft is not null && !QuestionViewModel.SaysTheSame(heldDraft.Question, q);
            if (rebuilt is null || reworded || heldChanged) { carried = Joined(heldDraft?.UnsentText(), reworded ? carried : ""); heldDraft = null; }
            if (rebuilt is not null && !reworded)
            {
                if (digest is not null && heldDraft is not null) { next.TakeDraft(heldDraft); heldDraft = null; }
                // Taken after the held one: what was typed since the drop is the latest.
                next.TakeDraft(rebuilt);
                if (digest is null && rebuilt.Whole is not null) { heldDraft = rebuilt; }
            }
            if (reworded || heldChanged)
            {
                next.Reworded();
                if (carried.Length > 0)
                {
                    OrphanText = carried;
                    OrphanNote = "The question changed while you were answering it. What you typed is kept here.";
                }
            }
            Question = next;
        }
        if (q is not null) { question?.UpdateWaiting(q.Waiting); }
        if (q is not null && receiptKey is not null && ctx.Deliveries.Get(receiptKey) is { State: DeliveryState.Done }) { receiptKey = null; }
        UpdateReceipt();

        var replies = caps.Contains(Capabilities.SessionsReply);
        var files = caps.Contains(Capabilities.SessionsAttach);
        var large = files && caps.Contains(Capabilities.SessionsAttachDirect);
        var blobMax = files && ctx.BlobsFor is not null ? LargeAttachments.Max(caps, ctx.Blobs) : 0;
        if (replies && reply is null)
        {
            Reply = new ReplyViewModel(session, files, ctx.Deliveries, ctx.Host, ctx.Shrinker, name, large, ctx.Current) { Blobs = ctx.Blobs, BlobsFor = ctx.BlobsFor, Moving = () => move?.IsMoving == true };
            if (parkedReply is not null) { reply!.TakeDraft(parkedReply); parkedReply = null; }
        }
        else if (!replies && reply is not null)
        {
            // Kept aside, not dropped: replies may come back (agent-ha-bridge stopped, say).
            reply.Detach();
            parkedReply = reply;
            Reply = null;
        }
        reply?.Update(session, files, large, blobMax);

        var stops = caps.Contains(Capabilities.SessionsStop);
        if (stops && end is null) { End = new EndSessionViewModel(session, ctx.Deliveries, name, ctx.Current); }
        else if (!stops && end is not null) { end.Dispose(); End = null; }
        end?.Update(session);
        var windows = caps.Contains(SessionWindowViewModel.Capability);
        if (windows && window is null)
        {
            Window = new(() => ctx.Host is { } host ? host.CallAsync(SessionWindowViewModel.Op, new { id = session.Id }, TimeSpan.FromSeconds(15))
                : Task.FromException<System.Text.Json.JsonElement>(new IOException("the machine is not connected")),
                () => ctx.Current() && ctx.SnapshotCurrent() && ctx.Host?.State == LinkState.Connected, () => Title, ctx.MachineName);
        }
        else if (!windows && window is not null) { window.Dispose(); Window = null; }
        window?.Refresh();
        var converts = session.Agent == AgentKind.Copilot && caps.Contains(SessionHeadlessViewModel.Capability);
        if (converts && headless is null)
        {
            Headless = new(() => ctx.Host is { } host ? host.CallAsync(SessionHeadlessViewModel.Op, new { id = session.Id }, SessionHeadlessViewModel.Wait)
                : Task.FromException<System.Text.Json.JsonElement>(new IOException("the machine is not connected")),
                () => ctx.Current() && ctx.SnapshotCurrent() && ctx.Host?.State == LinkState.Connected, ctx.MachineName,
                () => Title, (text, tone) => ctx.Notice(text, tone));
        }
        else if (!converts && headless is not null) { headless.Dispose(); Headless = null; }
        headless?.Refresh();
        var clears = caps.Contains(SessionInput.Capability) && session.Agent == AgentKind.Copilot;
        if (clears && clearInput is null)
        {
            ClearInput = new(confirm => ctx.Host is { } host ? host.CallAsync(SessionInput.Clear, new { id = session.Id, confirm }, TimeSpan.FromSeconds(15))
                : Task.FromException<System.Text.Json.JsonElement>(new IOException("the machine is not connected")),
                () => ctx.Current() && ctx.SnapshotCurrent() && ctx.Host?.State == LinkState.Connected, ctx.MachineName);
        }
        else if (!clears && clearInput is not null) { clearInput.Dispose(); ClearInput = null; }
        clearInput?.Refresh();
        var enrollment = LocalPersonEligibility.CanEnroll(ctx.EnrollmentOrigin, session.Agent, EnrollmentCaller.App, readOnly: false);
        if (enrollment && fleetName is null && ctx.Host is { } localHost)
        {
            FleetName = new(name => localHost.RenameSessionAsync(session.Id, name), () =>
                ctx.Current() && ctx.SnapshotCurrent() && localHost.State == LinkState.Connected
                && LocalPersonEligibility.CanEnroll(ctx.EnrollmentOrigin, session.Agent, EnrollmentCaller.App,
                    ReadOnlyWhy is { Length: > 0 } || localHost.Hello?.Machine.ReadOnly is { Length: > 0 }
                    || localHost.Status?.ReadOnly is { Length: > 0 } || localHost.Status?.AgentHaBridge is { Length: > 0 }));
        }
        else if (!enrollment && fleetName is not null) { fleetName.Dispose(); FleetName = null; }
        fleetName?.Refresh();
    }

    void UpdateReceipt()
    {
        var e = receiptKey is null ? null : ctx.Deliveries.Get(receiptKey);
        // Failed and refused attempts remain visible only while no question is live (#2212).
        // Stale and offline become the neutral closed line; busy still clears (#1193, #1195).
        if (e is not null && !QuestionViewModel.OutlivesQuestion(e, keepFailures: question is null))
        {
            receiptKey = null;
            if (question is null && e.Outcome != "busy") { ShowClosed(); return; }
            e = null;
        }
        if (e is null)
        {
            if (closedTimer is not null) { return; }
            receipt?.Dispose();
            receipt = null;
            DrawReceipt(ReceiptLine.None);
            return;
        }
        EndClosed();
        if (receipt is null)
        {
            receipt = new Receipt(ctx.Deliveries.Time, ctx.Deliveries.Ui, (d, stalled) => QuestionViewModel.Describe(d, ctx.MachineName(), stalled), DrawReceipt, SayReceipt);
            Raise(nameof(HasReceipt));
        }
        receipt.Show(e);
    }

    // Long enough to read, as the other lingering lines are (#1195).
    static readonly TimeSpan ClosedLinger = TimeSpan.FromSeconds(5);

    void ShowClosed()
    {
        receipt?.Dispose();
        receipt = null;
        closedTimer?.Dispose();
        DrawReceipt(new ReceiptLine("closed", "No longer waiting", null, Tone.None, ReceiptMark.None, null));
        closedTimer = ctx.Deliveries.Time.CreateTimer(_ => ctx.Deliveries.Ui.Post(() => { EndClosed(); UpdateReceipt(); }), null, ClosedLinger, Timeout.InfiniteTimeSpan);
        Raise(nameof(HasReceipt));
    }

    void EndClosed()
    {
        closedTimer?.Dispose();
        closedTimer = null;
    }

    void DrawReceipt(ReceiptLine line)
    {
        // "You answered · value" says whose answer it is; anything else says it is about the answer.
        (ReceiptText, ReceiptTone, ReceiptMark) = (line.Text.Length == 0 || line.Key is "delivered" or "closed" ? line.Whole : $"Your answer: {line.Whole}", line.Tone, line.Mark);
        Raise(nameof(ReceiptText));
        Raise(nameof(ReceiptTone));
        Raise(nameof(ReceiptMark));
        Raise(nameof(HasReceipt));
        // Named by its words again until their own announcement (ReplyViewModel.Unsay).
        if (ReceiptAnnouncement.Length > 0)
        {
            ReceiptAnnouncement = "";
            Raise(nameof(ReceiptAnnouncement));
        }
    }

    // Cleared first, so the same words said again are a change too.
    void SayReceipt(string speech, bool urgent)
    {
        ReceiptAnnouncementUrgent = urgent;
        Raise(nameof(ReceiptAnnouncementUrgent));
        ReceiptAnnouncement = "";
        Raise(nameof(ReceiptAnnouncement));
        ReceiptAnnouncement = speech;
        Raise(nameof(ReceiptAnnouncement));
    }

    void OnDelivery(Delivery e)
    {
        if (e.Key == receiptKey) { UpdateReceipt(); }
    }

    // When RefreshTimes next draws something different (#7700): now for what counts in seconds or isn't
    // modelled here (a session at work, a machine away, a running delegate, an open queue rail, an
    // error's "last activity"), else the soonest of its ages and the date in "Started" (next midnight).
    internal DateTimeOffset? NextTimeChange(DateTimeOffset now)
    {
        if (View != "idle" || Away || Queue.RailVisible || AuthState.Of(session) is { Kind: AuthState.Error }) { return now; }
        var next = Words.NextChange(session.UpdatedAt, now);
        void Sooner(DateTimeOffset? at) { if (at is { } a && a < next) { next = a; } }
        Sooner(Words.NextAgeChange(RowAt, now));
        Sooner(Words.NextAgeChange(ResponseAt, now));
        if (promptSeen.At is { } prompt) { Sooner(Words.NextAgeChange(prompt, now)); }
        if (session.StartedAt is not null)
        {
            var midnight = TimeZoneInfo.ConvertTime(now, ctx.Time.LocalTimeZone).Date.AddDays(1);
            Sooner(new DateTimeOffset(midnight, ctx.Time.LocalTimeZone.GetUtcOffset(midnight)));
        }
        Sooner(Delegates.NextChange(now));
        return next;
    }

    public void RefreshTimes()
    {
        Queue.RefreshAvailability();
        var now = ctx.Time.GetUtcNow();
        // Idle needs no clock; delegating does, since it is waiting on something.
        SinceText = View == "idle" ? "" : $"for {Words.Duration(session.StatusSince, now)}";
        UpdatedText = $"updated {Words.Ago(session.UpdatedAt, now)}";
        AgeText = Words.Age(RowAt, now);
        Raise(nameof(SinceText));
        Raise(nameof(UpdatedText));
        Raise(nameof(AgeText));
        // The row's name says its age (ui.md §9.1 A1). The row sets it only when its words change,
        // once a minute at most, and it is no live region: Narrator reads it when the row is reached.
        Raise(nameof(RowLabel));
        Raise(nameof(ResponseAgeText));
        Raise(nameof(PromptAgeText));
        // "last seen 2m ago" moves on with the clock too.
        if (Away) { RaiseStatus(); }
        SyncDetails();
        Delegates.RefreshTimes(now);
    }

    static readonly string[] StatusProperties = [nameof(Line), nameof(State), nameof(View), nameof(StatusText), nameof(HeaderStatusText), nameof(Glyph), nameof(StatusTone), nameof(GlyphLabel), nameof(RowStatus), nameof(RowFacts), nameof(RowLabel)];

    void RaiseStatus()
    {
        foreach (var p in StatusProperties) { Raise(p); }
    }

    // The tool history, from session.get, newest first.
    public async Task LoadHistoryAsync()
    {
        if (historyLoading || ctx.FetchDetail is null) { return; }
        historyLoading = true;
        if (History.Count == 0) { HistoryNote = "Loading…"; }
        try
        {
            var full = await ctx.FetchDetail(session.Id);
            lastHistoryAt = session.UpdatedAt.ToString("O");
            History.Clear();
            if (full is null) { HistoryNote = "This session has ended."; return; }
            var now = ctx.Time.GetUtcNow();
            foreach (var t in (full.Activity.History ?? []).TakeLast(50).Reverse())
            {
                History.Add(new ToolRow(ToolGlyphOf(t.Status), t.Status.ToString().ToLowerInvariant(), t.Name, t.Summary, Words.Ago(t.StartedAt, now)));
            }
            HistoryNote = History.Count == 0 ? "No tool calls yet." : "";
        }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException)
        {
            HistoryNote = $"Couldn't load the history: {e.Message}";
        }
        finally { historyLoading = false; }
    }

    public void Detach()
    {
        wholeListed = null;
        Queue.PropertyChanged -= OnQueueChanged;
        Queue.Dispose();
        if (stored is not null) { stored.Changed -= OnStoredChanged; }
        ctx.Deliveries.Changed -= OnDelivery;
        question?.Detach();
        reply?.Detach();
        end?.Dispose();
        window?.Dispose();
        headless?.Removed();
        clearInput?.Dispose();
        fleetName?.Dispose();
        receipt?.Dispose();
        EndClosed();
    }
}
