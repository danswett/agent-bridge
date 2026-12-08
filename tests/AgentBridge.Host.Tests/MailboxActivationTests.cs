using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #5865: the host builds the mailbox its lane opens, a successful inbox read is the door that proves a reader, and the
// production Copilot composer pastes the doorbell only into an empty, safe box and submits only exactly its own text.
public sealed partial class MailboxActivationTests : IDisposable
{
    const string S = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b";
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-mailbox-activation-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly Sessions source = new();
    readonly Console console = new();
    static readonly DateTimeOffset Started = new(2026, 12, 5, 19, 0, 0, TimeSpan.Zero);
    static readonly DoorbellTarget First = new(S, 42, Started.UtcTicks);
    static readonly string Ring = Doorbell.Format(new(1, 1, 1, 1, S))!;
    CopilotDoorbellComposer Composer(Func<bool>? live = null) => new(source.Get, source.ProcessOf, console, live);

    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    // Copilot CLI 1.0.105's rail box (ReplyFlowTests.CopilotIdle), `cells` wide, empty or holding `line`, and its footer then.
    static List<string> Box(string line = "", int width = 999, int cells = 120) =>
        ["\u25CF Done.", "", "\u257B" + new string('\u2584', cells), .. line.Length == 0 ? ["\u2503"] : System.Text.RegularExpressions.Regex.Matches(line, $"(.{{1,{width}}})(?: |$)").Select(m => $"\u2503 {m.Groups[1].Value}"), "\u2579" + new string('\u2580', cells),
            line.Length == 0 ? " \u2190 open sidebar \u00B7 Interactive \u00B7 Allow All \u00B7 / commands \u00B7 ? help \u00B7 tab next tab" : " Interactive \u00B7 Allow All \u00B7 @ files \u00B7 # issues"];

