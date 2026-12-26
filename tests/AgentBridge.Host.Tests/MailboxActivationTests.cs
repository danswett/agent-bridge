using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #5865: the host's lane mailbox, inbox reads proving readers, and the Copilot composer pasting only into an empty safe box and submitting only its exact text.
public sealed partial class MailboxActivationTests : IDisposable
{
    const string S = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b";
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-mailbox-activation-" + Guid.NewGuid().ToString("N"));
    string folder => Path.Combine(root, "default");
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly Sessions source = new();
    readonly Console console = new();
    static readonly DateTimeOffset Started = new(2026, 12, 5, 19, 0, 0, TimeSpan.Zero);
    static readonly DoorbellTarget First = new(S, 42, Started.UtcTicks);
    static readonly string Ring = Doorbell.Format(new(1, 1, 1, 1, S))!;
    CopilotDoorbellComposer Composer(Func<bool>? live = null) => new(source.GetForDelivery, source.ProcessOf, console, live);

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    static List<string> Box(string line = "", int width = 177, int cells = 180) =>
        ["\u25CF Done.", "", "\u257B" + new string('\u2584', cells), .. line.Length == 0 ? ["\u2503"] : System.Text.RegularExpressions.Regex.Matches(line, $"(.{{1,{width}}})(?: |$)").Select(m => $"\u2503 {m.Groups[1].Value}"), "\u2579" + new string('\u2580', cells),
            line.Length == 0 ? " \u2190 open sidebar \u00B7 Interactive \u00B7 Allow All \u00B7 / commands \u00B7 ? help \u00B7 tab next tab" : " Interactive \u00B7 Allow All \u00B7 @ files \u00B7 # issues"];

