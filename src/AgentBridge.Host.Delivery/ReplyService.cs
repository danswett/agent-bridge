using System.Collections.Concurrent;
using System.Threading.Channels;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Host.Delivery.AgentReplies;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Host.Delivery.Windows;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

// session.reply for a host: what hello offers, and one reply typed into one session.
public interface ISessionReplier
{
    // Whether hello offers sessions.reply now; asked per hello, like answers.
    bool Available { get; }

    // Whether hello offers sessions.attach now: replies that carry files.
    bool TakesAttachments => false;

    // watch: hears the delivery's stages as it goes (DeliveryWatch), for a caller that reports them.
    Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default, DeliveryWatch? watch = null);
}

public sealed class ReplyOptions
{
    public required string CopilotHome { get; init; }

    // r-0 (docs/protocol/console-input-retirement.md): the shared sessions.inputOwner gate. Null (production today) or a session it
    // does not name is legacy and unchanged; an inbox-owned session is refused before any console work.
    public IInputOwnership? InputOwnership { get; init; }

    // r-c staging: where an inbox-owned session's replies go instead (the host binds HostInboxDelivery.ReplyAsync, over InboxReplies). Null keeps the r-0
    // console-retired refusal; either way nothing is read or typed for such a session.
    public Func<ReplyRequest, string?, CancellationToken, Task<ReplyResult>>? InboxReply { get; init; }

    public bool PlatformSupported { get; init; } = OperatingSystem.IsWindows();

    // How long the transcript is watched for the reply once its keys have gone. Generous,
    // because Copilot records a prompt typed while it works only when it takes it: at the
    // start of its next model round, after the tools running now have finished. One typed
    // while it is idle is recorded at once, so this is only ever waited out in full when
    // the reply did not land.
    public TimeSpan ConfirmTimeout { get; init; } = TimeSpan.FromSeconds(60);
    // P0 (Dec 13): a lane recovery Enter after a whole paste whose read-back timed out needs the same whole box on two looks this far apart.
    public TimeSpan RecoverySettle { get; init; } = ReplyService.SettleTime;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    // How long a person's reply waits, before its turn, for a whole input box the reader
    // cannot place to become one it can (#6307).
    public TimeSpan UnreadableBoxPatience { get; init; } = TimeSpan.FromSeconds(2);

    // How much longer a reply that timed out unrecorded is watched for, without changing its
    // outcome, so its confirmation line can be followed by when it was recorded after all
    // (#1025): how late "late" is. The host sets five minutes (Program.cs); zero watches no
    // further. Its looks are LateLook apart: the agent's own time on the record is what is
    // measured, so they need not be quick.
    public TimeSpan LateWatch { get; init; } = TimeSpan.Zero;

    public TimeSpan LateLook { get; init; } = TimeSpan.FromSeconds(5);

    // How long Claude or Codex is given to record a reply before its Enter is taken to have
    // been swallowed as part of the paste, and pressed again (agent-ha-bridge's
    // Confirm-DaemonClaudeSubmit waited 1.2 s), and how many times at most.
    public TimeSpan SubmitAfter { get; init; } = TimeSpan.FromMilliseconds(1500);

    public int ExtraEnters { get; init; } = 2;

    // How long, at most, an input box still taking the reply in is waited for before Enter is
    // given up on. Codex, streaming output, was seen live taking several seconds over it.
    public TimeSpan SubmitPatience { get; init; } = TimeSpan.FromSeconds(15);

    // How long Codex is given to show a pasted image path as "[Image #n]" before the next keys.
    public TimeSpan ImageWait { get; init; } = TimeSpan.FromSeconds(10);

    // #8504 item 3: how far apart a lane handoff's two looks at an empty input box are, so words a person has begun
    // typing there stop it before anything is reserved or typed. Zero looks once.
    public TimeSpan QuietLook { get; init; } = TimeSpan.FromMilliseconds(750);

    public TimeSpan RememberFor { get; init; } = TimeSpan.FromMinutes(15);

    public IReplyHistory? History { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;

    // Writes to transcripts as the session source's watcher hears them: confirmation looks again
    // at once rather than at its next poll. Null: polling alone, as before.
    public TranscriptWrites? Writes { get; init; }

    // Whether each live Copilot session's transcript is read in the background as it is found and
    // as it grows, so a reply reads only what was added since. The first reply after a start read
    // the whole events.jsonl before typing, 0.3 to 0.6 s for 96 to 169 MB, measured (#599).
    public bool PreRead { get; init; } = true;
}

// Types a reply into a session's own input, once, and says what happened. The rules are
// the answer's (AnswerService), with the DeliveryGate shared between them:
//   * Never while agent-ha-bridge's daemon is active for this user (G5), checked when the
//     request arrives and again immediately before typing; never into an elevated process.
//   * One delivery per session at a time (busy), answers and replies alike, held until the
//     keys have gone; one request is typed at most once, its outcome remembered.
//   * Never while the session is asking anything: typed words would answer its question,
//     and Enter accept a permission prompt. Checked against the session and, immediately
//     before typing, its transcript (Copilot) or its screen (Claude Code and Codex, whose
//     prompts the host cannot otherwise see without agent-ha-bridge's hooks: AgentAsync).
//   * Delivered only when the agent records a prompt from the person, after the point
//     read just before typing, that is the reply typed, with every file it carried.
//     Anything else is unconfirmed. Never retyped; for Claude and Codex, Enter alone may be
//     pressed again while the reply still sits in the input box.
public sealed partial class ReplyService : ISessionReplier, IProtectedInputObserver
{
    readonly ISessionSource source;
    readonly IProcessInspector processes;
    readonly IAgentHaBridgeProbe probe;
    readonly ITargetGuard guard;
    readonly IConsoleInjector injector;
    readonly ReplyOptions options;
    readonly Action<string> log;
    readonly DeliveryGate gate;
    readonly OutcomeMemory<ReplyResult> requests;
    // Prompts already taken as the record of a reply, by transcript and line offset: two
    // replies of the same words are two prompts, and each confirms one.
    readonly ConcurrentDictionary<(string Transcript, long Offset), DateTimeOffset> claimed = new();
    // What each session's transcript says is asking, kept between replies so it is read from
    // the start once and then only as it grows. One small entry per live Copilot session with
    // PreRead (dropped when it goes), or per session replied to without.
    readonly ConcurrentDictionary<string, CopilotInput> inputs = new(StringComparer.Ordinal);
    // Sessions waiting for a background read, read one at a time so a start with many large
    // transcripts does not read them all at once.
    readonly Channel<string> preReads = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    readonly ConcurrentDictionary<string, byte> preReading = new(StringComparer.Ordinal);
    readonly AttachmentStore? attachments;

    // Test-only compatibility overload; production must pass the shared gate explicitly.
    internal ReplyService(ISessionSource source, IProcessInspector processes, IAgentHaBridgeProbe probe, ITargetGuard guard,
        IConsoleInjector injector, ReplyOptions options, Action<string>? log = null, DeliveryGate? gate = null,
        AttachmentStore? attachments = null)
        : this(gate ?? new DeliveryGate(), source, processes, probe, guard, injector, options, log, attachments) { }

    public ReplyService(DeliveryGate gate, ISessionSource source, IProcessInspector processes, IAgentHaBridgeProbe probe, ITargetGuard guard,
        IConsoleInjector injector, ReplyOptions options, Action<string>? log = null, AttachmentStore? attachments = null)
    {
        this.source = source;
        this.processes = processes;
        this.probe = probe;
        this.guard = guard;
        this.injector = new GateTrackedInjector(injector, gate);
        this.options = options;
        this.log = log ?? (_ => { });
        this.gate = gate ?? throw new ArgumentNullException(nameof(gate));
        this.attachments = attachments;
        Steers = new SteerBudget(options.Time);
        requests = new OutcomeMemory<ReplyResult>(options.Time, options.RememberFor, this.gate, () => Busy() with { KeyDisposition = ReplyKeyDisposition.NoKeysSent });
        if (options.PreRead && options.PlatformSupported)
        {
            source.Changed += OnSessionChanged;
            // Writes that change nothing shown (hook and model records) send no upsert.
            if (options.Writes is { } writes) { writes.Heard += OnTranscriptWritten; }
            _ = Task.Run(PreReadAsync);
            // Found before this service was made: the source has already said so.
            foreach (var s in source.Snapshot()) { QueuePreRead(s); }
        }
    }

    string CopilotTranscript(string sessionId) => Path.Combine(options.CopilotHome, "session-state", sessionId, "events.jsonl");

    // Why a session this host started (a launch, a resume, a restore) is not to be typed into yet:
    // its window has not been seen ready, and may still show a startup question (folder trust)
    // that Enter would answer. The resume's transcript already exists, so the no-transcript-yet
    // check below never catches it. Set once the launcher exists (LaunchService.HeldForReply).
    public Func<string, string?>? LaunchHeld { get; set; }

    public IReplyHistory? History => options.History;

    // Urgent steers per session (#6154); the doorbell composer shares it through QueueSubmitPolicy.Choose.
    internal SteerBudget Steers { get; }

    // Ends the late watches of replies that timed out (#1025) when the host stops, so none outlives it.
    public CancellationToken Stopping { get; set; }

    // Told of each reply that reached its confirmation: session, agent, whether it was working when
    // typed, when typing finished (ms after receipt), and the outcome. For the deaf-session watch
    // (#687); never the reply's words.
    public Func<string, AgentKind, bool, long?, AnswerOutcome, Task>? Measured { get; set; }

    void OnSessionChanged(object? sender, SessionChange change)
    {
        if (change.Kind == SessionChangeKind.Removed)
        {
            if (Guid.TryParseExact(change.Id, "D", out _)) { inputs.TryRemove(CopilotTranscript(change.Id), out _); }
            return;
        }
        if (change.Session is { } session) { QueuePreRead(session); }
    }

