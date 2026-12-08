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
public sealed class MailboxActivationTests : IDisposable
{
    const string S = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b";
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-mailbox-activation-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly Sessions source = new();
    readonly Console console = new();
    static readonly DateTimeOffset Started = new(2026, 12, 5, 19, 0, 0, TimeSpan.Zero);

    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    // Copilot CLI 1.0.105's rail box (ReplyFlowTests.CopilotIdle), empty or holding `line`, and its footer then.
    static List<string> Box(string line = "", int width = 999) =>
        ["\u25CF Done.", "", "\u257B\u2584\u2584\u2584\u2584\u2584\u2584\u2584\u2584", .. line.Length == 0 ? ["\u2503"] : System.Text.RegularExpressions.Regex.Matches(line, $"(.{{1,{width}}})(?: |$)").Select(m => $"\u2503 {m.Groups[1].Value}"), "\u2579\u2580\u2580\u2580\u2580\u2580\u2580\u2580\u2580",
            line.Length == 0 ? " \u2190 open sidebar \u00B7 Interactive \u00B7 Allow All \u00B7 / commands \u00B7 ? help \u00B7 tab next tab" : " Interactive \u00B7 Allow All \u00B7 @ files \u00B7 # issues"];

    sealed class Sessions : ISessionSource
    {
        public SessionProcess? Process = new(42, Started);
        public Activity Activity = new();
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed;
        public void Change() => Changed?.Invoke(this, new(SessionChangeKind.Upserted, S, null, 1));
        public SessionProcess? ProcessOf(string id) => id == S ? Process : null;
        public IReadOnlyList<Session> Snapshot() => [new() { Id = S, Agent = AgentKind.Copilot, Status = SessionStatus.Idle, StatusSince = Started, UpdatedAt = Started, Activity = Activity, ProcessId = Process?.Id }];
        public Session? Get(string id) => Snapshot().FirstOrDefault(s => s.Id == id);
        public SessionList List(string? cursor = null) => throw new NotSupportedException();
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // As the worker: a failing fence, a moved expected row or a failing check types nothing; a paste then shows in the box.
    sealed class Console : IConsoleInjector
    {
        public volatile List<string> Rows = Box();
        public readonly List<KeySend> Sent = [];
        public Action? AfterPaste;
        public (int Width, InjectionStatus? Enter) Next = (999, null);
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) => Task.FromResult(new ConsoleScreen(Rows, null));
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
            return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "ok"));
        }
    }

    [Fact]
    public void The_Copilot_composer_pastes_into_an_empty_idle_box_and_presses_Enter_only_on_a_fresh_read_of_exactly_its_text()
    {
        var text = Doorbell.Format(new(1, 1, 1, 1, S))!;
        Assert.Equal(DoorbellKeys.Submitted, new CopilotDoorbellComposer(_ => 42, console).Type(S, text, () => true, () => true));
        Assert.Equal([(text, false), ("", true)], console.Sent.Select(s => (s.Text, s.Enter)));
    }

    // A doorbell wider than the window wraps over rows; the box still holds exactly its text, so Enter follows.
    [Fact]
    public void A_wrapped_doorbell_is_still_its_own_text_and_takes_Enter()
    {
        console.Next = (60, null);
        Assert.Equal(DoorbellKeys.Submitted, new CopilotDoorbellComposer(_ => 42, console).Type(S, Doorbell.Format(new(1, 1, 1, 1, S))!, () => true, () => true));
    }

    // Recovery Enter: a refusal before the key is false (it may be retried); a lost or interrupted Enter is unknown (spent).
    [Theory, InlineData(null, true), InlineData(InjectionStatus.Interrupted, null), InlineData(InjectionStatus.NothingTyped, false)]
    public void The_recovery_Enter_reports_unknown_when_its_key_may_have_landed(InjectionStatus? enter, bool? keyed)
    {
        var text = Doorbell.Format(new(1, 1, 1, 1, S))!;
        (console.Rows, console.Next) = (Box(text), (999, enter));
        Assert.Equal(keyed, new CopilotDoorbellComposer(_ => 42, console).SubmitOwnPrefix(S, text, () => true));
        Assert.False(new CopilotDoorbellComposer(_ => 42, console).SubmitOwnPrefix(S, "other", () => true));
        console.Rows = [.. Box(text, 60).Take(4), "\u2503", .. Box(text, 60).Skip(4)]; Assert.False(new CopilotDoorbellComposer(_ => 42, console).SubmitOwnPrefix(S, text, () => true));
    }

    [Fact]
    public void A_host_turning_read_only_after_the_paste_presses_no_Enter()
    {
        var writable = true; console.AfterPaste = () => writable = false;
        Assert.Equal(DoorbellKeys.Interrupted, new CopilotDoorbellComposer(_ => 42, console, () => writable).Type(S, Doorbell.Format(new(1, 1, 1, 1, S))!, () => true, () => true));
        Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    [Theory]
    [InlineData("draft", "NotTyped", 0)]
    [InlineData("working", "NotTyped", 0)]
    [InlineData("no-process", "NotTyped", 0)]
    [InlineData("paste-fence", "NotTyped", 0)]
    [InlineData("enter-fence", "Interrupted", 1)]
    [InlineData("foreign-after-paste", "Uncertain", 1)]
    public void The_Copilot_composer_types_nothing_unsafe_and_never_submits_a_box_it_did_not_fill(string why, string keys, int sends)
    {
        if (why == "draft") { console.Rows = Box("a person's draft"); }
        if (why == "working") { console.Rows = [.. Box().Take(5), " \u25D0 Working esc interrupt \u00B7 ctrl+q enqueue"]; }
        if (why == "foreign-after-paste") { console.AfterPaste = () => console.Rows = Box("someone else's words"); }
        var composer = new CopilotDoorbellComposer(_ => why == "no-process" ? null : 42, console);
        Assert.Equal(keys, "" + composer.Type(S, Doorbell.Format(new(1, 1, 1, 1, S))!, () => why != "paste-fence", () => why != "enter-fence"));
        Assert.Equal(sends, console.Sent.Count);
        Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    [Fact]
    public void A_successful_read_proves_only_the_current_incarnation_and_a_new_process_closes_it()
    {
        var adverts = new InboxReaderAdverts(source);
        var gate = new ProvenReaderGate(adverts);
        var first = new DoorbellTarget(S, 42, Started.UtcTicks);
        Assert.False(gate.Proven(first));
        adverts.Read(S);
        Assert.True(gate.Proven(first));
        source.Change();
        Assert.True(gate.Proven(first));
        source.Process = new(43, Started.AddMinutes(1));
        source.Change();
        Assert.False(gate.Proven(first));
        Assert.False(gate.Proven(new(S, 43, Started.AddMinutes(1).UtcTicks)));
    }

    sealed class Typed : ISessionReplier
    {
        public readonly List<string> Sent = [];
        public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default,
            DeliveryWatch? watch = null) { Sent.Add(request.Id); throw new InvalidOperationException("typed"); }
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
    public async Task The_lane_opens_the_host_mailbox_and_a_proven_reader_gets_mail_and_one_doorbell(string reader, string mode, string then)
    {
        if (!OperatingSystem.IsWindows()) { return; } // the queue store keeps items under DPAPI
        var gate = new DeliveryGate(time);
        var adverts = new InboxReaderAdverts(source);
        MailboxReader? opened = null;
        var typed = new Typed();
        Func<DeliveryQueueItem, (Func<bool>, Func<bool>)> recovery = _ => (() => true, () => false);
        using var lane = new LaneComposition(() => new() { LaneDelivery = true }, () => true, gate, typed,
            new((_, _) => Task.FromResult<(bool?, bool?)>((true, true)), time), folder, _ => { }, time,
            () => new DeliveryJournal(new byte[32], _ => { }, _ => { }, time: time), () => new DeliveryJournal(new byte[32], _ => { }, _ => { }), recovery: recovery)
        {
            OpenMailbox = LiteComposition.Mailbox(source, console, folder, () => mode, recovery, () => "account", gate, adverts, r => opened = r, time, _ => { },
                () => then == "read-only" ? "read-only" : null),
        };
        Assert.Equal(LaneStatus.Ready, lane.Resolve().Status);
        if (reader == "proven") { adverts.Read(S); }
        await using var pump = new DeliveryDispatchPump(lane, source, _ => { });
        async Task Send(string words)
        {
            var (request, sender) = (Guid.NewGuid(), new DeliverySender("peer"));
            var item = new DeliveryQueueItem(request, S, S, sender, words, "account", source.Process!, time.GetUtcNow());
            Assert.Equal(DeliveryOfferState.Queued, lane.Offer(request, S, sender, words, () => true, durable: item).State);
            await pump.WhenIdleAsync();
        }
        await Send("private words");
        if (reader != "proven" || mode == MessageDeliverySettings.Off || then == "read-only")
        {
            Assert.Equal([S], typed.Sent);
            Assert.Empty(console.Sent);
            return;
        }
        Assert.Empty(typed.Sent);
        var ring = Doorbell.Format(new(0, 1, 1, 1, S))!;
        Assert.Equal<(string, bool)>([(ring, false), ("", true)], console.Sent.Select(s => (s.Text, s.Enter)));
        var page = opened!.Read(S, new([new PeerProcess(42, Started, "node.exe")], true), null);
        Assert.Null(page.Refused);
        Assert.Contains("private words", page.Text);
        if (then == "") { return; }
        mode = MessageDeliverySettings.Off;
        source.Activity = new() { UserMessage = then == "settled" ? ring : "a person's words", TurnCount = 1 };
        await Send("typed words");
        if (then == "lane-clear") { Assert.Empty(typed.Sent); time.Advance(TimeSpan.FromSeconds(121)); await Send("more typed words"); }
        Assert.Equal(then == "unsettled" ? [] : [S], typed.Sent);
    }
}