    sealed class Sessions : ISessionSource
    {
        public SessionProcess? Process = new(42, Started); public Activity Activity = new(); public SessionStatus Status = SessionStatus.Idle;
        public bool Transcript = true, Whole = true; // read, and not skimmed
        public SessionStopSafetySnapshot? CaptureStopSafety() => new(1, null, [.. Snapshot().Select(s => new SessionStopSafety(s, Process, Transcript, Whole))]);
        public long Revision => 0; public event EventHandler<SessionChange>? Changed;
        public void Change() => Changed?.Invoke(this, new(SessionChangeKind.Upserted, S, null, 1));
        public SessionProcess? ProcessOf(string id) => id == S ? Process : null;
        public IReadOnlyList<Session> Snapshot() => [new() { Id = S, Agent = AgentKind.Copilot, Status = Status, StatusSince = Started, UpdatedAt = Started, Activity = Activity, ProcessId = Process?.Id }];
        public Session? Get(string id) => Snapshot().FirstOrDefault(s => s.Id == id);
        public SessionList List(string? cursor = null) => throw new NotSupportedException(); public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask; public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // As the worker: a failing fence, a moved expected row or a failing check types nothing; a paste then shows in the box.
    sealed class Console : IConsoleInjector
    {
        public volatile List<string> Rows = Box();
        public readonly List<KeySend> Sent = []; public Action? AfterPaste;
        public (int Width, InjectionStatus? Enter) Next = (999, null);
        public readonly Queue<List<string>> Frames = new(); // each read after the first draws the next
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        {
            var screen = new ConsoleScreen(Rows, null);
            if (Frames.TryDequeue(out var next)) { Rows = next; }
            return Task.FromResult(screen);
        }
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            var send = plan.Sends[0];
            if ((plan.Proceed?.Invoke() ?? plan.Final?.Invoke()) is not null || send.Checks?.Any(c => !c.Passes(Rows)) == true ||
                send.Expect?.Any(e => e.Row >= Rows.Count || Worker.Read(Rows[e.Row]) != Worker.Read(e.Text)) == true)
            { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, "stopped")); }
            Sent.Add(send);
            if (send.Enter && Next.Enter is { } status) { return Task.FromResult(new InjectionResult(status, "lost")); }
            Rows = send.Enter ? Box() : Box(send.Text, Next.Width);
            if (!send.Enter) { AfterPaste?.Invoke(); }
            return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "ok") { TextWritten = send.Text.Length, TextFingerprint = InjectionResult.Fingerprint(send.Text) });
        }
    }

    [Fact]
    public void The_Copilot_composer_pastes_into_an_empty_idle_box_and_presses_Enter_only_on_a_fresh_read_of_exactly_its_text()
    {
        Assert.Equal(DoorbellKeys.Submitted, Composer().Type(S, Ring, () => true, () => true));
        Assert.Equal([(Ring, false), ("", true)], console.Sent.Select(s => (s.Text, s.Enter)));
    }

    // A doorbell wider than the window wraps over rows; the box still holds exactly its text, so Enter follows.
    [Fact]
    public void A_wrapped_doorbell_is_still_its_own_text_and_takes_Enter()
    {
        console.Next = (60, null); Assert.Equal(DoorbellKeys.Submitted, Composer().Type(S, Ring, () => true, () => true));
    }

    // #6191: the reply path types into a box with only background agents running, and so does the doorbell.
    [Fact]
    public void A_background_only_box_takes_the_doorbell()
    {
        source.Activity = new() { Background = new() { Agents = 1 } };
        console.Rows = [.. Box().SkipLast(1).Select(r => r.StartsWith('\u257B') || r.StartsWith('\u2579') ? r + new string(r[^1], 80) : r), Box()[^1] + " \u00B7 esc stop agents"];
        Assert.Equal(DoorbellKeys.Submitted, Composer().Type(S, Ring, () => true, () => true));
    }

    // Recovery Enter, only on this composer's write evidence: a refusal before the key is false and keeps it (it may be
    // retried); a landed, lost or interrupted Enter spends it.
    [Theory, InlineData(null, true), InlineData(InjectionStatus.Interrupted, null), InlineData(InjectionStatus.NothingTyped, false)]
    public void The_recovery_Enter_reports_unknown_when_its_key_may_have_landed(InjectionStatus? enter, bool? keyed)
    {
        var composer = Composer();
        Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => false));
        Assert.False(composer.SubmitOwnPrefix(S, "other", () => true));
        Assert.False(composer.SubmitOwnPrefix(S, Ring, () => false));
        console.Next = (999, enter);
        Assert.Equal(keyed, composer.SubmitOwnPrefix(S, Ring, () => true));
        console.Next = (999, null);
        Assert.Equal(keyed == false, composer.SubmitOwnPrefix(S, Ring, () => true));
    }

    // #6191: the doorbell's shape is never proof: its exact text with no write evidence from this composer for this
    // incarnation is never submitted.
    [Fact]
    public void Recovery_never_submits_text_this_composer_did_not_write_into_this_incarnation()
    {
        var composer = Composer();
        Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => false));
        source.Process = new(43, Started);
        Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        source.Process = new(42, Started.AddSeconds(1)); // #6191: a reused pid is another incarnation
        Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        source.Process = new(42, Started);
        Assert.False(Composer().SubmitOwnPrefix(S, Ring, () => true));
        Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    // #6191: recovery owns only its text read back exactly on one drawn row; a wrapped or gapped box spends it, as the handoff.
    [Theory, InlineData(false), InlineData(true)]
    public void Recovery_spends_its_ownership_on_a_box_not_read_back_exactly(bool gap)
    {
        var composer = Composer();
        Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => false));
        console.Rows = gap ? [.. Box(Ring).Take(3), "\u2503", .. Box(Ring).Skip(3)] : Box(Ring, 60);
        Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        console.Rows = Box(Ring); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    // #6191: a recovery read catching the paste still drawing keeps ownership; the next exact look takes the Enter.
    [Fact]
    public void Recovery_keeps_its_ownership_through_a_box_still_drawing_its_text()
    {
        var composer = Composer(); Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => false));
        console.Rows = Box(Ring[..Ring.IndexOf(' ', 30)]); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        console.Rows = Box(Ring); Assert.True(composer.SubmitOwnPrefix(S, Ring, () => true));
    }

    // #6191: a paste draws over frames; Enter waits for the whole text, as the reply handoff does.
    [Fact]
    public void Enter_waits_for_a_paste_drawn_over_several_frames()
    {
        console.AfterPaste = () => { console.Rows = Box(Ring[..Ring.IndexOf(' ', 30)]); console.Frames.Enqueue(Box(Ring[..Ring.IndexOf(' ', 80)])); console.Frames.Enqueue(Box(Ring)); };
        Assert.Equal(DoorbellKeys.Submitted, Composer().Type(S, Ring, () => true, () => true));
    }

    [Fact]
    public void A_host_turning_read_only_after_the_paste_presses_no_Enter()
    {
        var writable = true; console.AfterPaste = () => writable = false;
        Assert.Equal(DoorbellKeys.Interrupted, Composer(() => writable).Type(S, Ring, () => true, () => true));
        Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    [Theory, InlineData(""), InlineData("someone else's words")]
    public void Ownership_ends_once_the_box_is_seen_without_its_text(string seen)
    {
        var composer = Composer();
        Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => false));
        foreach (var rows in new[] { seen, Ring }) { console.Rows = Box(rows); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); }
        (console.Rows, console.AfterPaste) = (Box(), () => console.Rows = Box(seen));
        Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => true));
        console.Rows = Box(Ring); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    [Theory]
    [InlineData("draft", "NotTyped", 0), InlineData("working", "NotTyped", 0), InlineData("no-process", "NotTyped", 0), InlineData("paste-fence", "NotTyped", 0)]
    [InlineData("enter-fence", "Interrupted", 1), InlineData("foreign-after-paste", "Interrupted", 1), InlineData("narrow", "NotTyped", 0)]
    [InlineData("no-start", "NotTyped", 0), InlineData("restarted-after-paste", "Interrupted", 1)]
    public void The_Copilot_composer_types_nothing_unsafe_and_never_submits_a_box_it_did_not_fill(string why, string keys, int sends)
    {
        if (why == "draft") { console.Rows = Box("a person's draft"); }
        if (why == "working") { console.Rows = [.. Box().Take(5), " \u25D0 Working esc interrupt \u00B7 ctrl+q enqueue"]; }
        if (why == "foreign-after-paste") { console.AfterPaste = () => console.Rows = Box("someone else's words"); }
        if (why is "no-process" or "no-start") { source.Process = why == "no-start" ? new(42, null) : null; }
        if (why == "narrow") { console.Rows = Box(cells: 40); } // #6191: the box could not show the doorbell whole
        if (why == "restarted-after-paste") { console.AfterPaste = () => source.Process = new(42, Started.AddSeconds(1)); }
        Assert.Equal(keys, "" + Composer().Type(S, Ring, () => why != "paste-fence", () => why != "enter-fence"));
        Assert.Equal(sends, console.Sent.Count);
        Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    [Fact]
    public void A_successful_read_proves_only_the_current_incarnation_and_a_new_process_closes_it()
    {
        var adverts = new InboxReaderAdverts(source); var gate = new ProvenReaderGate(adverts);
        var first = new DoorbellTarget(S, 42, Started.UtcTicks);
        Assert.False(gate.Proven(first));
        adverts.Read(first); Assert.True(gate.Proven(first));
        source.Change(); Assert.True(gate.Proven(first));
        source.Process = new(43, Started.AddMinutes(1)); source.Change();
        Assert.False(gate.Proven(first));
        adverts.Read(first); // #6191: a read bound to the replaced process proves neither
        Assert.False(gate.Proven(new(S, 43, Started.AddMinutes(1).UtcTicks)));
    }

    sealed class Typed : ISessionReplier
    {
        public readonly List<string> Sent = [];
        public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default,
            DeliveryWatch? watch = null) { Sent.Add(request.Id); throw new InvalidOperationException("typed"); }
    }

    readonly Typed typed = new(); string mode = MessageDeliverySettings.All;
    int ttl = 60; bool laneOn = true, failing; DeliveryJournal? journal; DeliveryGate gate = null!; readonly List<string> logs = []; MailboxReader? opened;

    // The lane with the host's mailbox, and its pump; `reader` proves the first incarnation before any offer.
    (LaneComposition Lane, DeliveryDispatchPump Pump) Open(bool reader, bool readOnly = false, bool mailbox = true)
    {
        gate = new DeliveryGate(time);
        var adverts = new InboxReaderAdverts(source);
        Func<DeliveryQueueItem, (Func<bool>, Func<bool>)> recovery = _ => (() => true, () => false);
        var lane = new LaneComposition(() => new() { LaneDelivery = laneOn }, () => true, gate, typed,
            new((_, _) => Task.FromResult<(bool?, bool?)>((true, true)), time), folder, _ => { }, time,
            () => journal = new DeliveryJournal(new byte[32], _ => { if (failing) { throw new IOException("disk"); } }, _ => { }, time: time), () => new DeliveryJournal(new byte[32], _ => { }, _ => { }), recovery: recovery)
        {
            OpenMailbox = !mailbox ? (_, _) => null : LiteComposition.Mailbox(source, console, folder, () => new() { Mailbox = mode, TtlMinutes = ttl }, recovery, () => "account", gate, adverts, r => opened = r, time, logs.Add,
                (_, _, _) => true, () => readOnly ? "read-only" : null),
        };
        Assert.Equal(LaneStatus.Ready, lane.Resolve().Status);
        if (reader) { adverts.Read(First); }
        return (lane, new DeliveryDispatchPump(lane, source, _ => { }));
    }

    async Task Send(LaneComposition lane, DeliveryDispatchPump pump, string words, SessionProcess? process = null)
    {
        var (request, sender) = (Guid.NewGuid(), new DeliverySender("peer"));
        var item = new DeliveryQueueItem(request, S, S, sender, words, "account", process ?? source.Process!, time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, lane.Offer(request, S, sender, words, () => true, durable: item).State);
        await pump.WhenIdleAsync();
    }

    // E2E: the lane opens the host's mailbox; a proven Copilot reader's mail is filed, one doorbell is keyed into its console
    // and the opened reader serves the words; unproven, read-only or with the setting off, the message stays on the typed route.
    // The ring fences typed delivery until the transcript shows its text in a later turn, or the lane stays clear for 120 s.
    [Theory]
    [InlineData("proven", MessageDeliverySettings.All, "")]
    [InlineData("unproven", MessageDeliverySettings.All, "")]
    [InlineData("proven", MessageDeliverySettings.Off, "")]
    [InlineData("proven", MessageDeliverySettings.All, "read-only")]
    [InlineData("proven", MessageDeliverySettings.All, "settled")]
    [InlineData("proven", MessageDeliverySettings.All, "lane-clear")]
    [InlineData("proven", MessageDeliverySettings.All, "unsettled")]
    [InlineData("proven", MessageDeliverySettings.All, "settled-working")]
    [InlineData("proven", MessageDeliverySettings.All, "unreadable")]
    [InlineData("proven", MessageDeliverySettings.All, "skimmed")]
    [InlineData("proven", MessageDeliverySettings.All, "clear-broken")]
    public async Task The_lane_opens_the_host_mailbox_and_a_proven_reader_gets_mail_and_one_doorbell(string reader, string setting, string then)
    {
        if (!OperatingSystem.IsWindows()) { return; } // the queue store keeps items under DPAPI
        mode = setting;
        var (lane, pump) = Open(reader == "proven", then == "read-only"); using var owned = lane; await using var pumping = pump;
        Task Send(string words) => this.Send(lane, pump, words);
        await Send("private words");
        if (reader != "proven" || setting == MessageDeliverySettings.Off || then == "read-only")
        { Assert.Equal([S], typed.Sent); Assert.Empty(console.Sent); return; }
        Assert.Empty(typed.Sent);
        var ring = Doorbell.Format(new(0, 1, 1, 1, S))!;
        Assert.Equal<(string, bool)>([(ring, false), ("", true)], console.Sent.Select(s => (s.Text, s.Enter)));
        var page = opened!.Read(S, new([new PeerProcess(42, Started, "node.exe")], true), null);
        Assert.Null(page.Refused);
        Assert.Contains("private words", page.Text);
        if (then == "") { return; }
        mode = MessageDeliverySettings.Off;
        // #6191: a working turn has taken its message (TurnCount leaves it out); an unreadable transcript is unknown.
        source.Activity = new() { UserMessage = then is "settled" or "settled-working" or "unreadable" or "skimmed" ? ring : "a person's words", TurnCount = then is "settled-working" ? null : 1 };
        (source.Status, source.Transcript, source.Whole) = (then is "settled-working" ? SessionStatus.Working : SessionStatus.Idle, then is not "unreadable", then is not "skimmed");
        await Send("typed words");
        if (then is "lane-clear") { Assert.Empty(typed.Sent); time.Advance(TimeSpan.FromSeconds(121)); await Send("more typed words"); }
        if (then is "clear-broken") // #6191: an unknown incarnation breaks the clear window, which starts again
        {
            time.Advance(TimeSpan.FromSeconds(100)); source.Process = new(42, null); await this.Send(lane, pump, "words", new(42, Started));
            source.Process = new(42, Started); time.Advance(TimeSpan.FromSeconds(21)); await Send("more words");
        }
        Assert.Equal(then is "unsettled" or "unreadable" or "clear-broken" ? [] : [S], typed.Sent);
    }

    // #6191: a recovery Enter is held unless the ring's transcript, read again at the key, shows another message last, and
    // given up once a prompt was consumed after the ring: the box's exact pointer may then be a person's recall of it.
    [Theory, InlineData("other"), InlineData("shown"), InlineData("none"), InlineData("later")]
    public async Task A_recovery_Enter_is_held_while_the_transcript_already_shows_the_ring(string said)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        console.Next = (999, InjectionStatus.NothingTyped);
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words");
        var entered = console.Sent.Count(s => s.Enter);
        (console.Next, mode, source.Activity) = ((999, null), MessageDeliverySettings.Off, new() { UserMessage = said switch { "shown" => Doorbell.Format(new(0, 1, 1, 1, S)), "other" or "later" => "a person's words", _ => null }, TurnCount = said == "later" ? 1 : null });
        await Send(lane, pump, "typed words");
        Assert.Equal(said is "other" ? entered + 1 : entered, console.Sent.Count(s => s.Enter));
    }

    // #6191: the doorbell keys only the session's live incarnation, not one its records still owe.
    [Fact]
    public async Task A_doorbell_types_nothing_into_a_replacement_the_records_still_owe()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        source.Process = new(42, Started.AddSeconds(1)); // not yet observed, so the first stays proven
        await Send(lane, pump, "private words", new(42, Started));
        Assert.Empty(console.Sent);
    }

    [Fact]
    public async Task The_host_mailbox_sweeps_at_the_configured_TTL_and_obeys_the_lane_switch()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        (ttl, console.AfterPaste) = (2, () => laneOn = false);
        var (lane, pump) = Open(reader: true); await using var pumping = pump;
        string State() => string.Join(",", journal!.Mailbox(S).Select(e => e.State + e.Reason));
        await Send(lane, pump, "private words");
        Assert.DoesNotContain(console.Sent, s => s.Enter);
        time.Advance(TimeSpan.FromMinutes(1)); Assert.Equal("mailboxed", State());
        time.Advance(TimeSpan.FromMinutes(1)); Assert.Equal("droppedttl", State());
        (laneOn, console.AfterPaste) = (true, null);
        await Send(lane, pump, "more words");
        var swept = logs.Count; Assert.EndsWith("mailboxed", State());
        lane.Dispose(); time.Advance(TimeSpan.FromMinutes(5));
        Assert.EndsWith("mailboxed", State()); Assert.Equal(swept, logs.Count);
    }

    // #6191: a journaled pending ring keeps typing fenced though the mailbox that would settle it did not open.
    [Fact]
    public async Task A_pending_ring_fences_typed_delivery_when_the_mailbox_does_not_open()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: true, mailbox: false); using var owned = lane; await using var pumping = pump;
        journal!.Ring(S, new(Guid.NewGuid().ToString("D"), 0, 1, 1, 1, 0, 42, Started.UtcTicks, time.GetUtcNow()));
        await Send(lane, pump, "private words");
        Assert.Empty(typed.Sent);
    }

    // #6191: a failed inbox commit or sweep append latches the host's delivery gate before it returns.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_failed_inbox_commit_or_sweep_append_latches_the_delivery_gate(bool commit)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        ttl = 2;
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words");
        ProcessAncestry caller = new([new PeerProcess(42, Started, "node.exe")], true);
        var page = commit ? opened!.Read(S, caller).Page : null;
        failing = true;
        if (commit) { Assert.Throws<IOException>(() => opened!.Commit(S, caller, page!)); } else { time.Advance(TimeSpan.FromMinutes(2)); }
        Assert.True(journal!.Uncertain);
        Assert.Null(gate.TryExclude(TimeSpan.FromSeconds(1), out var blocker)); Assert.Equal(DeliveryGate.Blocker.JournalUncertain, blocker);
    }

    sealed class Guard : ITargetGuard { public string? Refusal; public string? Refuse(int processId) => Refusal; }
    sealed class Running : AgentBridge.Host.Core.Processes.IProcessInspector
    {
        public List<AgentBridge.Host.Core.Processes.AgentProcess> Listed = [new(42, Started, null)];
        public IReadOnlyList<AgentBridge.Host.Core.Processes.AgentProcess> GetAgentProcesses(AgentKind agent) => agent == AgentKind.Copilot ? Listed : [];
    }

    // #6191: each key, the recovery Enter too, holds the reply path's final effect fence: the target guard passes the bound process,
    // the OS still runs that incarnation, and a read of its transcript is readable with nothing asking and, after the paste, no prompt
    // of the person's. With no guard or no process list nothing is keyed.
    [Theory]
    [InlineData("ok", "Submitted"), InlineData("guard", "NotTyped"), InlineData("no-guard", "NotTyped"), InlineData("no-transcript", "NotTyped")]
    [InlineData("gone-after-paste", "Interrupted"), InlineData("guard-after-paste", "Interrupted"), InlineData("recovery", "Interrupted")]
    [InlineData("no-inspector", "NotTyped"), InlineData("replaced", "NotTyped"), InlineData("replaced-after-paste", "Interrupted")]
    [InlineData("prompted-after-paste", "Interrupted"), InlineData("prompted", "Interrupted"), InlineData("recovered", "Interrupted")]
    public void Each_doorbell_key_holds_the_target_guard_and_a_fresh_readable_transcript(string why, string keys)
    {
        var transcript = Path.Combine(folder, "session-state", S, "events.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        if (why != "no-transcript") { File.WriteAllText(transcript, "{\"type\":\"user.message\",\"data\":{\"content\":\"before\"}}\n"); }
        void Prompt() => File.AppendAllText(transcript, "{\"type\":\"user.message\",\"data\":{\"content\":\"mine\"}}\n");
        var guard = new Guard { Refusal = why == "guard" ? "elevated" : null };
        var running = new Running();
        if (why == "replaced") { running.Listed = [new(42, Started.AddSeconds(1), null)]; }
        console.AfterPaste = () =>
        {
            if (why == "gone-after-paste") { File.Delete(transcript); }
            if (why == "guard-after-paste") { guard.Refusal = "elevated"; }
            if (why == "replaced-after-paste") { running.Listed = []; }
            if (why == "prompted-after-paste") { Prompt(); }
        };
        var composer = new CopilotDoorbellComposer(source.Get, source.ProcessOf, console, null,
            LiteComposition.KeyFence(folder, why == "no-guard" ? null : guard, why == "no-inspector" ? null : running));
        Assert.Equal(keys, "" + composer.Type(S, Ring, () => true, () => why is not ("recovery" or "prompted" or "recovered")));
        if (why == "recovery") { File.Delete(transcript); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); }
        // The person recalled the pointer and sent it by hand: the box looks the same, so recovery must not press Enter again.
        if (why == "prompted") { Prompt(); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); }
        if (why == "recovered") { Assert.True(composer.SubmitOwnPrefix(S, Ring, () => true)); }
        Assert.Equal(why is "ok" or "recovered", console.Sent.Any(s => s.Enter));
    }
}