    // Only a Copilot transcript, <CopilotHome>/session-state/<id>/events.jsonl; whether its
    // session is live is asked when it is read.
    void OnTranscriptWritten(string path)
    {
        try
        {
            if (!string.Equals(Path.GetFileName(path), "events.jsonl", StringComparison.OrdinalIgnoreCase)) { return; }
            var id = Path.GetFileName(Path.GetDirectoryName(path));
            if (id is null || !Guid.TryParseExact(id, "D", out _)) { return; }
            if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(CopilotTranscript(id)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) { return; }
            QueuePreRead(id);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
    }

    void QueuePreRead(Session session)
    {
        if (session.Agent != AgentKind.Copilot || !Guid.TryParseExact(session.Id, "D", out _)) { return; }
        QueuePreRead(session.Id);
    }

    void QueuePreRead(string id)
    {
        if (preReading.TryAdd(id, 0)) { preReads.Writer.TryWrite(id); }
    }

    // Catches each session's CopilotInput up with its transcript off the typing path: the read a
    // reply makes before typing then covers only what was written since.
    async Task PreReadAsync()
    {
        await foreach (var id in preReads.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            preReading.TryRemove(id, out _);
            // Gone meanwhile: nothing is kept for it.
            if (source.Get(id) is not { Agent: AgentKind.Copilot }) { continue; }
            var path = CopilotTranscript(id);
            try { inputs.GetOrAdd(path, p => new CopilotInput(p)).Read(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            // Removed while it was read: its removal may have come before the input was added.
            finally { if (source.Get(id) is null) { inputs.TryRemove(path, out _); } }
        }
    }

    // Tests: what is kept of a session's transcript.
    internal CopilotInput? InputOf(string sessionId) => inputs.GetValueOrDefault(CopilotTranscript(sessionId));

    public ProtectedInput ObserveProtectedInput(string sessionId, long sourceRevision, SessionProcess process)
    {
        bool Current() => process.StartedAt is not null && source.Revision == sourceRevision && source.Held is null
            && source.GetForDelivery(sessionId) is { Agent: AgentKind.Copilot } session && session.ProcessId == process.Id
            && source.ProcessOf(sessionId) == process
            && processes.GetAgentProcesses(AgentKind.Copilot).Any(p => p.Id == process.Id && p.StartedAt == process.StartedAt)
            && source.Revision == sourceRevision;
        if (!Guid.TryParseExact(sessionId, "D", out _) || !Current()) { return new(ProtectedInputKind.Unknown); }
        var path = CopilotTranscript(sessionId);
        try
        {
            var input = inputs.GetOrAdd(path, p => new CopilotInput(p)).Read().ProtectedInput;
            if (!Current() || input.Kind is (ProtectedInputKind.Form or ProtectedInputKind.Permission or ProtectedInputKind.Competing)
                && (input.OpenedAt is null || input.OpenedAt < process.StartedAt)) { return new(ProtectedInputKind.Unknown); }
            return input;
        }
        finally { if (source.Get(sessionId) is null) { inputs.TryRemove(path, out _); } }
    }

    public bool Available => options.PlatformSupported && probe.Recent() is null;

    // Whether hello offers sessions.attach: replies are on and there is somewhere to stage files.
    public bool TakesAttachments => attachments is not null && Available;

    // peer: the device the request came from. A reply can only use attachments that device sent.
    public async Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default, DeliveryWatch? watch = null)
    {
        if (!Guid.TryParseExact(request.Request, "D", out var key))
        {
            return Refused("request must be a UUID");
        }
        if (request.ClaimGeneration == Guid.Empty) { return Refused("claim generation must be a nonempty UUID"); }
        if (string.IsNullOrWhiteSpace(request.Id) || request.Id.Length > 1024) { return Refused("a canonical session id is required"); }
        // r-0: a session whose input the inbox owns never takes console input (§6 exclusive inputOwner); nothing is read or typed.
        var inboxOwned = options.InputOwnership?.InboxOwns(request.Id) == true;
        const string Revoked = "the clear authorization changed; no remembered outcome can be disclosed";
        var authority = request.ClearAuthorization;
        if (!inboxOwned && authority is not null && !authority.Current()) return Refused(Revoked);
        // Signed relay redispatches use stable authority, while host-only callers retain
        // callback ownership. Neither path shares escrow with another authorization.
        var person = request.Intent == ReplyIntent.Steer;
        var owner = (peer ?? "", request.Id, authority?.Owner ?? (object?)request.ClearConfirmation, request.ClearDraftSource, request.ClearDraftFromScreen,
            request.ClearConfirmation is null || authority is not null ? null : request.IntentSource,
            request.ClearConfirmation is null ? ReplyIntent.Unknown : request.Intent, request.HandoffText,
            // The caller class: a refusal that shows a person the box is never replayed from the cache to anyone else (#804).
            person, person && !ReplyMailboxRouter.Internal(request) ? options.History?.Binding(request, peer ?? "") : null,
            Mailbox is not null && person && !ReplyMailboxRouter.Internal(request) ? ((string?, bool, bool)?)(request.Text, request.Attachments is { Count: > 0 }, request.Clear is not null) : null);
        var scope = request.ClaimGeneration is null ? null : source.Get(request.Id)?.Id ?? request.Id;
        (ReplyResult Value, bool Cache)? Historical()
        {
            var store = "mailbox";
            try
            {
                if (Mailbox?.Find(request, person, peer ?? "") is { } mailboxReceipt)
                { return (mailboxReceipt, mailboxReceipt.Outcome != AnswerOutcome.Refused); }
                store = "durable reply";
                var receipt = ReplyMailboxRouter.Internal(request) ? null : options.History?.Find(request, peer ?? "", person);
                return receipt is null ? null : (receipt, receipt.Outcome == AnswerOutcome.Delivered);
            }
            catch (Exception e)
            {
                return (new(AnswerOutcome.Unconfirmed, $"{store} history could not be checked ({e.GetType().Name}); retry the same UUID to recheck history, not a new reply") { KeyDisposition = ReplyKeyDisposition.NoKeysSent }, false);
            }
        }
        // Across a conversion to headless (§7.6): a retry of a request the console path remembers or recorded gets that outcome below,
        // never a second delivery through the inbox; only one it never saw goes to the inbox.
        // #8104 review: a caller whose authority lapsed (a lane send that saw the session console-owned at its last check) is not handed over:
        // the inbox takes a sender-less reply for a person's, and so urgent. It is stale and retried, then routed to the inbox as itself.
        if (inboxOwned && !requests.Knows(request.ClaimGeneration ?? key, scope) && Historical() is null)
        {
            if (request.StillCurrent?.Invoke() == false) { return new(AnswerOutcome.Stale, "the reply authorization changed before inbox handoff") { KeyDisposition = ReplyKeyDisposition.NoKeysSent }; }
            return options.InboxReply is { } inbox ? await inbox(request, peer, cancellationToken) : Refused(IInputOwnership.ConsoleRetired);
        }
        // A remembered or recorded outcome is disclosed only under a clear authorization that still holds, inbox-owned or not.
        if (inboxOwned && authority is not null && !authority.Current()) return Refused(Revoked);
        DeliveryTimeline? timeline = null;
        var result = await requests.Once(request.ClaimGeneration ?? key, watch, () => timeline = new DeliveryTimeline(options.Time, "reply", key, log),
            // An inbox-owned session reaches here only for a request the console path knew; should it be forgotten meanwhile, nothing is typed.
            // Ownership is asked again: a session converted to headless since the check above is never typed into.
            t => inboxOwned || options.InputOwnership?.InboxOwns(request.Id) == true ? Task.FromResult(Refused(IInputOwnership.ConsoleRetired))
                : options.History is { } history && person && !ReplyMailboxRouter.Internal(request)
                ? history.DeliverAsync(request, peer ?? "", () => DeliverAsync(request, key, peer ?? "", t, person))
                : DeliverAsync(request, key, peer ?? "", t, person), settled =>
            {
                var streak = StaleStreak(request.Id, key, settled.Outcome == AnswerOutcome.Stale);
                if (streak.Quiet) { if (timeline is not null) { timeline.Quiet = true; } return; }
                log($"reply {key.ToString()[..8]} to {Short(request.Id)}: {settled.Outcome.ToString().ToLowerInvariant()}{(settled.Reason is null ? "" : $" ({ReplyReasons.Shared(settled.Reason)})")}{streak.Note}");
            },
            recheck: prior => Task.FromResult(prior is { Outcome: AnswerOutcome.Unconfirmed, KeyDisposition: ReplyKeyDisposition.NoKeysSent } &&
                Mailbox?.Find(request, person, peer ?? "") is { Outcome: AnswerOutcome.Delivered } delivered ? delivered : null),
            owner: (key, owner), foreign: () => Task.FromResult(
                Refused("the request belongs to another sender, target or authorization; no remembered outcome can be disclosed; check the original reply before sending again")),
            scope: scope, historical: Historical);
        // Callback identity alone does not prove that its confirmation still permits disclosing escrow.
        var revoked = authority is not null ? !authority.Current()
            : result.Cleared is { } cleared && request.ClearConfirmation is { } confirmation
                && (request.Intent != ReplyIntent.Steer || confirmation(EscapedApproval.Shown(cleared.Text)) is not null);
        return revoked
            ? Refused(Revoked) with { KeyDisposition = result.KeyDisposition } : result;
    }

    // A lane retries a stale handoff about every 2 s with a new attempt UUID. Per target: the first StaleLogged in a row
    // are logged, the last of them naming the quiet; then one line per StaleEvery, each naming the first and latest attempt;
    // the run's end says how long it was. A stale run is a symptom to see once, not a log flood (tester log 2026-12-14).
    internal const int StaleLogged = 3, StaleEvery = 30;
    // How long a person's reply waits for an agent's delivery to finish typing into the same session before it is busy.
    internal static readonly TimeSpan PersonClaimPatience = TimeSpan.FromSeconds(30);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Count, Guid First)> staleRuns = new(StringComparer.Ordinal);

    (bool Quiet, string Note) StaleStreak(string target, Guid attempt, bool stale)
    {
        if (!stale)
        {
            return staleRuns.TryRemove(target, out var ended) && ended.Count > StaleLogged
                ? (false, FormattableString.Invariant($"; after {ended.Count} stale attempts in a row from {ended.First.ToString()[..8]}")) : (false, "");
        }
        // Ended sessions never end their run here; a bounded map loses only some log marks.
        if (staleRuns.Count >= 256 && !staleRuns.ContainsKey(target)) { staleRuns.Clear(); }
        var run = staleRuns.AddOrUpdate(target, _ => (1, attempt), (_, r) => (r.Count + 1, r.First));
        return run.Count < StaleLogged ? (false, "")
            : run.Count == StaleLogged ? (false, FormattableString.Invariant($"; {StaleLogged} in a row, later ones logged every {StaleEvery}th until one is not stale"))
            : run.Count % StaleEvery == 0 ? (false, FormattableString.Invariant($"; {run.Count} stale attempts in a row from {run.First.ToString()[..8]}"))
            : (true, "");
    }

    // Whether any key could have reached the session while a reply is delivered (docs/design/reply-deduplication.md "Preserve delivery outcomes").
    sealed class KeyTrack
    {
        public bool MayHaveBeenSent;
        // Only the reply's own keys can carry attachment paths; a composer clear never does.
        public bool ReplyMayHaveBeenSent;
        public Action Watch(Action? keysGoing) => () => { MayHaveBeenSent = ReplyMayHaveBeenSent = true; keysGoing?.Invoke(); };
    }

    async Task<ReplyResult> DeliverAsync(ReplyRequest request, Guid key, string peer, DeliveryTimeline timeline, bool person)
    {
        var track = new KeyTrack();
        var result = await DeliverCoreAsync(request, key, peer, timeline, track, person);
        // NoKeysSent only where the code proves no key went: every return before a typing attempt, and an attempt that reports KeysWent false. An
        // exception inside an attempt leaves it MayHaveBeenSent. Never inferred from the refusal or its reason.
        return result with { KeyDisposition = track.MayHaveBeenSent ? ReplyKeyDisposition.MayHaveBeenSent : ReplyKeyDisposition.NoKeysSent };
    }

    async Task<ReplyResult> DeliverCoreAsync(ReplyRequest request, Guid key, string peer, DeliveryTimeline timeline, KeyTrack track, bool person)
    {
        Typed typed;
        IReadOnlyList<ReplyAttachmentBinding>? bindings = null;
        ClearedComposer? cleared = null;
        try
        {
            if (!options.PlatformSupported) { return Refused("replying is not supported on this platform yet; reply at the machine"); }
            if (probe.Active() is { } active) { return Refused(active); }
            if (Replies.Check(request) is { } invalid) { return Refused(invalid); }
            if (request.HandoffText is not null && (request.StillCurrent is null || request.ClearConfirmation is not null))
            { return Refused("delivery handoff requires a fenced text-only reply and current queue capability"); }
            var refs = request.Attachments ?? [];
            if (refs.Count > 0 && attachments is null) { return FileRefused("this host does not take attachments; send the text alone, or attach at the machine"); }
            var session = source.GetForDelivery(request.Id);
            if (session is null) { return Stale("the session has ended"); }
            // Only Claude's handoff types attachments: their @path mentions are part of the fenced text (#7670 review).
            if (request.HandoffText is not null && refs.Count > 0 && session.Agent != AgentKind.Claude)
            { return FileRefused("delivery handoff requires a fenced text-only reply and current queue capability"); }
            if (request.QueueSubmit && !QueueSubmitPolicy.CanEnqueue(session.Agent, DeliveryTerminalKind.Unknown, request.Sender is { Owner: true }))
            { return Refused("native queue submission is unverified for this adapter and terminal"); }
            if (request.ClearConfirmation is not null && (request.Intent != ReplyIntent.Steer || session.Agent != AgentKind.Copilot))
            { return Refused("only a confirmed person's Copilot reply may clear the composer"); }
            if (session.Agent is not (AgentKind.Copilot or AgentKind.Claude or AgentKind.Codex))
            {
                return Refused($"replying is not supported for {session.Agent.ToString().ToLowerInvariant()} yet; reply at the machine");
            }
            // Owner priority (m125): a person's direct reply waits out an agent's delivery that is typing; agent text yields to it.
            var waits = person && request.HandoffText is null;
            if (!(waits ? await gate.ClaimForPersonAsync(session.Id, key, PersonClaimPatience)
                : !person && request.Sender is not { Owner: true } ? gate.TryClaimYielding(session.Id, key) : gate.TryClaim(session.Id, key)))
            { return Busy(); }
            Claim? claim = null;
            try
            {
                if (waits)
                {
                    // The wait may have outlived the session or its process: deliver to the session as it is now.
                    if (source.GetForDelivery(request.Id) is not { } now || now.Id != session.Id || now.Agent != session.Agent) { return Stale("the session has ended"); }
                    session = now;
                }
                if (session.Question is { } asking) { return Asking(asking); }
                if (LaunchHeld?.Invoke(session.Id) is { } held) { return Refused(held); }
                if (Mailbox?.Route(request, person, session, peer, source, guard) is { } mailed) { return mailed; }
                if (refs.Count > 0)
                {
                    (claim, var problem) = attachments!.Claim(peer, refs);
                    if (problem is not null) { return FileRefused(problem); }
                }
                // The injector proved nothing typed: taken before any fallible log, keeping a cleared composer's evidence.
                void NothingTyped()
                {
                    track.ReplyMayHaveBeenSent = false;
                    track.MayHaveBeenSent = cleared is not null;
                }
                var outcome = session.Agent == AgentKind.Copilot
                    ? await CopilotAsync(session, request.Text ?? "", claim, timeline, request.RequireIdle, request.StillCurrent,
                        request with { KeysGoing = track.Watch(request.KeysGoing) }, value => { cleared = value; track.MayHaveBeenSent = true; }, NothingTyped)
                    : await AgentAsync(session, request.Text ?? "", claim, timeline, request.RequireIdle, request.StillCurrent, track.Watch(request.KeysGoing), request.RequireEmptyBox, request.HandoffText, request.QueueSubmit, request.Request, NothingTyped, request.LimitHandoff, request.RefreshStillCurrent, person);
                track.ReplyMayHaveBeenSent = outcome.KeysWent;
                track.MayHaveBeenSent = outcome.KeysWent || cleared is not null;
                if (outcome.Result is { } result) { return result with { Cleared = cleared }; }
                typed = outcome.Typed!;
                if (claim is not null && session.Agent is AgentKind.Copilot or AgentKind.Claude)
                {
                    bindings = [.. refs.Select((attachment, i) => new ReplyAttachmentBinding
                    {
                        Id = attachment.Id, Ref = "@" + claim.Staged[i],
                    })];
                }
            }
            finally
            {
                // Typed, even in part: the files are the agent's now. Not typed: the staged
                // copies go, and the attachments stay for another try.
                if (claim is not null)
                {
                    if (track.ReplyMayHaveBeenSent) { attachments!.Consume(claim); }
                    else { attachments!.Release(claim); }
                }
                gate.Release(session.Id, key);
            }
        }
        catch (Exception e)
        {
            var phase = track.MayHaveBeenSent ? "after keys may have been sent" : "before typing";
            return Failed(track.MayHaveBeenSent ? AnswerOutcome.Unconfirmed : AnswerOutcome.Refused,
                $"reply {key.ToString()[..8]} to {Short(request.Id)} failed {phase}", e) with
            {
                Cleared = cleared,
            };
        }

        // The session is free again once the keys have gone: a question it asks next can be
        // answered while this waits for the prompt to be taken, which for a busy session can
        // be a while.
        ReplyResult confirmed;
        try { confirmed = await typed.Confirm(); }
        catch (Exception e) { confirmed = Failed(AnswerOutcome.Unconfirmed, $"reply {key.ToString()[..8]} to {Short(request.Id)} could not be checked", e); }
        Measure(key, request.Id, typed.Seen, timeline, confirmed);
        return confirmed with { Cleared = cleared, Attachments = confirmed.Outcome == AnswerOutcome.Delivered ? bindings : null };
    }

    // One line for each reply that reached its confirmation, to measure why replies go
    // unconfirmed (#1025): ids, the agent, whether the session was working when the keys went,
    // when they had all gone, when the agent recorded the reply (its own time, or ~ the host's
    // when its record has none, or never), the timeout, and the outcome, in ms after receipt as
    // the timings line is. Never the reply's words. One that timed out unrecorded is then watched
    // for LateWatch more, and a second line says when it was recorded after all, if it was.
    void Measure(Guid key, string sessionId, Seen seen, DeliveryTimeline timeline, ReplyResult result)
    {
        var id = key.ToString()[..8];
        var (typedAt, working, recorded) = timeline.Stages();
        var when = recorded is { } r ? Ms(r) : seen.At is { } s ? $"~{Ms(s)}" : "never";
        log(FormattableString.Invariant($"reply {id} to {Short(sessionId)} confirm: {seen.Agent.ToString().ToLowerInvariant()}, {(working ? "working" : "idle")}, typed {(typedAt is { } t ? Ms(t) : "?")}, recorded {when}, timeout {options.ConfirmTimeout.TotalSeconds:0} s, {result.Outcome.ToString().ToLowerInvariant()}"));
        // Not awaited: a recovery ends and resumes a session, which no reply waits for.
        if (Measured is { } measured && !seen.Ended) { _ = Task.Run(() => measured(sessionId, seen.Agent, working, typedAt, result.Outcome)); }
        if (result.Outcome == AnswerOutcome.Unconfirmed && recorded is null && seen.At is null && !seen.Ended && options.LateWatch > TimeSpan.Zero)
        {
            _ = Task.Run(() => WatchLateAsync(id, seen, timeline));
        }

        static string Ms(long ms) => ms.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    // Looks for the reply's prompt now and then, never claiming it: the outcome stands, and this
    // only says how late the record came. A prompt of the same words typed since, at the machine
    // or by another reply, reads as this one: rare, and only ever early in the measure.
    async Task WatchLateAsync(string id, Seen seen, DeliveryTimeline timeline)
    {
        var started = options.Time.GetTimestamp();
        try
        {
            while (options.Time.GetElapsedTime(started) < options.LateWatch)
            {
                await Task.Delay(options.LateLook, options.Time, Stopping).ConfigureAwait(false);
                seen.Observe();
                if (seen.Find() is (true, var at))
                {
                    seen.Advance();
                    var ms = timeline.After(at) is { } agent ? agent.ToString(System.Globalization.CultureInfo.InvariantCulture) : FormattableString.Invariant($"~{timeline.Elapsed()}");
                    log($"reply {id} late: recorded {ms}");
                    return;
                }
            }
            log(FormattableString.Invariant($"reply {id} late: not recorded within {options.LateWatch.TotalSeconds:0} s more"));
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            // Never rethrown: this task has no one awaiting it, and measures only. Unreadable relinquishes any recovery Enter.
            seen.Advance();
            log($"reply {id} late: its transcript could not be read ({e.GetType().Name})");
        }
    }

    // What a reply's confirmation saw of it, for its measurement (#1025): its agent; when the host
    // found the reply's own prompt, in ms after receipt (whatever the outcome then), or null;
    // whether the session ended first; and how to look for that prompt again, without taking it.
    sealed class Seen(AgentKind agent, Func<(bool Found, DateTimeOffset? At)> find)
    {
        public AgentKind Agent => agent;
        public Func<(bool Found, DateTimeOffset? At)> Find => find;
        public long? At { get; set; }
        public bool Ended { get; set; }
        // Latched by the confirmation wait and the late watch alike (another thread): the transcript grew, shrank, was
        // replaced or could not be read, or the reply was seen recorded. Never cleared, even if the file is put back later.
        volatile bool advanced;
        public bool Advanced => advanced;
        public void Advance() => advanced = true;
        // A lane handoff's recovery fence (the transcript still exactly as before the keys), or null: nothing to latch.
        public Func<bool>? Unchanged { get; set; }
        public void Observe() { if (Unchanged?.Invoke() == false) { Advance(); } }
    }

    // What a reply that went is confirmed by, and what its confirmation saw.
    sealed record Typed(Func<Task<ReplyResult>> Confirm, Seen Seen);

    // KeysWent: some or all of the reply may have reached the session, whatever the result.
    sealed record Attempt(ReplyResult? Result, Typed? Typed, bool KeysWent = false);

    // The lane's fence reads a screen snapshot only a few seconds old, and the checks before the typing turn can outlast it
    // (live, Dec 15: 4-6 s), which read every retry of an owner's reply as stale until someone typed in the window.
    // A refresh that fails leaves the snapshot to age out, so the fence fails closed as before.
    async Task RefreshFenceAsync(Func<Task>? refresh)
    {
        if (refresh is null) { return; }
        try { await refresh(); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"lane fence refresh failed ({e.GetType().Name})"); }
    }

    async Task<Attempt> CopilotAsync(Session session, string text, Claim? claim, DeliveryTimeline timeline, bool requireIdle, Func<bool>? stillCurrent,
        ReplyRequest request, Action<ClearedComposer> rememberClear, Action? nothingTyped = null)
    {
        // The session id names a folder; only the agent's own id shape is accepted.
        if (!Guid.TryParseExact(session.Id, "D", out _)) { return Done(Refused("the session's id is not a Copilot session id")); }
        var transcript = Path.Combine(options.CopilotHome, "session-state", session.Id, "events.jsonl");
        if (session.ProcessId is not { } pid) { return Done(Refused("the session's process is not known; reply at the machine")); }
        var process = stillCurrent is null && request.ClearConfirmation is null ? null : source.ProcessOf(session.Id);
        var target = processes.GetAgentProcesses(AgentKind.Copilot).FirstOrDefault(p => p.Id == pid);
        if (target is null) { return Done(Stale("the session's process has ended")); }
        if (guard.Refuse(pid) is { } refused) { return Done(Refused(refused)); }
        IReadOnlyList<string> staged = [];
        if (claim is not null)
        {
            if (Stage(claim, "Copilot") is { } failed) { return Done(failed); }
            staged = claim.Staged;
            if (CopilotReply.WithAttachments(text, staged) is not { } line)
            {
                return Done(FileRefused("an attachment's path has a space in it, which Copilot cannot take as an attachment; attach at the machine"));
            }
            text = line;
        }
        var (keys, words) = CopilotReply.Plan(text);
        // The input box is read before the reply waits for its turn, so one that already has
        // words in it, or is in shell mode, is refused at once; and read again, and held to,
        // once the turn has come (#825). Only a box seen with words in it, or in shell mode, is
        // refused here: a screen without one may be asking something (a permission prompt, or
        // the folder-trust question before a transcript exists), which the checks in the turn
        // name better, and still refuse before any key.
        // A box drawn whole that cannot be placed, such as one over a turn's row that shows
        // neither of its hints between tool calls, is read again for a moment before the turn
        // rather than refused at once (#6307); nothing is typed meanwhile, and one that is
        // still unplaceable is refused by the read in the turn as before. The moment is elapsed
        // time, reads included, so a slow read cannot stretch it, and a zero poll cannot spin.
        var screen = await InputBoxAsync(pid);
        var patienceFrom = options.Time.GetTimestamp();
        while (screen is { Box: null, Seen: false, State.Complete: true } && request.ClearConfirmation is null
            && stillCurrent is null && request.HandoffText is null)
        {
            var left = options.UnreadableBoxPatience - options.Time.GetElapsedTime(patienceFrom);
            if (left <= TimeSpan.Zero) { break; }
            var poll = options.PollInterval > TimeSpan.Zero ? options.PollInterval : TimeSpan.FromMilliseconds(50);
            await Task.Delay(poll < left ? poll : left, options.Time);
            left = options.UnreadableBoxPatience - options.Time.GetElapsedTime(patienceFrom);
            if (left <= TimeSpan.Zero) { break; }
            try { screen = await InputBoxAsync(pid).WaitAsync(left, options.Time); }
            // The read may still own the worker's semaphore; never take the typing turn behind it.
            catch (TimeoutException) { return Done(Unverified(request, screen.Problem!)); }
        }
        if (screen is { Seen: true, Problem: { } early } && request.ClearConfirmation is null) { return Done(Unverified(request, early, screen.State)); }
        // Caught up before the typing turn is taken, so the first reply to a session with a
        // long transcript reads it without holding up every other delivery; the read in the
        // turn only covers what has been written since.
        var input = inputs.GetOrAdd(transcript, path => new CopilotInput(path));
        input.Read();

        // One delivery typed at a time across sessions, and the last checks are made once its
        // turn has come, not when it arrived.
        timeline.Checked();
        await gate.WaitToTypeAsync();
        timeline.Turn();
        long from;
        InjectionResult result;
        bool working;
        var sent = SubmitKey.Enter;
        var steered = false;
        Func<CopilotInputBoxState, (SubmitKey Key, bool Idle)?>? choose = null;
        const string retryChangedReason = "the retry is no longer current, so nothing was typed";
        var retryChanged = false;
        string? Freshness()
        {
            if (stillCurrent?.Invoke() != false) return null;
            retryChanged = true;
            return retryChangedReason;
        }
        Func<bool, string?>? finalEffect = null;
        JsonlMark? boundary = null;
        try
        {
            await RefreshFenceAsync(request.RefreshStillCurrent);
            if (Freshness() is { } stale) { return Done(Stale(stale)); }
            if (probe.Active() is { } active) { return Done(Refused(active)); }
            var now = source.GetForDelivery(session.Id);
            if (now is null) { return Done(Stale("the session has ended")); }
            if (now.Question is { } asking) { return Done(Asking(asking)); }
            bool MayWait(Session live) => requireIdle && request.AllowBackgroundWait && SubmitGuard.BackgroundWaitCandidate(live);
            if (requireIdle && now.Status != SessionStatus.Idle && !MayWait(now))
            {
                return Done(Refused("the session is no longer idle, so the agent message was not typed") with { Refusal = ReplyRefusal.Busy });
            }
            // Again once its turn has come: a launch of it may have begun meanwhile.
            if (LaunchHeld?.Invoke(session.Id) is { } held) { return Done(Refused(held)); }
            working = now.Status == SessionStatus.Working;
            // The transcript, read now, may be ahead of the session source: a question asked a
            // moment ago is there first, and a subagent's is only there. One that cannot be
            // read cannot say nothing is asking.
            var before = input.Read();
            // Copilot (1.0.105, seen live) writes events.jsonl only with the first prompt, and
            // registers its session (inuse.<pid>.lock) while its folder-trust question may still
            // be on screen. So a session with no transcript yet may be asking that, where typed
            // words are dropped and Enter answers "Yes": a reply to one on the test VM trusted
            // the folder. The window says which: the trust question is drawn in place of the
            // prompt's box and footer, never beside them (1.0.105 to 1.0.107, seen live), so a
            // reply goes only when the box and footer are on screen and no startup question is
            // (#1018); otherwise it is held, with words for the phone, and nothing is typed. The
            // keys themselves are still held to those rows by the worker (#825).
            var noTranscriptYet = !before.Readable && NotYetWritten(transcript, now);
            if (noTranscriptYet)
            {
                if (await FirstReplyHoldAsync(pid, "Copilot", input, target.StartedAt) is { } hold) { return Done(Refused(hold)); }
                before = input.Read();
                noTranscriptYet = !before.Readable && NotYetWritten(transcript, now);
                if (!before.Readable && !noTranscriptYet) { return Done(Refused("the session's transcript could not be read, so nothing is typed; reply at the machine")); }
            }
            else if (!before.Readable) { return Done(Refused("the session's transcript could not be read, so nothing is typed; reply at the machine")); }
            if (before.Resumed)
            {
                return Done(Refused("the session was resumed in a new Copilot while a question or approval was open, and its window may still show it, where a reply would answer it; answer or dismiss it at the machine (or type there), then reply") with { Refusal = ReplyRefusal.Asking });
            }
            if (before.Asking && !noTranscriptYet) { return Done(Asking()); }
            from = before.ScannedTo;
            // Which file was read to that boundary: a same-length replacement is not a transcript
            // a failed reply's cleanup may still trust (#3153 review).
            boundary = JsonlMark.Of(transcript, from);
            // Typed only into Copilot's input box, empty and outside shell mode, as the screen
            // shows it now: words left in it would go with the reply, and in shell mode Enter runs
            // what it holds as a shell command. The keys are held to those rows (KeySend.Expect),
            // so words typed at the machine, or shell mode entered, after this read and before the
            // first key, stop them in the worker, with nothing typed (#825). Their Enter is a send
            // of its own, held to the box's bottom edge: a box that moved or went (a dialog drawn
            // in its place while the words were typed) gets no Enter, and the words stay in it.
            var (box, problem, _, state) = await InputBoxAsync(pid);
            Func<string?>? clearFence = null;
            if (box is null)
            {
                if (request.ClearConfirmation is null) { return Done(Unverified(request, problem!, state)); }
                (box, problem, clearFence) = await ClearComposerAsync(session, pid, process, input, request, state, rememberClear, Freshness);
                if (box is null) { return Done(retryChanged ? Stale(retryChangedReason) : Unverified(request, problem!)); }
            }
            if (requireIdle && !SubmitGuard.Ready(now, state, request.AllowBackgroundWait))
            { return Done(Refused("the session is generating or its background wait is not positively verified") with { Refusal = ReplyRefusal.Busy }); }
            // Both are held to the footer's mode too, in the same read: the box's rows read the same
            // empty, in vim's normal mode, or in shell mode holding only a space ('!' then a space),
            // and only the footer under them says which. The footer must still be there, and show
            // neither mode; and before the Enter, the box's text must not start with '!' (#843
            // review). What is left is the moment between the worker's read and the CLI taking
            // the key, which no read can close.
            var line = keys.Sends.Single();
            var footer = box.Rows[^1].Row + 1;
            ScreenRowCheck[] mode =
            [
                new(footer, ScreenCheck.WithAny, CopilotInputBoxReader.FooterSigns),
                new(footer, ScreenCheck.WithoutParts, CopilotInputBoxReader.UnsafeFooter),
                // Under 80 columns a turn's row has no mode labels to check, so a turn that starts
                // after the read is refused too, as one running at the read is (Trust's #843
                // re-review).
                .. CopilotInputBoxReader.Narrow(box) ? [new ScreenRowCheck(footer, ScreenCheck.WithNone, CopilotInputBoxReader.TurnSigns)] : Array.Empty<ScreenRowCheck>(),
                // Still at the bottom: nothing but blank rows under the footer, as the reader
                // required. Rows that read like the box and its footer can be printed above the
                // real ones (a draft in them, or a dialog in their place); with only the box and
                // footer rows held, a screen that grew that under them passed (#843 review).
                new(footer + 1, ScreenCheck.BlankFrom, []),
            ];
            // The Enter is checked with the words already in the box, so it holds the box-holding form of the same evidence.
            ScreenRowCheck[] idle = requireIdle ? SubmitGuard.IdleChecks(state, footer) : [];
            ScreenRowCheck[] heldIdle = requireIdle ? SubmitGuard.IdleChecks(state, footer, held: true) : [];
            keys = new KeyPlan(
            [
                line with { Submit = SubmitKey.None, EnterDelayMs = 0, PauseAfterMs = line.EnterDelayMs, Expect = box.Rows, Checks = [.. mode, .. idle] },
                new KeySend("", request.QueueSubmit ? QueueSubmitPolicy.Inputs[session.Agent].Enqueue ?? throw new InvalidOperationException("No native enqueue mapping.") : line.Submit, 0, line.PauseAfterMs, [box.Rows[^1]], [.. mode, .. heldIdle, new(box.Rows[1].Row, ScreenCheck.NotStartingWith, CopilotInputBoxReader.Bang)]),
            ]);
            if (stillCurrent is not null)
            {
                string? FinalEffect(bool readiness = true)
                {
                    if (probe.Active() is not null || LaunchHeld?.Invoke(session.Id) is not null || guard.Refuse(pid) is not null)
                        return Changed();
                    if (source.GetForDelivery(session.Id) is not { Agent: AgentKind.Copilot, Question: null } live
                        || readiness && ((request.HandoffText is null || requireIdle) && live.Status != SessionStatus.Idle && !MayWait(live) || requireIdle && !SubmitGuard.Ready(live, state, request.AllowBackgroundWait))
                        || live.Status is not (SessionStatus.Idle or SessionStatus.Working)
                        || live.ProcessId != pid || process is not { StartedAt: not null } || source.ProcessOf(session.Id) != process
                        || !processes.GetAgentProcesses(AgentKind.Copilot).Any(p => p.Id == pid && p.StartedAt == process.StartedAt))
                        return Changed();
                    var latest = input.Read();
                    // A session launched with no prompt has no transcript until its first one: the same not-yet-written proof the
                    // first-reply hold above accepted, not a changed target (a lane retry to it was stale until a person typed there).
                    if (latest.Readable ? latest.Asking || latest.Resumed : !(noTranscriptYet && from == 0 && NotYetWritten(transcript, live))) return Changed();
                    return Freshness();
                    string Changed() { retryChanged = true; return retryChangedReason; }
                }
                finalEffect = FinalEffect;
                keys = keys with { Proceed = () => FinalEffect() };
                if (FinalEffect() is { } changed) { return Done(Stale(changed)); }
            }
            if (request.ClearConfirmation is not null)
            {
                clearFence ??= () => request.Intent == ReplyIntent.Steer ? null : "only a person's reply may clear the composer";
                var previous = keys.Proceed;
                keys = keys with { Proceed = () => previous?.Invoke() ?? clearFence() };
                if (keys.Proceed() is { } changed) { return Done(Refused(changed)); }
            }

            if (request.HandoffText is { } handoff)
            {
                if (keys.Proceed?.Invoke() is { } changed) { return Done(Stale(changed)); }
                if (request.LimitHandoff?.Invoke(CopilotInputBoxReader.Fit(box)) == false)
                { return Done(Refused("the message is too large to verify in the visible composer; widen the window before delivery")); }
                words = InjectableText.Collapse(handoff());
                var provisional = keys.Sends[1].Submit;
                // #6154: the key is chosen after the paste (a turn can start or end during it); only lane urgency steers, once a
                // minute, spent on the Enter actually sent. Idle needs status and screen to agree; this pre-paste key is provisional.
                if (!requireIdle && source.GetForDelivery(session.Id) is { Status: SessionStatus.Idle or SessionStatus.Working } current)
                {
                    var owner = request.Sender is { Owner: true };
                    provisional = QueueSubmitPolicy.Select(AgentKind.Copilot, DeliveryTerminalKind.Unknown,
                        SubmitGuard.Ready(current, state, allowWorkingWait: false), true, request.Urgent, owner) ?? provisional;
                    choose = box =>
                    {
                        if (source.GetForDelivery(session.Id) is not { Status: SessionStatus.Idle or SessionStatus.Working } fresh)
                        { sent = provisional; return null; }
                        var ready = SubmitGuard.Ready(fresh, box, allowWorkingWait: false);
                        var ownerSteer = request is { Urgent: true, Sender.Owner: true };
                        var key = ownerSteer ? SubmitKey.Enter : QueueSubmitPolicy.Choose(Steers, session.Id, AgentKind.Copilot, DeliveryTerminalKind.Unknown,
                            ready, true, urgent: request.Urgent, owner) ?? provisional;
                        var queued = QueueSubmitPolicy.CanEnqueue(AgentKind.Copilot, DeliveryTerminalKind.Unknown, owner);
                        steered = !ownerSteer && request.Urgent && !ready && key == SubmitKey.Enter && queued;
                        sent = key;
                        // Owner urgent means Enter now; other sends retain their idle checks and steer budget.
                        return (key, !ownerSteer && ready && key == SubmitKey.Enter && (queued || !request.Urgent));
                    };
                }
                sent = provisional;
                keys = keys with { Sends = [keys.Sends[0] with { Text = words }, keys.Sends[1] with { Submit = provisional }] };
            }
            timeline.InjectStart();
            try
            {
                request.KeysGoing?.Invoke();
                // A box read empty under its hint may be a torn redraw holding a draft: its Enter waits for the box to read back exactly the words.
                result = request.HandoffText is null && box.Hint.Length == 0 ? await injector.InjectAsync(pid, keys) :
                    await InjectHandoffAsync(session.Id, pid, keys, request.HandoffText is null ? line.Text : words, requireIdle, request.AllowBackgroundWait, choose, box.Hint);
                if (result.Status == InjectionStatus.NothingTyped) { nothingTyped?.Invoke(); }
                // A steer that sent no Enter (refused before, interrupted after the paste, or stopped at the final fence) is refunded.
                if (steered && (result.Status == InjectionStatus.NothingTyped || result.SubmitWritten == false)) { Steers.Refund(session.Id); }
            }
            catch (Exception e)
            {
                return new Attempt(Failed(AnswerOutcome.Unconfirmed, $"reply delivery to {Short(session.Id)} is uncertain after an injector failure; no background recovery will type further keys", e), null, KeysWent: true);
            }
            finally { timeline.InjectEnd(); }
            // A Ctrl+Q attempt may reclaim a proven unsent paste, but must never recover with Enter.
            if (request.HandoffText is not null && result.Status == InjectionStatus.Interrupted)
                return new Attempt(Unconfirmed($"{DeliveryReasons.Of(result.Detail)}; the interrupted lane will verify the composer at safe points")
                    with { ResumeHandoff = ResumeHandoff(session, request, words, result, finalEffect ?? (_ => "recovery authority unavailable"), () => Recorded(),
                        clearOnly: sent == SubmitKey.Queue) }, null, KeysWent: true);
            if (stillCurrent is null && result.Status == InjectionStatus.Interrupted
                && !result.Detail.Contains("console closed", StringComparison.Ordinal))
            {
                await ClearCopilotAsync(session, target, transcript, from, boundary, words, result);
            }
        }
        finally { gate.DoneTyping(); }

        // Before the log line, which writes a file: the client hears it as soon as it can.
        if (result.Status == InjectionStatus.Typed) { timeline.Typed(working); }
        log($"typed a reply into {Short(session.Id)} (pid {pid}){(staged.Count > 0 ? $" with {staged.Count} attachment(s)" : "")}: {keys.Describe()} -> {result.Status} {result.Detail}");
        bool Matches(string recorded) => request.HandoffText is not null
            ? string.Equals(words, recorded, StringComparison.Ordinal) : CopilotReply.Matches(words, recorded);
        // A Ctrl+Q send is taken only when the transcript records it as queued (host-replies.md).
        bool Took(CopilotPrompt p) => Matches(p.Content) && (sent != SubmitKey.Queue || p.Delivery == "queued");
        Seen? watched = null;
        return result.Status switch
        {
            InjectionStatus.NothingTyped when retryChanged => Done(Stale(retryChangedReason)),
            InjectionStatus.NothingTyped => Done(Refused(result.Detail == WorkerInjector.ScreenChanged
                ? "Copilot's input box changed just as the reply was to be typed, so nothing was typed; try again, or reply at the machine"
                : DeliveryReasons.Of(result.Detail))),
            InjectionStatus.Interrupted when result.Detail == WorkerInjector.ScreenChangedPartway =>
                new Attempt(Unconfirmed("reply delivery is uncertain after the input box changed; automatic recovery has ended and will not type further keys"), null, KeysWent: true),
            InjectionStatus.Interrupted => new Attempt(Unconfirmed($"{DeliveryReasons.Of(result.Detail)}; part of the reply may have reached the session"), null, KeysWent: true),
            _ => Typing(AgentKind.Copilot, () =>
                {
                    var since = CopilotPrompts.Since(transcript, from);
                    // The late watch's look: anything it sees past `from`, or a transcript it cannot read, relinquishes the Enter too;
                    // the fail-closed fence then runs after the scan, so even an unfinished line it read is still there to be seen.
                    if (!since.Readable || since.ScannedTo > from || since.Prompts.Count > 0) { watched?.Advance(); }
                    watched?.Observe();
                    return FirstOf(since.Prompts, Took, p => p.At);
                },
                async seen =>
                {
                    // A lane handoff fences every look, so a transcript changed and put back still relinquishes its Enter.
                    if (request.HandoffText is not null) { (watched, seen.Unchanged) = (seen, () => Unchanged(hook: false)); }
                    return Resumable(await ConfirmAsync(transcript, from, Took, staged, timeline, seen), seen);
                }),
        };

        // Enter went but the transcript never advanced: the lane may press one more fenced Enter on its own whole text (owner Q2, Dec 6).
        ReplyResult Resumable(ReplyResult confirmed, Seen seen) => request.HandoffText is null || confirmed.Outcome != AnswerOutcome.Unconfirmed || seen.Ended
            ? confirmed
            : finalEffect is null || sent == SubmitKey.Queue || seen.Advanced
            // A busy session queues what it is sent and clears the box: only an idle session can have kept the text.
            || source.GetForDelivery(session.Id) is not { Status: SessionStatus.Idle, Question: null } || !Unrecorded()
            // #6858: no recovery Enter here, but the agent may yet submit what it queued: the lane reads the transcript, keyless.
            ? confirmed with { Recorded = Keyless() }
            : confirmed with { ResumeHandoff = ResumeHandoff(session, request, words, result, finalEffect, () => Recorded(seen), () => Unrecorded() && !seen.Advanced) };
        // #6110: the lane's own words recorded since `from`, whichever Enter sent them: a parked send the agent took is delivered.
        // Prompts are recorded in order, so another prompt first, the session's end or an unreadable transcript means never.
        bool? Recorded(Seen? latch = null)
        {
            var since = CopilotPrompts.Since(transcript, from);
            // MSGREL-4A: whatever this scan saw past `from` gives up the whole handoff's Enter before Unrecorded() measures,
            // so a file put back between the two still relinquishes (r4831281962); ScannedTo stops before an unfinished line.
            if (!since.Readable || since.ScannedTo > from || since.Prompts.Count > 0 || (latch is not null && Jsonl.Length(transcript) != from)) { latch?.Advance(); }
            return Verdict(since);
        }
        // Only the first prompt past `from` can be ours: a later identical one (a person's copy) never delivers it.
        bool? Verdict(CopilotPromptsSince since) =>
            since.Prompts.Count > 0 ? Took(since.Prompts[0]) : since.SessionEnded || !since.Readable ? false : null;
        // #6858: the lane's keyless probe resumes each read where the last found no prompt, so a day's watch rereads no tail;
        // its first answer is final, so a later read never turns a "never" into delivered.
        Func<bool?> Keyless()
        {
            var start = from;
            bool? final = null;
            var gate = new object();
            return () =>
            {
                lock (gate)
                {
                    if (final is not null) { return final; }
                    var since = CopilotPrompts.Since(transcript, start);
                    final = Verdict(since);
                    if (final is null) { start = since.ScannedTo; }
                    return final;
                }
            };
        }
        // Any advance or replacement since `from` relinquishes that Enter, as for a failed reply's cleanup (#3153).
        // Measured on the stream it validated, so an append between the two cannot pass; any read error fails closed.
        bool Unrecorded() => Unchanged(hook: true);
        bool Unchanged(bool hook)
        {
            if (boundary is null) { return false; }
            try
            {
                using var stream = Jsonl.Open(transcript);
                if (stream is null) { return false; }
                if (hook) { TranscriptOpened?.Invoke(); }
                return boundary.Holds(stream) && stream.Length == from;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        static Attempt Done(ReplyResult r) => new(r, null);
    }

    async Task ClearCopilotAsync(Session session, AgentProcess process, string transcript, long from, JsonlMark boundary, string words, InjectionResult write)
    {
        if (process.StartedAt is null || (write.SubmitWritten ?? write.EnterWritten) != false
            || write.TextWritten is not { } length || length <= 0 || length > words.Length) return;
        var owned = words[..length];
        if (write.TextFingerprint != InjectionResult.Fingerprint(owned)) return;
        using var expiry = new CancellationTokenSource(options.SubmitPatience, options.Time);
        using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(Stopping, expiry.Token);
        try
        {
            if (Proceed() is not null) return;
            var (_, _, _, box) = await InputBoxAsync(process.Id, cleanup.Token);
            // Any empty, unsafe or ambiguous observation relinquishes ownership permanently.
            if (box is not { Main: true, Complete: true, Shell: false, Working: false,
                Vim: not CopilotVimMode.Normal, Content.Length: > 0, Lines: 1 }) return;
            // Keep typed leading spaces: only the renderer's glyph and one padding space may go.
            var row = box.Rows[1].Text;
            if (row != "\u2503 " + owned && row != "\u276F " + owned) return;
            var footer = box.Rows[^1].Row + 1;
            // Still inside the original typing slot: one guarded clear, never Enter.
            var plan = new KeyPlan([new("\u0005\u0015", false, 0, 0, box.Rows,
            [
                new(footer, ScreenCheck.WithAny, CopilotInputBoxReader.FooterSigns),
                new(footer, ScreenCheck.WithoutParts, CopilotInputBoxReader.UnsafeFooter),
                new(footer, ScreenCheck.WithNone, CopilotInputBoxReader.TurnSigns),
                new(footer + 1, ScreenCheck.BlankFrom, []),
            ])]) { Proceed = Proceed };
            var result = await injector.InjectAsync(process.Id, plan, cleanup.Token);
            log($"reply cleanup to {Short(session.Id)}: {length} proven characters, clear {result.Status}");
        }
        catch (OperationCanceledException) when (cleanup.IsCancellationRequested) { }
        catch (Exception e) { log($"reply cleanup to {Short(session.Id)} ended: {e.GetType().Name}; delivery uncertain"); }

        string? Proceed() => !cleanup.IsCancellationRequested
            && processes.GetAgentProcesses(AgentKind.Copilot).Any(p => p.Id == process.Id && p.StartedAt == process.StartedAt)
            && probe.Active() is null && guard.Refuse(process.Id) is null && LaunchHeld?.Invoke(session.Id) is null
            && source.GetForDelivery(session.Id) is { Agent: AgentKind.Copilot, Status: SessionStatus.Idle, Question: null } live && live.ProcessId == process.Id
            && inputs.TryGetValue(transcript, out var input)
            // Any transcript advance relinquishes ownership, including before the worker's keys.
            // ScannedTo moves only at a newline, so the file's own length must still be the
            // boundary too: a record written without its newline yet is an advance; and it must
            // still be the file read to it (#3153 review).
            && (input.Read() is { Readable: true, Asking: false, Resumed: false } latest && latest.ScannedTo == from
                    && Jsonl.Length(transcript) == from && Unreplaced()
                || from == 0 && NotYetWritten(transcript, live))
                ? null : "failed reply cleanup is no longer safe";

        bool Unreplaced()
        {
            using var stream = Jsonl.Open(transcript);
            return stream is not null && boundary.Holds(stream);
        }
    }

    // Why a reply to a Copilot session with no transcript yet must wait, or null when its window
    // shows the prompt's box with no startup question over it (#1018), or its own transcript
    // proves activity since this process started. Composer safety is checked separately.
    async Task<string?> FirstReplyHoldAsync(int pid, string label, CopilotInput input, DateTimeOffset? startedAt)
    {
        bool Active() => startedAt is { } at && new CopilotInput(input.Path, at).Read().StartedSince(at);
        ConsoleScreen screen;
        try { screen = await injector.ReadScreenAsync(pid); }
        catch (Exception e)
        {
            log($"could not read the screen of pid {pid} for a first reply: {e.GetType().Name}: {e.Message}");
            return Active() ? null : FirstReplyWords.ScreenUnreadable;
        }
        if (screen.Rows is not { } rows) { return Active() ? null : FirstReplyWords.ScreenUnreadable; }
        switch (StartupQuestions.Read(rows))
        {
            case StartupQuestion.None: break;
            case StartupQuestion.Trust: return FirstReplyWords.AskingTrust(label, answerableFromHere: false);
            default: return FirstReplyWords.AskingAtMachine(label);
        }
        // The box drawn at the bottom over its footer, whatever it holds: a draft or shell mode
        // is named by the check that types, which comes next.
        return SubmitGuard.ReadCopilot(rows) is { Seen: true } or { Box: not null } || Active() ? null : FirstReplyWords.NoInputBox;
    }

    // Copilot's input box, as the session's screen shows it now, or why no reply can be typed
    // into it: a screen that cannot be read cannot say the box is empty.
    async Task<SubmitScreen> InputBoxAsync(int pid, CancellationToken cancellationToken = default)
    {
        ConsoleScreen screen;
        try { screen = await injector.ReadScreenAsync(pid, cancellationToken); }
        catch (Exception e) { return new(null, Logged($"could not read the screen of pid {pid} for a reply", e), false, null); }
        if (screen.Rows is not { } rows) { return new(null, DeliveryReasons.Of(screen.Problem ?? "the host could not read the session's screen; reply at the machine"), false, null); }
        return SubmitGuard.ReadCopilot(rows);
    }

    // A reply to Claude Code or Codex, typed as agent-ha-bridge types one (Invoke-DaemonReply):
    // one line, then Enter on its own, 300 ms later. What differs is what guards it. Without
    // agent-ha-bridge's hooks nothing tells the host that a permission prompt, an
    // AskUserQuestion or an approval is waiting, so it reads the screen: the reply is typed
    // only into an empty input box that is on screen, and only while those rows still read so
    // (Composer). Then, as Confirm-DaemonClaudeSubmit did, an Enter the agent took as part of a
    // paste (Claude absorbs it; Codex makes it a new line, seen live) is pressed again, at most
    // twice, and only while the box on screen still holds exactly this reply.
    async Task<Attempt> AgentAsync(Session session, string text, Claim? claim, DeliveryTimeline timeline, bool requireIdle = false, Func<bool>? stillCurrent = null, Action? keysGoing = null, bool requireEmptyBox = false, Func<string>? handoff = null, bool queueSubmit = false, string? requestId = null, Action? nothingTyped = null, Func<Func<string, bool>?, bool>? limitHandoff = null, Func<Task>? refreshCurrent = null, bool person = false)
    {
        var agent = session.Agent;
        var submit = queueSubmit ? QueueSubmitPolicy.Inputs[agent].Enqueue ?? throw new InvalidOperationException("No native enqueue mapping.") : SubmitKey.Enter;
        var name = agent == AgentKind.Claude ? "Claude" : "Codex";
        if (source.Files(session.Id)?.Transcript is not { Length: > 0 } transcript) { return Done(Refused("the session's transcript is not known; reply at the machine")); }
        if (session.ProcessId is not { } pid) { return Done(Refused("the session's process is not known; reply at the machine")); }
        if (!processes.GetAgentProcesses(agent).Any(p => p.Id == pid)) { return Done(Stale("the session's process has ended")); }
        if (guard.Refuse(pid) is { } refused) { return Done(Refused(refused)); }
        // The process as it was when the sender was checked: a fenced send types only into this incarnation.
        var process = stillCurrent is null ? null : source.ProcessOf(session.Id);
        const string changedReason = "the send is no longer current, so nothing was typed";
        // What the injector says of a send it stopped before its first key (WorkerInjector).
        const string stoppedBeforeTyping = "stopped before typing: ";
        // #8812 review: before every send, so the bound process alone, by pid, start time and agent, never a scan of every process.
        string? Fence() => probe.Active() is not null || LaunchHeld?.Invoke(session.Id) is not null || guard.Refuse(pid) is not null
            || source.GetForDelivery(session.Id) is not { Question: null } live || live.Agent != agent
            || requireIdle && live.Status != SessionStatus.Idle || live.Status is not (SessionStatus.Idle or SessionStatus.Working)
            || live.ProcessId != pid || process is not { StartedAt: { } started } || source.ProcessOf(session.Id) != process
            || !processes.IsRunning(agent, pid, started) || stillCurrent!() == false
            ? changedReason : null;
        async Task<(ConsoleScreen, IReadOnlyList<string>, Composer)?> EndOfLineEmptyAsync(Composer box, IReadOnlyList<string> rows, ScreenCell? cursor)
        {
            var first = new ScreenCell(2, box.Rows[1].Row);
            var pinned = box.ForHandoff(agent, rows, requireIdle);
            if (cursor != first || pinned.Checks!.Any(c => !c.Passes(rows, cursor))) { return null; }
            // Copilot review (#8962): a fenced request's look is held to its fence too; an unfenced one only to the target guard.
            string? Look() => stillCurrent is null ? guard.Refuse(pid) : Fence();
            try
            {
                var keys = new KeyPlan([new KeySend("\u0005", false, 0, 0, pinned.Rows, pinned.Checks!.Append(ScreenRowCheck.Cursor(first)).ToArray())]) { Proceed = Look, Final = Look };
                if ((await ResumeKeysAsync(pid, keys)).Status != InjectionStatus.Typed) { return null; }
                var seen = await injector.ReadScreenAsync(pid);
                return seen.Rows is { } after && Find(agent, after, cursor: seen.Cursor) is { Empty: true } shown && seen.Cursor == new ScreenCell(2, shown.Rows[1].Row)
                    ? (seen, after, shown) : null;
            }
            catch (Exception e) { log($"could not look past the cursor of {name} {Short(session.Id)}: {e.GetType().Name}"); return null; }
        }
        // #8504: a handoff stopped part way: says which check failed, takes the typed words back out under the fence and
        // screen checks they were typed under, and when it did, hands the lane a resume that offers the send again
        // (bounded per session); words it could not take out are marked.
        async Task<Attempt> StoppedAsync(string words, string check, int? typed, int bound, IReadOnlyList<ScreenRow> was, string? placeholder)
        {
            // #8812 review: a check that throws while taking words back refuses, as a failed one does, so they are marked.
            string? Refusing()
            {
                try { return Fence(); }
                catch (Exception e) when (e is not OutOfMemoryException) { log($"the fence threw taking back a stopped handoff: {e.GetType().Name}"); return changedReason; }
            }
            var taking = new Taking(agent, pid, words, bound, Refusing, () => Unchanged(hook: false), requireIdle, was, placeholder);
            string? left;
            try { left = await WithdrawAsync(taking); }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"taking back a stopped handoff failed: {e.GetType().Name}"); left = "composer-unverified"; }
            log($"stopped typing a lane handoff into {name} {Short(session.Id)}: check={check}; {(typed is { } count ? $"{count} characters typed" : "typed part way")}; withdraw {left ?? "cleared"}");
            // P1: the box emptied without a press from the host, so its words may have been sent: never offered again.
            if (left == EmptiedUnpressed)
            {
                Unmark(session.Id);
                return new Attempt(Unconfirmed("the input box no longer proves the reserved text, and it emptied without the host taking anything out, so what was typed may have been sent; it is not offered again"), null, KeysWent: true);
            }
            if (left is null) { Unmark(session.Id); } else { Mark(session.Id, pid, words, process); }
            // #8527: the transcript moved past the handoff's boundary, so what was typed may have been sent: never offered again.
            if (left == TranscriptAdvanced)
            {
                return new Attempt(Unconfirmed("the input box no longer proves the reserved text, and the session recorded something meanwhile, so what was typed may have been sent; it is not offered again"), null, KeysWent: true);
            }
            var stopped = Unconfirmed(left is null
                ? "the input box no longer proves the reserved text; what was typed was taken back out"
                : "the input box no longer proves the reserved text; no further keys will be sent, and what was typed may still be in the box");
            var again = withdrawals.AddOrUpdate(session.Id, 1, (_, c) => c + 1) <= MaxWithdrawals;
            if (requestId is not null && again) { stopped = stopped with { ResumeHandoff = AgentWithdraw(session, requestId, taking, left is null) }; }
            return new Attempt(stopped, null, KeysWent: true);
        }

        IReadOnlyList<string> staged = [];
        if (claim is not null)
        {
            if (agent == AgentKind.Codex && !AttachmentStore.AllPastableImages(claim))
            {
                return Done(FileRefused("Codex takes only images (PNG, JPEG, GIF or WebP) as attachments; send other files at the machine"));
            }
            if (Stage(claim, name) is { } failed) { return Done(failed); }
            staged = claim.Staged;
        }
        var plan = agent == AgentKind.Claude ? AgentReply.Claude(text, staged) : AgentReply.Codex(text, staged);
        if (plan is null) { return Done(FileRefused($"an attachment's path has a space in it, which {name} cannot take as an attachment; attach at the machine")); }

        timeline.Checked();
        await gate.WaitToTypeAsync();
        timeline.Turn();
        long from;
        JsonlMark? boundary = null;
        var described = new List<string>();
        InjectionResult result;
        // Whether a send before this one went: a refusal then is no longer "nothing typed".
        var sent = false;
        bool working;
        string? before = null;
        try
        {
            await RefreshFenceAsync(refreshCurrent);
            if (probe.Active() is { } active) { return Done(Refused(active)); }
            // #5301 review: a lane-parked overlay shows Errored in Get; the lane's own send reads the session as delivery sees it.
            var now = source.GetForDelivery(session.Id);
            if (now is null) { return Done(Stale("the session has ended")); }
            if (now.Question is { } asking) { return Done(Asking(asking)); }
            if (stillCurrent?.Invoke() == false) { return Done(Stale(changedReason)); }
            if (requireIdle && now.Status != SessionStatus.Idle)
            {
                return Done(Refused("the session is no longer idle, so the agent message was not typed") with { Refusal = ReplyRefusal.Busy });
            }
            // Again once its turn has come: a launch of it may have begun meanwhile.
            if (LaunchHeld?.Invoke(session.Id) is { } held) { return Done(Refused(held)); }
            working = now.Status == SessionStatus.Working;
            ConsoleScreen screen;
            try { screen = await injector.ReadScreenAsync(pid); }
            catch (Exception e) { return Done(Failed(AnswerOutcome.Refused, $"could not read the screen of {name} {Short(session.Id)} for a reply", e)); }
            if (screen.Rows is not { } rows) { return Done(Refused(DeliveryReasons.Of(screen.Problem ?? "the host could not read the session's screen; reply at the machine"))); }
            var box = Find(agent, rows, cursor: screen.Cursor);
            if (box is null)
            {
                return Done(Refused($"{name}'s input box is not on its screen, so it may be asking something at the machine; answer it there, or reply at the machine") with { Refusal = ReplyRefusal.Asking });
            }
            // Codex shows whether its box is empty in its footer. Claude shows a suggested next
            // prompt in an empty box, which a screen read cannot tell from typed words, so its
            // box is typed into whatever it shows: words someone left there go with the reply as
            // one prompt, which confirms the reply only when it is exactly those words then the reply's (m125).
            // claudeBusyQueue (#3828, slice C): Claude's suggestion cannot be told from typed words, so the box must be positively empty or show exactly the known hint.
            // #4791: a box under a labeled rule was refused outright before, so words in one are never typed after.
            // #8504: words a stopped handoff could not take back out are never sent on with the next text, whoever's it is.
            // #9132 review: discovery may have rebound the session while this reply waited or read the screen; a stale id is refused
            // before any mark is judged by it, so the newly bound process's mark is kept.
            var boundNow = source.ProcessOf(session.Id);
            if (boundNow is { Id: var rebound } && rebound != pid) { return Done(Stale("the session's process changed while the reply waited")); }
            if (Marked(session.Id, pid, agent, boundNow))
            {
                // Copilot review (#8962): trimmed rows hide a person's space past the cursor, so a marked Claude box that reads
                // empty is believed only once Ctrl+E, held to its first cell, leaves the cursor there. Marked is true only for
                // this process's own mark (#8623), so no pid check is needed here.
                if (box.Empty && agent == AgentKind.Claude)
                {
                    if (await EndOfLineEmptyAsync(box, rows, screen.Cursor) is { } looked) { (screen, rows, box) = looked; }
                    else { box = box with { Empty = false }; }
                }
                if (box.Empty) { Unmark(session.Id); }
                else { return Done(Refused($"{name}'s input box still holds part of an agent message the host could not take back out; send or clear it there first") with { Refusal = ReplyRefusal.Occupied }); }
            }
            if (agent == AgentKind.Claude && SubmitGuard.ComposerRefusal(agent, box, requireEmptyBox) == ReplyRefusal.Occupied)
            { return Done(Occupied(person, $"something is already typed in {name}'s input box at the machine, or it shows words that cannot be told from a draft; send or clear it there first", box.Content)); }
            if (agent == AgentKind.Codex && SubmitGuard.ComposerRefusal(agent, box) == ReplyRefusal.Occupied) { return Done(Occupied(person, $"something is already typed in {name}'s input box at the machine; send or clear it there first", box.Content)); }
            // A box whose words start with / or ! holds a command waiting for Enter, and a reply
            // typed after it would send it, with whatever the reply adds. Claude Code drops
            // invisible characters from what it is given and leaves the rest in its box unsent,
            // so a reply "\u3164/" checked as text could leave a bare / there for the next one
            // to complete (#448). A suggested prompt that started with either would be refused
            // too, which only sends the person to the machine.
            if (Invisible.First(box.Content) is '/' or '!')
            {
                return Done(Refused($"{name}'s input box at the machine holds a command that a reply would run; send or clear it there first"));
            }
            // A person's idle-only send with files types no fenced handoff, so the handoff's screen check is made here: a stale Idle while the
            // screen still shows a turn or a dialog never takes them (#7670 review; an agent's files to Claude take the handoff itself).
            if (handoff is null && requireIdle && claim is not null && box.ForHandoff(agent, rows, requireIdle).Checks!.Any(c => !c.Passes(rows, screen.Cursor)))
            { return Done(Refused($"{name}'s screen still shows a turn or a dialog, so nothing was typed") with { Refusal = ReplyRefusal.Busy }); }
            // m125: words already in Claude's unlabeled box (a draft, or a delivery's leftover) go with the reply as one prompt.
            before = agent == AgentKind.Claude && handoff is null && !box.Empty && box.Content.Length > 0 ? box.Content : null;
            // The agent only appends, and a line still being written at this point is not a
            // prompt typed now: reading from here, it does not parse.
            from = Jsonl.Length(transcript);
            IReadOnlyList<AgentSend> sends = plan.Sends;
            if (handoff is not null)
            {
                boundary = JsonlMark.Of(transcript, from);
                if (Fence() is { } changed) { return Done(Stale(changed)); }
                // #5301 review: the screen is held to the handoff's checks before anything is reserved, so a turn or dialog still drawn leaves the items queued.
                var pinned = box.ForHandoff(agent, rows, requireIdle);
                if (pinned.Checks!.Any(c => !c.Passes(rows, screen.Cursor)))
                { return Done(Refused($"{name}'s screen still shows a turn or a dialog, so nothing was reserved or typed") with { Refusal = ReplyRefusal.Busy }); }
                string? busy;
                try { busy = await QuietAsync(agent, pid, box, pinned); }
                catch (Exception e) { return Done(Failed(AnswerOutcome.Refused, $"could not read the screen of {name} {Short(session.Id)} a second time before a handoff", e)); }
                if (busy is not null)
                {
                    log($"not typing a lane handoff into {name} {Short(session.Id)}: its input box changed between two looks (check={busy})");
                    return Done(Refused($"{name}'s input box changed while the host looked, so someone may be using it; nothing was reserved or typed") with { Refusal = ReplyRefusal.Busy });
                }
                // The look's wait can outlast the lane's screen evidence; refresh it so the fence judges the screen now.
                await RefreshFenceAsync(refreshCurrent);
                if (Fence() is { } moved) { return Done(Stale(moved)); }
                // #6158: read geometry trims the batch and gates the summary; unlike Copilot's, a false never refuses the head.
                limitHandoff?.Invoke(box.Fit(agent, rows));
                text = InjectableText.Collapse(handoff());
                plan = (agent == AgentKind.Claude ? AgentReply.Claude(text, staged) : AgentReply.Codex(text, staged))!;
                box = pinned;
                var fenced = new List<AgentSend>();
                var prefix = "";
                foreach (var part in plan.Sends)
                {
                    fenced.Add(part with { Enter = false, After = prefix.Length == 0 ? null : prefix,
                        PauseMs = part.Enter ? CopilotPlanner.ReplyEnterDelayMs : part.PauseMs });
                    prefix += part.Text;
                }
                sends = [.. fenced, new("", true, plan.Composed)];
            }
            // #8812 review: a fenced direct reply stopped part way leaves its words marked as a handoff's are, so no later reply submits them.
            var marks = handoff is not null || stillCurrent is not null;
            // #10593 (Q40): the box's first row before any send, so a take-back credits only that placeholder, never a typed row.
            var placeholder = box.Rows.FirstOrDefault()?.Text;
            result = new InjectionResult(InjectionStatus.Typed, "ok");
            for (var next = 0; next < sends.Count;)
            {
                var send = sends[next];
                if (send.After is { } after)
                {
                    Composer? shown;
                    string check;
                    try { (shown, check) = await AwaitBoxAsync(agent, pid, after, handoff is not null, requireIdle, box.Rows); }
                    catch (Exception e)
                    {
                        // Keys have gone: the staged files must stay for the agent; a fenced send's words may be in the box, so nothing joins them.
                        if (marks) { Mark(session.Id, pid, plan.Composed, process); }
                        return new Attempt(Failed(AnswerOutcome.Unconfirmed, $"could not read the screen of {name} {Short(session.Id)} part way through a reply", e), null, KeysWent: true);
                    }
                    if (shown is null)
                    {
                        if (handoff is not null) { return await StoppedAsync(plan.Composed, check, after.Length, after.Length, box.Rows, placeholder); }
                        log($"stopped typing a reply into {name} {Short(session.Id)}: its input box did not take an image path as an image");
                        return new Attempt(Unconfirmed($"{name} did not take an attachment as an image, so its path may be left as words in its input box"), null, KeysWent: true);
                    }
                    box = shown;
                }
                var key = AgentReply.Key(send, box.Rows, submit);
                if (handoff is not null) { key = key with { EnterDelayMs = 0, Checks = box.Checks }; }
                var group = new List<KeySend> { key };
                for (next++; handoff is null && next < sends.Count && sends[next].After is null; next++) { group.Add(AgentReply.Key(sends[next], null, submit)); }
                // #6814: asked again by the attached worker before each send's keys, as Copilot's are; Proceed alone ran before the attach.
                var keys = new KeyPlan(group) { Proceed = stillCurrent is not null ? Fence : null, Final = stillCurrent is not null ? Fence : null };
                described.Add(keys.Describe());
                timeline.InjectStart();
                // Once, with the typing slot held and every fence passed, just before the first key (the Copilot path's call).
                if (!sent) { keysGoing?.Invoke(); }
                try { result = await injector.InjectAsync(pid, keys); if (!sent && result.Status == InjectionStatus.NothingTyped) { nothingTyped?.Invoke(); } }
                catch (Exception e)
                {
                    // #8527 P2: the injector may have typed part of this send before it threw, so a fenced send's words may be in the box.
                    if (marks) { Mark(session.Id, pid, plan.Composed, process); }
                    return new Attempt(Failed(AnswerOutcome.Unconfirmed, $"the injector failed while typing a reply into {name} {Short(session.Id)}", e), null, KeysWent: true);
                }
                finally { timeline.InjectEnd(); }
                if (result.Status != InjectionStatus.Typed)
                {
                    // #8504: a handoff stopped part way takes its own words back out while the typing slot is still held.
                    // P1: once its Enter may have been written, an empty box means the agent took the prompt, so nothing is taken out or offered again.
                    // #8527: a send that typed nothing wrote no Enter either, whatever its submit fields leave unset.
                    var entered = send.Enter && result.Status != InjectionStatus.NothingTyped && (result.SubmitWritten ?? result.EnterWritten) != false;
                    if (handoff is not null && !entered && (sent || result.Status == InjectionStatus.Interrupted))
                    {
                        // #8527 review: the box is read back only against what was provably written: none of a send that typed
                        // nothing, an interrupted send's written count, and none when that count is unknown (left marked).
                        var wrote = result.Status == InjectionStatus.Interrupted && result.TextWritten is int w && w >= 0 && w <= send.Text.Length ? w : 0;
                        var bound = (send.After?.Length ?? 0) + wrote;
                        return await StoppedAsync(plan.Composed, $"injector {result.Status}: {result.Detail}", result.Status == InjectionStatus.NothingTyped || result.TextWritten is not null ? bound : null, bound, box.Rows, placeholder);
                    }
                    if (handoff is not null ? entered : marks && (sent || result.Status != InjectionStatus.NothingTyped)) { Mark(session.Id, pid, plan.Composed, process); }
                    break;
                }
                sent = true;
            }
            if (handoff is not null && result.Status == InjectionStatus.Typed) { withdrawals.TryRemove(session.Id, out _); }
        }
        finally { gate.DoneTyping(); }

        if (result.Status == InjectionStatus.Typed) { timeline.Typed(working); }
        log($"typed a reply into {name} {Short(session.Id)} (pid {pid}){(staged.Count > 0 ? $" with {staged.Count} attachment(s)" : "")}: {string.Join(" | ", described)} -> {result.Status} {result.Detail}");
        switch (result.Status)
        {
            // The fence failed inside the injector: as at the look before it, the send is stale, not refused.
            case InjectionStatus.NothingTyped when !sent && stillCurrent is not null && result.Detail.EndsWith(changedReason, StringComparison.Ordinal):
                return Done(Stale(changedReason));
            case InjectionStatus.NothingTyped when !sent:
                return Done(Refused(result.Detail == WorkerInjector.ScreenChanged
                    ? $"{name}'s screen changed just as the reply was to be typed, so nothing was typed; try again, or reply at the machine"
                    : DeliveryReasons.Of(result.Detail)));
            // Keys went before the fence failed: say lost authority, never the fence's own "nothing was typed" or "stopped before typing".
            case InjectionStatus.NothingTyped or InjectionStatus.Interrupted:
                var why = stillCurrent is not null && result.Detail.EndsWith(changedReason, StringComparison.Ordinal)
                    ? "the send was no longer current part way through, so no more keys went"
                    : DeliveryReasons.Of(result.Detail.StartsWith(stoppedBeforeTyping, StringComparison.Ordinal) ? result.Detail[stoppedBeforeTyping.Length..] : result.Detail);
                return new Attempt(Unconfirmed($"{why}; part of the reply may have reached the session"), null, KeysWent: true);
        }

        if (handoff is null && !queueSubmit) { await SubmitAsync(session.Id, agent, pid, transcript, from, plan, timeline, stillCurrent is null ? null : Fence, before, process); }
        Seen? watched = null;
        // A lane send (its words carry the lane's unique header) is also taken when Claude recorded it ahead of words typed after it.
        var ahead = handoff is not null && agent == AgentKind.Claude;
        return Typing(agent, () =>
            {
                var since = Prompts(agent, transcript, from);
                // As for Copilot: anything the late watch sees past `from`, or cannot read, relinquishes the recovery Enter.
                if (!since.Readable || since.ScannedTo > from || since.Prompts.Count > 0) { watched?.Advance(); }
                watched?.Observe();
                return FirstOf(since.Prompts, p => plan.Says(p) || before is not null && plan.SaysAfter(p, before) || ahead && plan.SaysBefore(p), p => p.At);
            },
            async seen =>
            {
                if (handoff is not null) { (watched, seen.Unchanged) = (seen, () => Unchanged(hook: false)); }
                var confirmed = await ConfirmAgentAsync(agent, transcript, from, plan, timeline, seen, before, ahead);
                // MSGREL-4B: the whole handoff was typed and Enter went, but nothing was recorded since `from` (#5977 for Claude and Codex).
                return handoff is null || stillCurrent is null || requestId is null || result.Status != InjectionStatus.Typed
                    || (result.SubmitWritten ?? result.EnterWritten) == false || confirmed.Outcome != AnswerOutcome.Unconfirmed
                    || seen.Ended || seen.Advanced
                    || source.GetForDelivery(session.Id) is not { Status: SessionStatus.Idle, Question: null } || !Unchanged(hook: true) ? confirmed
                    : confirmed with { ResumeHandoff = AgentResumeHandoff(session, requestId, plan.Composed, Fence, () => Unchanged(hook: true) && !seen.Advanced,
                        () => ConfirmAgentAsync(agent, transcript, from, plan, timeline, new Seen(agent, () => default), ahead: ahead)) };
            });

        // Measured on the stream it validated, so an append between the two cannot pass; any read error fails closed.
        bool Unchanged(bool hook)
        {
            if (boundary is null) { return false; }
            try
            {
                using var stream = Jsonl.Open(transcript);
                if (stream is null) { return false; }
                if (hook) { TranscriptOpened?.Invoke(); }
                return boundary.Holds(stream) && stream.Length == from;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        static Attempt Done(ReplyResult r) => new(r, null);
    }

    // The input box once it shows exactly what the sends so far put in it, or null if it does
    // not within ImageWait. A handoff's box stays where the last one was: Codex's on its first
    // row; Claude's, rule to rule, may only grow over the rows it held. On a full screen Claude
    // grows its box upward as the words wrap (the bottom rule stays, seen live with 2.1.334), so
    // a top rule pinned to its row stopped every wrapped send part way, leaving its start typed.
    // #8504: Check names the last look's first failing test (unreadable, find, holds, stays or exact), so a stopped handoff says why.
    async Task<(Composer? Box, string Check)> AwaitBoxAsync(AgentKind agent, int pid, string shows, bool handoff = false, bool requireIdle = false, IReadOnlyList<ScreenRow>? was = null)
    {
        var started = options.Time.GetTimestamp();
        bool Stays(Composer box) => was is { Count: > 0 } && (agent == AgentKind.Claude
            ? box.Rows[0].Row <= was[0].Row && box.Rows[^1].Row >= was[^1].Row
            : box.Rows[0].Row == was[0].Row);
        while (true)
        {
            var screen = await injector.ReadScreenAsync(pid);
            var rows = screen.Rows;
            var box = rows is null ? null : Find(agent, rows, handoff ? rows.Count : null, handoff ? shows : null);
            var check = rows is null ? "unreadable" : box is null ? "find" : !box.Holds(shows) ? "holds"
                : handoff && !Stays(box) ? "stays" : handoff && !box.HoldsExactly(agent, shows) ? "exact" : null;
            if (check is null) { return (handoff ? box!.ForHandoff(agent, rows!, requireIdle) : box, ""); }
            if (options.Time.GetElapsedTime(started) >= options.ImageWait) { return (null, check); }
            await Task.Delay(options.PollInterval, options.Time);
        }
    }

    static Composer? Find(AgentKind agent, IReadOnlyList<string> rows, int? maxRows = null, string? reserved = null, ScreenCell? cursor = null) => agent == AgentKind.Claude ? ClaudeComposer.Find(rows, maxRows, reserved, cursor) : CodexComposer.Find(rows, maxRows, reserved);

    // Presses Enter again while the reply is still sitting in the input box unrecorded. A box
    // still empty, or showing only the start of the reply, may not have taken all of it in yet
    // (Codex takes keys in slowly while it streams, seen live), so it is looked at again rather
    // than given up on.
    async Task SubmitAsync(string sessionId, AgentKind agent, int pid, string transcript, long from, AgentReply plan, DeliveryTimeline timeline, Func<string?>? fence = null, string? before = null, SessionProcess? process = null)
    {
        // A box that already held words shows them and the reply together, and Claude records both as one prompt; a
        // suggestion in that box is replaced by the reply instead, so the box may hold the reply alone.
        var shows = before is null ? plan.Composed : before + plan.Composed;
        bool Says(AgentPrompt p) => plan.Says(p) || before is not null && plan.SaysAfter(p, before);
        var pressed = 0;
        var began = options.Time.GetTimestamp();
        // #8812 review: a fenced retry stopped with the reply still unrecorded marks it while the typing slot is held, so no later reply submits it.
        void MarkLeft()
        {
            if (fence is null) { return; }
            bool recorded;
            try { recorded = Prompts(agent, transcript, from).Prompts.Any(Says); }
            catch (Exception e) when (e is not OutOfMemoryException) { recorded = false; }
            if (!recorded) { Mark(sessionId, pid, plan.Composed, process); }
        }
        while (true)
        {
            var started = options.Time.GetTimestamp();
            while (options.Time.GetElapsedTime(started) < options.SubmitAfter)
            {
                using var written = options.Writes?.Next(transcript);
                if (Prompts(agent, transcript, from).Prompts.Any(Says)) { return; }
                await TranscriptWrites.WaitAsync(written, options.PollInterval, options.Time);
            }
            if (pressed >= options.ExtraEnters) { return; }
            if (options.Time.GetElapsedTime(began) >= options.SubmitPatience)
            {
                log($"not pressing Enter again in {Short(sessionId)}: its input box did not show the whole reply within {options.SubmitPatience.TotalSeconds:0} seconds");
                return;
            }

            await gate.WaitToTypeAsync();
            try
            {
                // An Enter goes wherever the session's input is now: never while agent-ha-bridge
                // runs, and only into the box holding this reply, so never into a prompt.
                if (probe.Active() is not null) { return; }
                // A fenced send (Lite) whose authority is gone presses nothing more: killed, revoked or another account.
                if (fence?.Invoke() is { } lost) { MarkLeft(); log($"not pressing Enter again in {Short(sessionId)}: {lost}"); return; }
                if (Prompts(agent, transcript, from).Prompts.Any(Says)) { return; }
                if (!processes.GetAgentProcesses(agent).Any(p => p.Id == pid) || guard.Refuse(pid) is not null) { return; }
                var screen = await injector.ReadScreenAsync(pid);
                // Why not, for the log; never the words on screen.
                var why = screen.Rows is not { } rows ? "its screen could not be read"
                    : Find(agent, rows) is not { } found ? "its input box is not on screen"
                    : found.Empty || found.Begins(shows) || found.Begins(plan.Composed) ? null
                    : !found.Holds(shows) && !found.Holds(plan.Composed) ? $"its input box holds other words ({found.Content.Length} characters, not {shows.Length})"
                    : "";
                if (why is null) { continue; }
                if (why.Length > 0)
                {
                    log($"not pressing Enter again in {Short(sessionId)}: {why}");
                    return;
                }
                var box = Find(agent, screen.Rows!)!;
                InjectionResult enter;
                try { enter = await injector.InjectAsync(pid, new KeyPlan([new KeySend("", true, 0, 0, box.Rows)]) { Proceed = fence, Final = fence }); }
                finally { timeline.InjectEnd(); }
                pressed++;
                log($"pressed Enter again in {Short(sessionId)} (pid {pid}): the reply was still in its input box -> {enter.Status} {enter.Detail}");
                if (enter.Status != InjectionStatus.Typed) { MarkLeft(); return; }
            }
            catch (Exception e)
            {
                MarkLeft();
                log($"not pressing Enter again in {Short(sessionId)}: {e.Message}");
                return;
            }
            finally { gate.DoneTyping(); }
        }
    }

    static AgentPromptsSince Prompts(AgentKind agent, string transcript, long from) =>
        agent == AgentKind.Claude ? ClaudePrompts.Since(transcript, from) : CodexPrompts.Since(transcript, from);

    // Watches the agent's record for the prompt that is this reply, and the files it took in.
    // Claude records a reply it queues at once, but reads its files only when it takes it.
    async Task<ReplyResult> ConfirmAgentAsync(AgentKind agent, string transcript, long from, AgentReply plan, DeliveryTimeline timeline, Seen seen, string? before = null, bool ahead = false)
    {
        var name = agent == AgentKind.Claude ? "Claude" : "Codex";
        var started = options.Time.GetTimestamp();
        var other = false;
        long? mine = null;
        while (true)
        {
            // Taken before the look, so a record written between the look and the wait wakes it.
            using var written = options.Writes?.Next(transcript);
            var since = Prompts(agent, transcript, from);
            // As ConfirmAsync: only a lane handoff sets seen.Unchanged, and any advance relinquishes its recovery Enter.
            if (seen.Unchanged is not null && (!since.Readable || since.ScannedTo > from || since.Prompts.Count > 0 || Jsonl.Length(transcript) != from)) { seen.Advance(); }
            seen.Observe();
            foreach (var prompt in since.Prompts)
            {
                if (mine is null)
                {
                    var merged = !plan.Says(prompt);
                    // Ahead of words typed after it: the prompt is the later reply's to claim (m125), so this send does not take it.
                    var first = merged && ahead && plan.SaysBefore(prompt) && (before is null || !plan.SaysAfter(prompt, before));
                    if (merged && !first && (before is null || !plan.SaysAfter(prompt, before))) { other = true; continue; }
                    if (!first && !TakePrompt(transcript, prompt.Offset)) { continue; }
                    mine = prompt.Offset;
                    if (first) { log($"{name} recorded a reply as the start of one prompt with words typed after it"); }
                    else if (merged) { log($"{name} recorded a reply as one prompt with the words its input box already held before it"); }
                    seen.At ??= timeline.Elapsed();
                    timeline.Recorded(prompt.At);
                }
                if (prompt.Offset != mine) { continue; }
                if (plan.Attached(prompt))
                {
                    timeline.Confirmed();
                    // Confirmed by an enqueue row: accepted into the agent's queue, not yet taken (docs/message-delivery.md, #3856).
                    // Recorded watches for its take by the same request id, the lane's only way to call it delivered (#6258).
                    return new ReplyResult(AnswerOutcome.Delivered)
                    {
                        Stage = prompt.Queued ? ReplyStage.Queued : null,
                        Recorded = prompt.Queued ? ClaudeQueue.TakeProbe(transcript, prompt.Offset, prompt.Text) : null,
                    };
                }
                // Codex records its images with the prompt: missing then is missing for good.
                if (agent == AgentKind.Codex) { return Unconfirmed("Codex recorded the reply but did not attach every image to it"); }
            }
            if (options.Time.GetElapsedTime(started) >= options.ConfirmTimeout)
            {
                return Unconfirmed(mine is not null
                    ? $"{name} recorded the reply but has not read every file it mentions yet"
                    : other
                    ? $"{name} recorded a different message, not this reply"
                    : $"{name} did not record the reply within {options.ConfirmTimeout.TotalSeconds:0} seconds");
            }
            await TranscriptWrites.WaitAsync(written, options.PollInterval, options.Time);
        }
    }

    // Writes a reply's attachments where the agent can read them, or says why it cannot.
    ReplyResult? Stage(Claim claim, string agent)
    {
        try
        {
            var paths = attachments!.Stage(claim);
            log($"staged {paths.Count} attachment(s) ({claim.Bytes / 1024.0:F0} KiB) privately in {(paths.Count > 0 ? Path.GetDirectoryName(paths[0]) : attachments.StagingRoot)}");
            return null;
        }
        catch (InvalidDataException e) { return FileRefused(e.Message); }
        // Each agent takes a path up to the first space, and no quoting is known to work.
        catch (SpacedFolderException)
        {
            log($"cannot stage attachments: the folder {attachments!.StagingRoot} has whitespace in its path, even by its short name, which an @ mention cannot carry");
            return FileRefused($"the host's attachment folder has a space in its path, which {agent} cannot take as an attachment; attach at the machine");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Failed(AnswerOutcome.Refused, "could not stage attachments", e) with { AttachmentFailed = true };
        }
    }

    // Watches the transcript, from where it stood before the keys went, for the person's
    // prompt that is this reply.
    async Task<ReplyResult> ConfirmAsync(string transcript, long from, Func<CopilotPrompt, bool> matches, IReadOnlyList<string> attached, DeliveryTimeline timeline, Seen seen)
    {
        var started = options.Time.GetTimestamp();
        var other = false;
        while (true)
        {
            using var written = options.Writes?.Next(transcript);
            var since = CopilotPrompts.Since(transcript, from);
            // Length 0 is also how a failed read reports, so anything but `from` relinquishes.
            if (!since.Readable || since.ScannedTo > from || since.Prompts.Count > 0 || Jsonl.Length(transcript) != from) { seen.Advance(); }
            // After the scan, so an unfinished line it read, or a read that failed, still meets the fail-closed fence.
            seen.Observe();
            foreach (var prompt in since.Prompts)
            {
                if (!matches(prompt)) { other = true; continue; }
                if (!TakePrompt(transcript, prompt.Offset)) { continue; }
                seen.At ??= timeline.Elapsed();
                timeline.Recorded(prompt.At);
                if (!CopilotReply.Attached(attached, prompt.Attachments))
                {
                    return Unconfirmed("the session recorded the reply but did not attach every file to it");
                }
                timeline.Confirmed();
                return new ReplyResult(AnswerOutcome.Delivered);
            }
            if (since.SessionEnded)
            {
                seen.Ended = true;
                return Unconfirmed("the session ended before it recorded the reply");
            }
            if (options.Time.GetElapsedTime(started) >= options.ConfirmTimeout)
            {
                return Unconfirmed(other
                    ? "the session recorded a different message, not this reply"
                    : $"the session did not record the reply within {options.ConfirmTimeout.TotalSeconds:0} seconds");
            }
            await TranscriptWrites.WaitAsync(written, options.PollInterval, options.Time);
        }
    }

    // Keys have gone: the reply is confirmed by its prompt, which `find` looks for again, untaken,
    // once a confirmation has timed out (#1025).
    static Attempt Typing(AgentKind agent, Func<(bool Found, DateTimeOffset? At)> find, Func<Seen, Task<ReplyResult>> confirm)
    {
        var seen = new Seen(agent, find);
        return new Attempt(null, new Typed(() => confirm(seen), seen), KeysWent: true);
    }

    static (bool Found, DateTimeOffset? At) FirstOf<T>(IEnumerable<T> prompts, Func<T, bool> mine, Func<T, DateTimeOffset?> at)
    {
        foreach (var p in prompts) { if (mine(p)) { return (true, at(p)); } }
        return (false, null);
    }

    static bool NotYetWritten(string transcript, Session session) =>
        session.Activity.TurnCount is null
        && !File.Exists(transcript)
        && Path.GetDirectoryName(transcript) is { } folder && Directory.Exists(folder);

    bool TakePrompt(string transcript, long offset)
    {
        var now = options.Time.GetUtcNow();
        foreach (var old in claimed.Where(c => now - c.Value > options.RememberFor).Select(c => c.Key).ToList()) { claimed.TryRemove(old, out _); }
        return claimed.TryAdd((transcript, offset), now);
    }

    static string Short(string id) => id.Length > 8 ? id[..8] : id;

    // What went wrong goes to the host's log only: the person is given fixed words, never an
    // exception's text (#802, #995).
    ReplyResult Failed(AnswerOutcome outcome, string what, Exception e) => new(outcome, Logged(what, e)) { Refusal = ReplyRefusal.ComposerUnverified };
    // The refusal for a box that is not ready. Only a reply classified as a person's (never an agent's, an MCP child's or an
    // unclassified sender's) is told what the box holds, in the reason and in input; everyone else gets the draft's length
    // only, as a log or Home Assistant does (#804).
    static ReplyResult Unverified(ReplyRequest request, string reason, CopilotInputBoxState? box = null)
    {
        var person = request.Intent == ReplyIntent.Steer;
        var occupied = box is { Main: true, Complete: true, Shell: false, Vim: not CopilotVimMode.Normal, Content.Length: > 0 };
        return Refused(person ? reason : ReplyReasons.Shared(reason)) with
        {
            Refusal = occupied ? ReplyRefusal.Occupied : ReplyRefusal.ComposerUnverified,
            // Marked clearable when the host could clear this box: one row that fits whole (the clear's own rule). The policy and the device decide who is offered it.
            Input = occupied && person ? ComposerInput.From(box!.Content) is var input ? input with { Clearable = !box.Working && box.Lines == 1 && !input.Truncated } : null : null,
        };
    }

    // A full Claude or Codex box (#5802): a person is shown it, as a Copilot box is; it is never clearable, since the clear is Copilot's only.
    static ReplyResult Occupied(bool person, string reason, string content) => Refused(reason) with
    {
        Refusal = ReplyRefusal.Occupied,
        Input = person && content.Length > 0 ? ComposerInput.From(content) with { Clearable = false } : null,
    };

    string Logged(string what, Exception e)
    {
        log($"{what}: {e.GetType().Name}: {e.Message}");
        return DeliveryReasons.CouldNotDeliver;
    }

    static ReplyResult Refused(string reason) => new(AnswerOutcome.Refused, reason);
    // #8437: a file could not be claimed, staged or mentioned; an agent's send says attachmentFailed from this flag, never from the words.
    static ReplyResult FileRefused(string reason) => Refused(reason) with { AttachmentFailed = true };
    static ReplyResult Stale(string reason) => new(AnswerOutcome.Stale, reason);
    static ReplyResult Busy() => new(AnswerOutcome.Busy, "another answer or reply to this session is being delivered");
    static ReplyResult Unconfirmed(string reason) => new(AnswerOutcome.Unconfirmed, reason);
    // Typed words would answer the prompt, and Enter accept it. One that is only answered at
    // the machine (a permission prompt) says so, since answering it first is done there.
    static ReplyResult Asking(Question? question = null) => new(AnswerOutcome.Refused, question?.AnswerAtMachine == true
        ? "the session is waiting at a prompt that can only be answered at the machine; answer it there first"
        : "the session is waiting for an answer to its question; answer that first") { Refusal = ReplyRefusal.Asking };
}

// macOS and Linux, until delivery through tmux exists: hello never offers sessions.reply,
// and a reply sent anyway is refused without touching anything.
public sealed class UnsupportedPlatformReplier : ISessionReplier
{
    public bool Available => false;

    public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default, DeliveryWatch? watch = null) =>
        Task.FromResult(new ReplyResult(AnswerOutcome.Refused, "replying is not supported on this platform yet; reply at the machine"));
}