    sealed class Sessions : ISessionSource
    {
        public SessionProcess? Process = new(42, Started); public Activity Activity = new() { Turn = "before" }; public SessionStatus Status = SessionStatus.Idle;
        public SessionStatus? DeliveryStatus; public Question? DeliveryQuestion;
        public bool Transcript = true, Whole = true; // read, and not skimmed
        public SessionStopSafetySnapshot? CaptureStopSafety() => new(1, null, [.. Snapshot().Select(s => new SessionStopSafety(s, Process, Transcript, Whole))]);
        public long Revision => 0; public event EventHandler<SessionChange>? Changed; public void Change() => Changed?.Invoke(this, new(SessionChangeKind.Upserted, S, null, 1));
        public readonly Dictionary<string, SessionProcess> Others = []; // further live sessions (#7699)
        public SessionProcess? ProcessOf(string id) => id == S ? Process : Others.GetValueOrDefault(id); public Session? Get(string id) => Snapshot().FirstOrDefault(s => s.Id == id);
        public Session? GetForDelivery(string id) => Get(id) is { } live ? live with { Status = DeliveryStatus ?? live.Status, Question = DeliveryQuestion } : null;
        public IReadOnlyList<Session> Snapshot() => [new() { Id = S, Agent = AgentKind.Copilot, Status = Status, StatusSince = Started, UpdatedAt = Started, Activity = Activity, ProcessId = Process?.Id },
            .. Others.Select(o => new Session { Id = o.Key, Agent = AgentKind.Copilot, Status = Status, StatusSince = Started, UpdatedAt = Started, Activity = Activity, ProcessId = o.Value.Id })];
        public SessionList List(string? cursor = null) => throw new NotSupportedException(); public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask; public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class Console : IConsoleInjector
    {
        public volatile List<string> Rows = Box(); public readonly List<KeySend> Sent = []; public Action? AfterPaste; public Action<KeySend, bool>? BeforeFence; public InjectionResult? PasteResult;
        public (int Width, InjectionStatus? Enter) Next = (177, null); public readonly Queue<List<string>> Frames = new(); // each read after the first draws the next
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        { var screen = new ConsoleScreen(Rows, null); if (Frames.TryDequeue(out var next)) { Rows = next; } return Task.FromResult(screen); }
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            var send = plan.Sends[0];
            BeforeFence?.Invoke(send, false);
            if (plan.Proceed?.Invoke() is not null || send.Checks?.Any(c => !c.Passes(Rows)) == true ||
                send.Expect?.Any(e => e.Row >= Rows.Count || Worker.Read(Rows[e.Row]) != Worker.Read(e.Text)) == true)
            { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, "stopped")); }
            BeforeFence?.Invoke(send, true);
            if (plan.Final?.Invoke() is not null) { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, "stopped")); }
            Sent.Add(send);
            if (send.Enter && Next.Enter is { } status) { return Task.FromResult(new InjectionResult(status, "lost")); }
            Rows = send.Enter || send.Text.EndsWith('\u0015') ? Box() : Box(send.Text, Next.Width, Next.Width + 3); // Ctrl+U: a clear
            if (!send.Enter) { AfterPaste?.Invoke(); }
            if (!send.Enter && PasteResult is { } pasted) { return Task.FromResult(pasted); }
            return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "ok") { TextWritten = send.Text.Length, TextFingerprint = InjectionResult.Fingerprint(send.Text) });
        }
    }

    [Theory, InlineData("plain"), InlineData("background"), InlineData("frames")]
    public void The_Copilot_composer_pastes_into_an_empty_idle_box_and_presses_Enter_only_on_a_fresh_read_of_exactly_its_text(string box)
    {
        if (box == "background")
        {
            source.Activity = new() { Background = new() { Agents = 1 } };
            console.Rows = [.. Box().SkipLast(1).Select(r => r.StartsWith('\u257B') || r.StartsWith('\u2579') ? r + new string(r[^1], 80) : r), Box()[^1] + " \u00B7 esc stop agents"];
        }
        if (box == "frames") { console.AfterPaste = () => { console.Rows = Box(Ring[..Ring.IndexOf(' ', 30)]); console.Frames.Enqueue(Box(Ring[..Ring.IndexOf(' ', 80)])); console.Frames.Enqueue(Box(Ring)); }; }
        Assert.Equal(DoorbellKeys.Submitted, Composer().Type(S, Ring, () => true, () => true));
        Assert.Equal([(Ring, false), ("", true)], console.Sent.Select(s => (s.Text, s.Enter)));
    }

    [Theory, InlineData(false), InlineData(true)]
    public void A_post_paste_newline_or_unproven_wrap_never_submits_or_retains_ownership(bool wrapped)
    {
        var split = Ring.IndexOf(" n=", StringComparison.Ordinal);
        console.AfterPaste = () => console.Rows = wrapped ? Box(Ring, 60) :
            [.. Box().Take(3), "\u2503 " + Ring[..split], "\u2503 " + Ring[(split + 1)..], .. Box(Ring).TakeLast(2)];
        var composer = Composer();
        Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => true));
        console.Rows = Box(Ring); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        Assert.Single(console.Sent); Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    [Theory, InlineData("full"), InlineData("short"), InlineData("fingerprint"), InlineData("unknown-submit")]
    public void An_interrupted_paste_is_recoverable_only_with_complete_proven_unsubmitted_write_evidence(string evidence)
    {
        console.PasteResult = new(InjectionStatus.Interrupted, "last-key-up")
        { TextWritten = Ring.Length - (evidence == "short" ? 1 : 0), TextFingerprint = InjectionResult.Fingerprint(evidence == "fingerprint" ? "other" : Ring), SubmitWritten = evidence == "unknown-submit" ? null : false };
        var composer = Composer();
        Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => true));
        Assert.DoesNotContain(console.Sent, s => s.Enter);
        Assert.Equal(evidence == "full", composer.SubmitOwnPrefix(S, Ring, () => true));
    }

    [Theory]
    [InlineData("paste", false), InlineData("paste", true), InlineData("enter", false), InlineData("enter", true)]
    [InlineData("recovery", false), InlineData("recovery", true)]
    public void Launch_readiness_is_rechecked_before_every_doorbell_key_at_both_worker_fences(string phase, bool final)
    {
        var transcript = Path.Combine(folder, "session-state", S, "events.jsonl"); Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        File.WriteAllText(transcript, "{\"type\":\"user.message\",\"data\":{\"content\":\"before\"}}\n");
        var held = false;
        var composer = new CopilotDoorbellComposer(source.GetForDelivery, source.ProcessOf, console, null,
            LiteComposition.KeyFence(folder, new Guard(), new Running(), _ => held ? "launch-held" : null));
        if (phase == "recovery") { Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => false)); }
        console.BeforeFence = (send, last) => { if (last == final && send.Enter == (phase != "paste")) { held = true; } };
        if (phase == "recovery") { Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); }
        else { Assert.Equal(phase == "paste" ? DoorbellKeys.NotTyped : DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => true)); }
        Assert.Equal(phase == "paste" ? 0 : 1, console.Sent.Count); Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    [Theory, InlineData(null, true), InlineData(InjectionStatus.Interrupted, null), InlineData(InjectionStatus.NothingTyped, false)]
    public void The_recovery_Enter_reports_unknown_when_its_key_may_have_landed(InjectionStatus? enter, bool? keyed)
    {
        var composer = Interrupted();
        Assert.False(composer.SubmitOwnPrefix(S, "other", () => true)); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => false));
        console.Next = (999, enter); Assert.Equal(keyed, composer.SubmitOwnPrefix(S, Ring, () => true));
        console.Next = (999, null); Assert.Equal(keyed == false, composer.SubmitOwnPrefix(S, Ring, () => true));
    }

    CopilotDoorbellComposer Interrupted()
    { var composer = Composer(); Assert.Equal(DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => false)); return composer; }

    [Fact]
    public void Recovery_never_submits_text_this_composer_did_not_write_into_this_incarnation()
    {
        var composer = Interrupted();
        source.Process = new(43, Started); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        source.Process = new(42, Started.AddSeconds(1)); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); // #6191: a reused pid is another incarnation
        source.Process = new(42, Started); Assert.False(Composer().SubmitOwnPrefix(S, Ring, () => true)); Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Recovery_spends_its_ownership_on_a_box_not_read_back_exactly(bool gap)
    {
        var composer = Interrupted(); console.Rows = gap ? [.. Box(Ring).Take(3), "\u2503", .. Box(Ring).Skip(3)] : Box(Ring, 60);
        Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        console.Rows = Box(Ring); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    // Owner P0 (Dec 14): an Enter the CLI absorbed leaves the pointer in the box; only text this composer wrote whole and entered, read
    // back exactly in the same incarnation, is entered again. Other words spend the evidence; a recovered or never-entered ring has none.
    [Fact]
    public void Only_its_own_entered_pointer_still_in_the_box_is_entered_again()
    {
        var composer = Composer();
        Assert.False(composer.ReenterOwn(S, Ring, () => true)); // nothing entered yet
        Assert.Equal(DoorbellKeys.Submitted, composer.Type(S, Ring, () => true, () => true));
        console.Rows = Box(Ring); // absorbed: still there
        Assert.False(composer.ReenterOwn(S, "other", () => true));
        Assert.False(composer.ReenterOwn(S, Ring, () => false));
        Assert.True(composer.ReenterOwn(S, Ring, () => true));
        Assert.Equal([false, true, true], console.Sent.Select(s => s.Enter));
        console.Rows = Box(Ring + " and more"); Assert.False(composer.ReenterOwn(S, Ring, () => true));
        console.Rows = Box(Ring); Assert.False(composer.ReenterOwn(S, Ring, () => true)); // spent on the other box
        console.Rows = Box(); Assert.Equal(DoorbellKeys.Submitted, composer.Type(S, Ring, () => true, () => true));
        console.Rows = Box(Ring); source.Process = new(42, Started.AddSeconds(1)); Assert.False(composer.ReenterOwn(S, Ring, () => true)); // another incarnation
        source.Process = new(42, Started); console.Rows = Box(); Assert.False(Interrupted().ReenterOwn(S, Ring, () => true)); // never entered
        Assert.Equal(3, console.Sent.Count(s => s.Enter));
    }

    // Chief S54 (Dec 15): after a host restart the composer has no write evidence; a recovered ring's journal incarnation stands in for it
    // only when it is the live one, and the exact one-row read still gates the Enter.
    [Fact]
    public void A_recovered_ring_is_entered_again_only_for_its_own_live_incarnation_on_an_exact_read()
    {
        var composer = Composer();
        var mine = (42, Started.UtcTicks);
        console.Rows = Box(Ring);
        Assert.False(composer.ReenterOwn(S, Ring, () => true, (42, Started.AddSeconds(2).UtcTicks))); // another incarnation's ring
        Assert.False(composer.ReenterOwn(S, Ring, () => true, (43, Started.UtcTicks)));
        console.Rows = Box(Ring + " and more"); Assert.False(composer.ReenterOwn(S, Ring, () => true, mine));
        console.Rows = Box("a person's words"); Assert.False(composer.ReenterOwn(S, Ring, () => true, mine));
        console.Rows = Box(Ring); Assert.False(composer.ReenterOwn(S, Ring, () => false, mine));
        Assert.DoesNotContain(console.Sent, s => s.Enter);
        Assert.True(composer.ReenterOwn(S, Ring, () => true, mine));
        console.Rows = Box(Ring); Assert.True(composer.ReenterOwn(S, Ring, () => true)); // its own Enter is now this process's evidence
        Assert.Equal(2, console.Sent.Count(s => s.Enter));
    }

    // The restart also lost the real final-effect fence's paste anchor: a recovered Enter takes the paste's fresh proof (guard, running
    // incarnation, launch not held, a readable transcript asking nothing and ending at a complete event) and anchors later keys on it.
    [Theory, InlineData("ok"), InlineData("held"), InlineData("asking"), InlineData("partial"), InlineData("no-transcript")]
    public void A_recovered_rings_Enter_takes_the_real_fences_fresh_proof(string why)
    {
        var transcript = Path.Combine(folder, "session-state", S, "events.jsonl"); Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        if (why != "no-transcript")
        {
            File.WriteAllText(transcript, (why == "asking" ? "{\"type\":\"tool.execution_start\",\"data\":{\"toolName\":\"ask_user\",\"toolCallId\":\"q\"}}\n" : "")
                + "{\"type\":\"user.message\",\"data\":{\"content\":\"before\"}}\n" + (why == "partial" ? "{\"type\":\"user.message\",\"data\":{\"content\":\"mi" : ""));
        }
        var composer = new CopilotDoorbellComposer(source.GetForDelivery, source.ProcessOf, console, null,
            LiteComposition.KeyFence(folder, new Guard(), new Running(), _ => why == "held" ? "launch-held" : null));
        console.Rows = Box(Ring); Assert.Equal(why == "ok", composer.ReenterOwn(S, Ring, () => true, (42, Started.UtcTicks)));
        if (why == "ok") { console.Rows = Box(Ring); Assert.True(composer.ReenterOwn(S, Ring, () => true)); } // anchored: a later key holds on it
        Assert.Equal(why == "ok" ? 2 : 0, console.Sent.Count(s => s.Enter));
    }

    [Fact]
    public void Recovery_keeps_its_ownership_through_a_box_still_drawing_its_text()
    {
        var composer = Interrupted();
        console.Rows = Box(Ring[..Ring.IndexOf(' ', 30)]); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true));
        console.Rows = Box(Ring); Assert.True(composer.SubmitOwnPrefix(S, Ring, () => true));
    }

    // Chief S54 P0 (Dec 16): a doorbell cut short in the paste, or left whole once its Enters are spent, is cleared with Ctrl+End then
    // Ctrl+U and no Enter, only when this incarnation's idle box holds on one exact row a start of the caller's own line.
    [Fact]
    public void Only_a_start_of_its_own_line_on_one_exact_row_of_this_incarnations_idle_box_is_cleared()
    {
        var composer = Composer(); var mine = (42, Started.UtcTicks); var start = Ring[..Ring.IndexOf(' ', 30)];
        Assert.False(composer.ClearOwn(S, Ring, () => true)); // an empty box
        console.Rows = Box("a person's words"); Assert.False(composer.ClearOwn(S, Ring, () => true));
        console.Rows = Box(Ring + " and more"); Assert.False(composer.ClearOwn(S, Ring, () => true));
        console.Rows = Box(Ring, 60); Assert.False(composer.ClearOwn(S, Ring, () => true)); // two rows: Ctrl+U takes only one
        console.Rows = Box(start);
        Assert.False(composer.ClearOwn(S, Ring, () => true, (42, Started.AddSeconds(2).UtcTicks))); // another incarnation's ring
        Assert.False(composer.ClearOwn(S, Ring, () => false, mine));
        source.DeliveryStatus = SessionStatus.Working; Assert.False(composer.ClearOwn(S, Ring, () => true, mine)); source.DeliveryStatus = null;
        Assert.Empty(console.Sent);
        Assert.True(composer.ClearOwn(S, Ring, () => true, mine));
        console.Rows = Box(Ring); Assert.True(composer.ClearOwn(S, Ring, () => true));
        Assert.Equal(["\u001b[1;5F\u0015", "\u001b[1;5F\u0015"], console.Sent.Select(s => s.Text));
        Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    // No paste anchor survives a restart or a refused key, so a clear of its own words takes the real fence's fresh proof.
    [Theory, InlineData("ok"), InlineData("held"), InlineData("asking")]
    public void A_clear_with_no_paste_anchor_takes_the_real_fences_fresh_proof(string why)
    {
        var transcript = Path.Combine(folder, "session-state", S, "events.jsonl"); Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        File.WriteAllText(transcript, (why == "asking" ? "{\"type\":\"tool.execution_start\",\"data\":{\"toolName\":\"ask_user\",\"toolCallId\":\"q\"}}\n" : "")
            + "{\"type\":\"user.message\",\"data\":{\"content\":\"before\"}}\n");
        var composer = new CopilotDoorbellComposer(source.GetForDelivery, source.ProcessOf, console, null,
            LiteComposition.KeyFence(folder, new Guard(), new Running(), _ => why == "held" ? "launch-held" : null));
        console.Rows = Box(Ring[..Ring.IndexOf(' ', 30)]);
        Assert.Equal(why == "ok", composer.ClearOwn(S, Ring, () => true, (42, Started.UtcTicks)));
        Assert.Equal(why == "ok" ? 1 : 0, console.Sent.Count);
    }

    [Fact]
    public void A_host_turning_read_only_after_the_paste_presses_no_Enter()
    {
        var writable = true; console.AfterPaste = () => writable = false;
        Assert.Equal(DoorbellKeys.Interrupted, Composer(() => writable).Type(S, Ring, () => true, () => true)); Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    [Theory]
    [InlineData("paste", false), InlineData("paste", true), InlineData("enter", false), InlineData("enter", true)]
    [InlineData("recovery", false), InlineData("recovery", true)]
    public void Every_doorbell_key_rechecks_a_host_only_Ending_override_at_both_worker_fences(string phase, bool final)
    {
        var composer = phase == "recovery" ? Interrupted() : Composer();
        console.BeforeFence = (send, last) =>
        {
            if (last == final && send.Enter == (phase != "paste")) { source.DeliveryStatus = SessionStatus.Ending; }
        };
        if (phase == "recovery") { Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); }
        else { Assert.Equal(phase == "paste" ? DoorbellKeys.NotTyped : DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => true)); }
        Assert.Equal(SessionStatus.Idle, source.Get(S)!.Status);
        Assert.Equal(phase == "paste" ? 0 : 1, console.Sent.Count);
        Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    [Theory, InlineData("question"), InlineData("working"), InlineData("waiting"), InlineData("errored")]
    public void A_fresh_delivery_state_that_is_not_ready_never_submits_the_pasted_pointer(string state)
    {
        console.AfterPaste = () =>
        {
            source.DeliveryStatus = state switch { "working" => SessionStatus.Working, "waiting" => SessionStatus.Waiting, "errored" => SessionStatus.Errored, _ => SessionStatus.Idle };
            if (state == "question") { source.DeliveryQuestion = new() { Id = "q", Kind = QuestionKind.Approval, Message = "Allow?", AskedAt = Started }; }
        };
        Assert.Equal(DoorbellKeys.Interrupted, Composer().Type(S, Ring, () => true, () => true));
        Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    [Theory]
    [InlineData(SessionStatus.Idle, "paste"), InlineData(SessionStatus.Working, "paste")]
    [InlineData(SessionStatus.Idle, "enter"), InlineData(SessionStatus.Working, "enter")]
    [InlineData(SessionStatus.Idle, "recovery"), InlineData(SessionStatus.Working, "recovery")]
    public void A_fresh_background_wait_holds_every_doorbell_key_until_the_turn_ends(SessionStatus status, string phase)
    {
        source.Activity = new() { Background = new() { Agents = 1 } };
        var composer = phase == "recovery" ? Interrupted() : Composer();
        void Wait()
        {
            source.DeliveryStatus = status;
            console.Rows[^1] += " Waiting for background agents " + (phase == "paste" ? "ctrl+c stop agents" : "ctrl+c clear input");
        }
        if (phase == "paste")
        {
            Assert.True(composer.CanType(S, Ring));
            Wait();
            Assert.False(composer.CanType(S, Ring));
        }
        else if (phase == "enter") { console.AfterPaste = Wait; }
        else { Wait(); }
        if (phase == "recovery") { Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); }
        else { Assert.Equal(phase == "paste" ? DoorbellKeys.NotTyped : DoorbellKeys.Interrupted, composer.Type(S, Ring, () => true, () => true)); }
        Assert.Equal(phase == "paste" ? 0 : 1, console.Sent.Count);
        Assert.DoesNotContain(console.Sent, send => send.Enter);
        if (phase != "paste")
        {
            source.DeliveryStatus = SessionStatus.Idle; console.Rows = Box(Ring);
            Assert.True(composer.SubmitOwnPrefix(S, Ring, () => true));
            Assert.Single(console.Sent, send => send.Enter);
        }
    }

    [Theory, InlineData(""), InlineData("someone else's words")]
    public void Ownership_ends_once_the_box_is_seen_without_its_text(string seen)
    {
        var composer = Interrupted();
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
        Assert.Equal(sends, console.Sent.Count); Assert.DoesNotContain(console.Sent, s => s.Enter);
    }

    [Fact]
    public void A_successful_read_proves_only_the_current_incarnation_and_a_new_process_closes_it()
    {
        var adverts = new InboxReaderAdverts(source); var gate = new ProvenReaderGate(adverts); var first = new DoorbellTarget(S, 42, Started.UtcTicks);
        Assert.False(gate.Proven(first)); adverts.Read(first); Assert.True(gate.Proven(first));
        source.Change(); Assert.True(gate.Proven(first));
        source.Process = new(43, Started.AddMinutes(1)); source.Change(); Assert.False(gate.Proven(first));
        adverts.Read(first); // #6191: a read bound to the replaced process proves neither
        Assert.False(gate.Proven(new(S, 43, Started.AddMinutes(1).UtcTicks)));
    }

    [Fact]
    public void A_read_proof_outlives_a_host_restart_and_a_moment_unseen_for_the_same_process_only()
    {
        var dir = Directory.CreateTempSubdirectory("ab-readers-").FullName;
        try
        {
            var first = new DoorbellTarget(S, 42, Started.UtcTicks);
            new InboxReaderAdverts(source, dir).Read(first);
            var restarted = new InboxReaderAdverts(source, dir); // a host restart or update; the agent's process lives on
            Assert.True(new ProvenReaderGate(restarted).Proven(first));
            source.Process = null; source.Change();
            var gate = new ProvenReaderGate(restarted); Assert.False(gate.Proven(first));
            source.Process = new(42, Started); source.Change(); Assert.True(gate.Proven(first)); // the same process seen again
            source.Process = new(43, Started.AddMinutes(1)); source.Change(); Assert.False(gate.Proven(first));
            var again = new ProvenReaderGate(new InboxReaderAdverts(source, dir));
            Assert.False(again.Proven(first)); Assert.False(again.Proven(new(S, 43, Started.AddMinutes(1).UtcTicks)));
            source.Process = new(42, Started); source.Change(); // a replaced process's proof was dropped for good
            Assert.False(new ProvenReaderGate(new InboxReaderAdverts(source, dir)).Proven(first));
        }
        finally { Directory.Delete(dir, true); }
    }

    // #8927 review: a restarted host re-estimates the same live process's start within SessionProcess.StartSlack; the kept proof
    // proves that live incarnation, so pre-restart mail is announced without a fresh read. Outside the slack it proves nothing.
    [Theory, InlineData(400, true), InlineData(2000, false)]
    public void A_kept_read_proof_proves_the_same_process_seen_again_at_a_restarts_re_estimated_start(int skewMs, bool proven)
    {
        var dir = Directory.CreateTempSubdirectory("ab-readers-").FullName;
        try
        {
            new InboxReaderAdverts(source, dir).Read(new DoorbellTarget(S, 42, Started.UtcTicks));
            source.Process = new(42, Started.AddMilliseconds(skewMs));
            var gate = new ProvenReaderGate(new InboxReaderAdverts(source, dir));
            Assert.Equal(proven, gate.Proven(new(S, 42, Started.AddMilliseconds(skewMs).UtcTicks)));
        }
        finally { Directory.Delete(dir, true); }
    }
    [Fact]
    public void A_reader_proven_long_ago_keeps_its_proof_through_a_moment_unseen_and_loses_it_only_after_seven_days_unseen()
    {
        var dir = Directory.CreateTempSubdirectory("ab-readers-").FullName;
        try
        {
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Started);
            var adverts = new InboxReaderAdverts(source, dir, clock); var gate = new ProvenReaderGate(adverts);
            var first = new DoorbellTarget(S, 42, Started.UtcTicks);
            adverts.Read(first); clock.Advance(TimeSpan.FromDays(8));
            source.Process = null; source.Change(); source.Process = new(42, Started); source.Change();
            Assert.True(gate.Proven(first));
            clock.Advance(TimeSpan.FromDays(8)); source.Process = null; // a host restart deep into that process's life, before the source sees it
            var restarted = new ProvenReaderGate(new InboxReaderAdverts(source, dir, clock));
            source.Process = new(42, Started); source.Change(); Assert.True(restarted.Proven(first));
            source.Process = null; source.Change(); clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromTicks(1)); source.Change();
            source.Process = new(42, Started); source.Change();
            Assert.False(gate.Proven(first));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_kept_proof_whose_process_was_replaced_while_the_host_was_down_is_dropped_for_good()
    {
        var dir = Directory.CreateTempSubdirectory("ab-readers-").FullName;
        try
        {
            var first = new DoorbellTarget(S, 42, Started.UtcTicks);
            new InboxReaderAdverts(source, dir).Read(first); // that host then stops: it sees no later change
            source.Process = new(43, Started.AddMinutes(1));
            var restarted = new InboxReaderAdverts(source, dir); var gate = new ProvenReaderGate(restarted);
            source.Process = new(42, Started); source.Change();
            Assert.False(gate.Proven(first));
        }
        finally { Directory.Delete(dir, true); }
    }

    sealed class Typed : ISessionReplier { public readonly List<string> Sent = []; public bool Available => true; public bool Complete;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default, DeliveryWatch? watch = null)
        {
            Sent.Add(request.Id);
            if (!Complete) { throw new InvalidOperationException("typed"); }
            if (request.StillCurrent?.Invoke() != true) { return Task.FromResult(new ReplyResult(AnswerOutcome.Refused)); }
            _ = request.HandoffText!();
            request.KeysGoing?.Invoke();
            return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
        } }

    readonly Typed typed = new(); string mode = MessageDeliverySettings.All;
    int ttl = 60; bool laneOn = true, failing; DeliveryJournal? journal; DeliveryGate gate = null!; readonly List<string> logs = []; MailboxReader? opened;
    bool fleet; Func<string, bool>? fleetProof; (bool? Idle, bool? Empty) laneBox = (true, true); InboxReaderAdverts adverts = null!;
    InboxReadOps inbox = null!; ProvenReaderGate readerProof = null!; string? refusal; readonly List<byte[]> written = [];
        Action<string>? onLog; void Log(string line) { logs.Add(line); onLog?.Invoke(line); }

    (LaneComposition Lane, DeliveryDispatchPump Pump) Open(bool reader, bool readOnly = false, bool mailbox = true, string profile = "default", bool held = false,
        IEnumerable<DeliveryJournalRecord>? replay = null)
    {
        var profileFolder = Path.Combine(root, profile);
        gate = new DeliveryGate(time); adverts = new InboxReaderAdverts(source);
        inbox = new InboxReadOps(() => opened, adverts);
        readerProof = new(adverts);
        Func<DeliveryQueueItem, (Func<bool>, Func<bool>)> recovery = _ => (() => true, () => false);
        var lane = new LaneComposition(() => new() { LaneDelivery = laneOn }, () => true, gate, typed,
            new((_, _) => Task.FromResult(laneBox), time), profileFolder, _ => { }, time,
            () => journal = new DeliveryJournal(new byte[32], l => { if (failing) { throw new IOException("disk"); } written.Add(l); }, _ => { }, replay, time: time), () => new DeliveryJournal(new byte[32], _ => { }, _ => { }), recovery: recovery) { TargetRefusal = _ => refusal, OpenMailbox = !mailbox ? (_, _) => null : LiteComposition.Mailbox(source, console, profileFolder, () => new() { Mailbox = mode, TtlMinutes = ttl }, recovery, () => "account", gate, adverts, r => opened = r, time, Log,
                (_, _, _) => true, () => readOnly ? "read-only" : null, id => fleetProof?.Invoke(id) ?? fleet) };
        Assert.Equal(LaneStatus.Ready, lane.Resolve().Status); if (reader) { adverts.Read(First); }
        return (lane, new DeliveryDispatchPump(lane, source, logs.Add, startHeld: held));
    }

    async Task<Guid> Send(LaneComposition lane, DeliveryDispatchPump pump, string words, SessionProcess? process = null, string? priority = null)
    {
        var (request, sender) = (Guid.NewGuid(), new DeliverySender("peer"));
        var item = new DeliveryQueueItem(request, S, S, sender, words, "account", process ?? source.Process!, time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued,         lane.Offer(request, S, sender, words, () => true, durable: item,
                    priority: priority is null ? null : new(priority)).State); await pump.WhenIdleAsync();
        return request;
    }

    [Fact]
    public async Task A_proven_reader_on_a_named_profile_stays_typed_instead_of_ringing_the_default_host()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: true, profile: "named"); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words");
        Assert.Equal([S], typed.Sent); Assert.Empty(console.Sent); Assert.Empty(journal!.Mailbox(S));
        var profileFolder = Path.Combine(root, "named");
        var store = new MailboxStore(profileFolder, journal, new DeliveryQueueStore(profileFolder), logs.Add, time);
        Assert.Equal(MailboxAdmission.Queued, store.Accept(new(Guid.NewGuid(), S, S, new("peer"), "previously accepted", "account", source.Process!, time.GetUtcNow()), "agent", "normal"));
        var page = opened!.Read(S, new([new PeerProcess(42, Started, "node.exe")], true));
        Assert.Null(page.Refused); Assert.Contains("previously accepted", page.Text);
    }

    [Fact]
    public async Task The_production_mailbox_composer_reads_the_delivery_Ending_override_after_paste()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        console.AfterPaste = () => source.DeliveryStatus = SessionStatus.Ending;
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words");
        Assert.Equal(SessionStatus.Idle, source.Get(S)!.Status);
        Assert.Single(console.Sent); Assert.DoesNotContain(console.Sent, s => s.Enter); Assert.True(Assert.Single(journal!.Rings(S)).Pending);
    }

    [Theory]
    [InlineData("proven", MessageDeliverySettings.All, ""), InlineData("unproven", MessageDeliverySettings.All, ""), InlineData("proven", MessageDeliverySettings.Off, "")]
    [InlineData("proven", MessageDeliverySettings.All, "read-only"), InlineData("proven", MessageDeliverySettings.All, "settled"), InlineData("proven", MessageDeliverySettings.All, "lane-clear")]
    [InlineData("proven", MessageDeliverySettings.All, "unsettled"), InlineData("proven", MessageDeliverySettings.All, "settled-working"), InlineData("proven", MessageDeliverySettings.All, "unreadable")]
    [InlineData("proven", MessageDeliverySettings.All, "skimmed"), InlineData("proven", MessageDeliverySettings.All, "clear-broken"), InlineData("proven", MessageDeliverySettings.All, "narrow")]
    [InlineData("proven", MessageDeliverySettings.All, "notice-working"), InlineData("proven", MessageDeliverySettings.All, "notice-only")]
    public async Task The_lane_opens_the_host_mailbox_and_a_proven_reader_gets_mail_and_one_doorbell(string reader, string setting, string then)
    {
        if (!OperatingSystem.IsWindows()) { return; } // the queue store keeps items under DPAPI
        if (then == "narrow") { console.Rows = Box(cells: 80); console.Next = (77, null); } // #10113: too narrow for the compact pointer too
        if (then == "notice-only") { source.Activity = new() { Turn = "before", UserMessage = Doorbell.Format(new(0, 1, 1, 1, S)) }; }
        mode = setting; var (lane, pump) = Open(reader == "proven", then == "read-only"); using var owned = lane; await using var pumping = pump;
        Task Send(string words) => this.Send(lane, pump, words); await Send("private words");
        if (reader != "proven") { Assert.Empty(typed.Sent); Assert.Equal(Doorbell.Probe(S), console.Sent[0].Text); return; } // mailbox-default PR2: probed first
        if (setting == MessageDeliverySettings.Off || then == "read-only") { Assert.Equal([S], typed.Sent); Assert.Empty(console.Sent); return; }
        if (then == "narrow") { Assert.Empty(console.Sent); Assert.DoesNotContain(journal!.Rings(S), r => r.Pending);
            Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
            Assert.Contains("private words", opened!.Read(S, new([new PeerProcess(42, Started, "node.exe")], true)).Text);
            mode = MessageDeliverySettings.Off; await Send("typed words"); Assert.Equal([S], typed.Sent); return; }
        Assert.Empty(typed.Sent); var ring = Doorbell.Format(new(0, 1, 1, 1, S))!;
        Assert.Equal<(string, bool)>([(ring, false), ("", true)], console.Sent.Select(s => (s.Text, s.Enter)));
        var page = opened!.Read(S, new([new PeerProcess(42, Started, "node.exe")], true), null);
        Assert.Null(page.Refused); Assert.Contains("private words", page.Text);
        if (then == "") { return; }
        mode = MessageDeliverySettings.Off;
        var working = then is "settled-working" or "notice-working" or "notice-only";
        source.Activity = new() { UserMessage = then is "settled" or "settled-working" or "unreadable" or "skimmed" or "notice-working" or "notice-only" ? ring : "a person's words", TurnCount = working ? null : 1,
            Turn = then == "notice-only" ? "before" : "after", Notice = then.StartsWith("notice", StringComparison.Ordinal) ? new() { Id = "notice", At = Started } : null };
        (source.Status, source.Transcript, source.Whole) = (working ? SessionStatus.Working : SessionStatus.Idle, then is not "unreadable", then is not "skimmed");
        await Send("typed words");
        if (then is "lane-clear") { Assert.Empty(typed.Sent); time.Advance(TimeSpan.FromSeconds(121)); await pump.WhenIdleAsync(); }
        if (then is "clear-broken") // #6191: an unknown incarnation breaks the clear window, which starts again
        { time.Advance(TimeSpan.FromSeconds(100)); source.Process = new(42, null); await this.Send(lane, pump, "words", new(42, Started)); source.Process = new(42, Started); time.Advance(TimeSpan.FromSeconds(21)); await Send("more words"); }
        Assert.Equal(then is "unsettled" or "unreadable" or "clear-broken" or "notice-only" ? [] : [S], typed.Sent);
    }

    [Theory, InlineData(80), InlineData(100), InlineData(180)]
    public async Task Repeated_doorbell_passes_journal_nothing_unless_the_pointer_fits_one_console_row(int columns)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        console.Rows = Box(cells: columns); console.Next = (columns - 3, null);
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words");
        for (var pass = 0; pass < 3; pass++) { time.Advance(TimeSpan.FromSeconds(2)); source.Change(); await pump.WhenIdleAsync(); }
        Assert.Equal("mailboxed", Assert.Single(journal!.Mailbox(S)).State);
        if (columns >= 100) // #10113: 100 columns are too few for the full pointer, so the compact one rings
        {
            Assert.True(Assert.Single(journal.Rings(S)).Pending); Assert.Equal(2, console.Sent.Count);
            Assert.Equal(columns == 100 ? Doorbell.Compact(new(0, 1, 1, 1, S)) : Doorbell.Format(new(0, 1, 1, 1, S)), console.Sent[0].Text); return;
        }
        Assert.Empty(journal.Rings(S)); Assert.Empty(console.Sent);
        Assert.Contains("private words", opened!.Read(S, new([new PeerProcess(42, Started, "node.exe")], true)).Text);
        mode = MessageDeliverySettings.Off; await Send(lane, pump, "typed words"); Assert.Equal([S], typed.Sent);
    }

    // #6191: a recovery Enter needs the transcript, read again, to show another message last, and is given up after a later prompt.
    [Theory, InlineData("other"), InlineData("shown"), InlineData("none"), InlineData("later")]
    public async Task A_recovery_Enter_is_held_while_the_transcript_already_shows_the_ring(string said)
    {
        if (!OperatingSystem.IsWindows()) { return; } console.Next = (999, InjectionStatus.NothingTyped);
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words"); var entered = console.Sent.Count(s => s.Enter);
        (console.Next, mode, source.Activity) = ((999, null), MessageDeliverySettings.Off, new() { UserMessage = said switch { "shown" => Doorbell.Format(new(0, 1, 1, 1, S)), "other" or "later" => "a person's words", _ => null }, TurnCount = said == "later" ? 1 : null });
        await Send(lane, pump, "typed words"); Assert.Equal(said is "other" ? entered + 1 : entered, console.Sent.Count(s => s.Enter));
    }

    // #6191: the doorbell keys only the session's live incarnation, not one its records still owe.
    [Fact]
    public async Task A_doorbell_types_nothing_into_a_replacement_the_records_still_owe()
    {
        if (!OperatingSystem.IsWindows()) { return; } var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        source.Process = new(42, Started.AddSeconds(1)); // not yet observed, so the first stays proven
        await Send(lane, pump, "private words", new(42, Started)); Assert.Empty(console.Sent);
    }

    [Fact]
    public async Task The_host_mailbox_sweeps_at_the_configured_TTL_and_obeys_the_lane_switch()
    {
        if (!OperatingSystem.IsWindows()) { return; } (ttl, console.AfterPaste) = (2, () => laneOn = false);
        var (lane, pump) = Open(reader: true); await using var pumping = pump;
        string State() => string.Join(",", journal!.Mailbox(S).Select(e => e.State + e.Reason));
        await Send(lane, pump, "private words", priority: "fyi"); Assert.DoesNotContain(console.Sent, s => s.Enter);
        time.Advance(TimeSpan.FromMinutes(1)); Assert.Equal("mailboxed", State());
        time.Advance(TimeSpan.FromMinutes(1)); Assert.Equal("droppedttl", State());
        (laneOn, console.AfterPaste) = (true, null); await Send(lane, pump, "more words");
        var swept = logs.Count; Assert.EndsWith("mailboxed", State());
        lane.Dispose(); time.Advance(TimeSpan.FromMinutes(5)); Assert.EndsWith("mailboxed", State()); Assert.Equal(swept, logs.Count);
    }

    // #6191: a journaled pending ring keeps typing fenced though the mailbox that would settle it did not open.
    // Audit item 6: that fence stops dispatch before any readiness verdict, so overdue status must name the ring from its record time.
    [Fact]
    public async Task A_pending_ring_fences_typed_delivery_when_the_mailbox_does_not_open()
    {
        if (!OperatingSystem.IsWindows()) { return; } var (lane, pump) = Open(reader: true, mailbox: false); using var owned = lane; await using var pumping = pump;
        var rang = time.GetUtcNow();
        journal!.Ring(S, new(Guid.NewGuid().ToString("D"), 0, 1, 1, 1, 0, 42, Started.UtcTicks, rang));
        var request = await Send(lane, pump, "private words"); Assert.Empty(typed.Sent);
        time.Advance(TimeSpan.FromSeconds(31));
        var status = lane.Status(request, S, new("peer"))!;
        Assert.Equal((DeliveryOfferState.Queued, true, new DeliveryDeferral("lane-parked", rang)), (status.State, status.Overdue, status.Deferral));
        Assert.Equal(rang, lane.ReadDeferral(S)!.Since);
        Assert.Equal("mailbox-unavailable", lane.ReadDeferral(S)!.Blocker);
    }

    // #6191: a failed inbox commit or sweep append latches the host's delivery gate before it returns.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_failed_inbox_commit_or_sweep_append_latches_the_delivery_gate(bool commit)
    {
        if (!OperatingSystem.IsWindows()) { return; } ttl = 2;
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words", priority: "fyi");
        ProcessAncestry caller = new([new PeerProcess(42, Started, "node.exe")], true); var page = commit ? opened!.Read(S, caller).Page : null;
        failing = true;
        if (commit) { Assert.Throws<IOException>(() => opened!.Commit(S, caller, page!)); } else { time.Advance(TimeSpan.FromMinutes(2)); }
        Assert.True(journal!.Uncertain); Assert.Null(gate.TryExclude(TimeSpan.FromSeconds(1), out var blocker)); Assert.Equal(DeliveryGate.Blocker.JournalUncertain, blocker);
    }

    sealed class Guard : ITargetGuard { public string? Refusal; public string? Refuse(int processId) => Refusal; }
    sealed class Running : AgentBridge.Host.Core.Processes.IProcessInspector { public List<AgentBridge.Host.Core.Processes.AgentProcess> Listed = [new(42, Started, null)]; public AgentKind Agent = AgentKind.Copilot; public IReadOnlyList<AgentBridge.Host.Core.Processes.AgentProcess> GetAgentProcesses(AgentKind agent) => agent == Agent ? Listed : []; }

    // Chief S54: a Claude Code incarnation's doorbell keys take its reply fence (launch, guard, the running process); a Codex one is never keyed.
    [Theory, InlineData("ok", true), InlineData("guard", false), InlineData("held", false), InlineData("replaced", false), InlineData("codex", false)]
    public void A_Claude_incarnation_is_keyed_under_its_reply_fence(string why, bool keyed)
    {
        var running = new Running { Agent = why == "codex" ? AgentKind.Codex : AgentKind.Claude };
        var fence = LiteComposition.KeyFence(null, new Guard { Refusal = why == "guard" ? "refused" : null }, running, _ => why == "held" ? "launch-held" : null);
        Assert.Equal(keyed, fence(S, new(42, why == "replaced" ? Started.AddSeconds(1) : Started), false));
    }

    // #6191: each key holds the reply path's final effect fence (guard, running incarnation, readable transcript, no later prompt, paste's mark).
    [Theory]
    [InlineData("ok", "Submitted"), InlineData("guard", "NotTyped"), InlineData("no-guard", "NotTyped"), InlineData("no-transcript", "NotTyped")]
    [InlineData("gone-after-paste", "Interrupted"), InlineData("guard-after-paste", "Interrupted"), InlineData("recovery", "Interrupted")]
    [InlineData("no-inspector", "NotTyped"), InlineData("replaced", "NotTyped"), InlineData("replaced-after-paste", "Interrupted")]
    [InlineData("prompted-after-paste", "Interrupted"), InlineData("prompted", "Interrupted"), InlineData("recovered", "Interrupted")]
    [InlineData("swapped-after-paste", "Interrupted"), InlineData("partial-after-paste", "Interrupted"), InlineData("spent", "Interrupted"), InlineData("swapped-between", "Submitted")]
    public void Each_doorbell_key_holds_the_target_guard_and_a_fresh_readable_transcript(string why, string keys)
    {
        var transcript = Path.Combine(folder, "session-state", S, "events.jsonl"); Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        const string Before = "{\"type\":\"user.message\",\"data\":{\"content\":\"before\"}}\n";
        if (why != "no-transcript") { File.WriteAllText(transcript, Before); }
        void Prompt() => File.AppendAllText(transcript, "{\"type\":\"user.message\",\"data\":{\"content\":\"mine\"}}\n");
        void Partial() => File.AppendAllText(transcript, "{\"type\":\"user.message\",\"data\":{\"content\":\"mi"); // parses as nothing; a swap reads the same: only the mark tells
        void Swap() { File.WriteAllText(transcript + ".new", Before); File.Move(transcript + ".new", transcript, overwrite: true); }
        var guard = new Guard { Refusal = why == "guard" ? "elevated" : null }; var running = new Running();
        if (why == "replaced") { running.Listed = [new(42, Started.AddSeconds(1), null)]; }
        console.AfterPaste = () => { if (why == "gone-after-paste") { File.Delete(transcript); } if (why == "guard-after-paste") { guard.Refusal = "elevated"; } if (why == "replaced-after-paste") { running.Listed = []; }
            if (why == "prompted-after-paste") { Prompt(); } if (why == "swapped-after-paste") { Swap(); } if (why == "partial-after-paste") { Partial(); } };
        var composer = new CopilotDoorbellComposer(source.Get, source.ProcessOf, console, null, LiteComposition.KeyFence(folder, why == "no-guard" ? null : guard, why == "no-inspector" ? null : running));
        Assert.Equal(keys, "" + composer.Type(S, Ring, () => true, () => why is not ("recovery" or "prompted" or "recovered" or "spent")));
        if (why == "spent") { // a refused recovery spends the paste: the transcript put back does not earn its Enter
             Partial(); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); File.WriteAllText(transcript, Before); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); }
        if (why == "guard-after-paste") { guard.Refusal = null; Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); } if (why == "swapped-between") { File.WriteAllText(transcript + ".new", "{\"type\":\"tool.execution_start\",\"data\":{\"toolName\":\"ask_user\",\"toolCallId\":\"q\"}}\n" + Before); File.Move(transcript + ".new", transcript, overwrite: true);
            Assert.Equal("NotTyped", "" + composer.Type(S, Ring, () => true, () => true)); } // the reader read on from its place in another file
        if (why == "recovery") { File.Delete(transcript); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); } if (why == "recovered") { Assert.True(composer.SubmitOwnPrefix(S, Ring, () => true)); }
        if (why == "prompted") { Prompt(); Assert.False(composer.SubmitOwnPrefix(S, Ring, () => true)); } // a hand-sent recalled pointer looks the same
        Assert.Equal(why is "ok" or "recovered" or "swapped-between", console.Sent.Any(s => s.Enter));
    }
}
