using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Host.Delivery.Windows;
using AgentBridge.Protocol;
using Xunit;

// session.reply for Claude Code and Codex, end to end below the channel (which is the same for
// every agent: ReplyFlowTests): fixture sessions read by the real SessionSource, replied to by
// the real ReplyService into a fake console that shows a screen, honours KeySend.Expect as the
// injector does, and plays the agent by writing what it records. The screens are the rows
// Claude Code 2.1.312 and Codex 0.165 showed live.
public sealed partial class AgentReplyFlowTests : IAsyncLifetime
{
    const string ClaudeId = "c1a0de00-0000-4000-8000-000000000011";
    const string CodexId = "c0de0000-0000-4000-8000-000000000012";
    const string Peer = "phone";
    static readonly string Rule = new('─', 60);

    readonly Fixture f = new();
    readonly Probe probe = new();
    readonly Screen console = new();
    readonly System.Collections.Concurrent.ConcurrentQueue<string> logged = new();
    // The reply's time: it moves on only while the reply waits between its looks, so its looks and
    // its timeouts do not race the wall clock (#486).
    readonly PollClock clock = new();
    SessionSource source = null!;
    AttachmentStore store = null!;
    string claude = "";
    string rollout = "";
    int second = 10;

    public async Task InitializeAsync()
    {
        claude = f.ClaudeTranscript(ClaudeId);
        f.ClaudeRegistration(ClaudeId, 300, claude);
        Fixture.Append(claude, Claude.User("plan it", 1));
        f.Processes.Run(AgentKind.Claude, 300);

        rollout = f.CodexTranscript(CodexId);
        f.CodexRegistration(CodexId, 400, rollout, status: "idle");
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1), Codex.Event(new { type = "task_complete" }, 2));
        f.Processes.Run(AgentKind.Codex, 400);

        source = new SessionSource(f.Options(), f.Processes, TimeProvider.System);
        await source.RefreshAsync();
        store = new AttachmentStore(new AttachmentOptions { StagingRoot = Path.Combine(f.Root, "profile", "attachments") }, sweep: false);
    }

    public async Task DisposeAsync()
    {
        store.Dispose();
        await source.DisposeAsync();
        await clock.DisposeAsync();
        f.Dispose();
    }

    ReplyService Replier(DeliveryGate? gate = null, ISessionSource? over = null) => new(over ?? source, f.Processes, probe, new NoGuard(), console, new ReplyOptions
    {
        CopilotHome = f.CopilotHome,
        PlatformSupported = true,
        ConfirmTimeout = TimeSpan.FromSeconds(2),
        PollInterval = TimeSpan.FromMilliseconds(25),
        SubmitAfter = TimeSpan.FromMilliseconds(200),
        SubmitPatience = submitPatience,
        ImageWait = TimeSpan.FromMilliseconds(500),
        Time = clock,
    }, logged.Enqueue, gate, store);

    ReplyService? replier;
    // Left at the product's 15 s for the tests that press Enter again, which end on what the box
    // shows, not on the time. A test whose box stays empty and is never recorded waits it out in
    // full, as it did for 34 s and 17 s (#390), so one that is not about pressing Enter again sets
    // none to be pressed.
    TimeSpan submitPatience = new ReplyOptions { CopilotHome = "" }.SubmitPatience;

    Task<ReplyResult> ReplyAsync(string id, string text, params string[] files) => (replier ??= Replier()).ReplyAsync(new ReplyRequest
    {
        Id = id,
        Request = Guid.NewGuid().ToString(),
        Text = text,
        Attachments = files.Length == 0 ? null : [.. files.Select(a => new AttachmentRef { Id = a })],
    }, Peer);

    [Theory]
    [InlineData(ClaudeId)]
    [InlineData(CodexId)]
    public async Task Unverified_native_queue_requests_type_no_keys(string id)
    {
        console.Rows = id == ClaudeId ? ClaudeIdle() : CodexIdle();
        var result = await Replier().ReplyAsync(new ReplyRequest
        { Id = id, Request = Guid.NewGuid().ToString(), Text = "next turn", QueueSubmit = true }, Peer);
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Equal(ReplyKeyDisposition.NoKeysSent, result.KeyDisposition);
        Assert.Empty(console.Plans);
    }

    // ---- screens, as the agents drew them ----

    static List<string> ClaudeIdle(string typed = "") =>
        ["> plan it", "", "● Planned.", "", Rule, typed.Length == 0 ? ">" : "> " + typed, Rule, "  ⏵⏵ auto mode on (shift+tab to cycle)"];

    // An idle box just cleared, drawn with its prompt's space so the console's cursor shows on its first cell.
    static List<string> ClaudeCleared() => [.. ClaudeIdle().Select(r => r == ">" ? "> " : r)];

    static List<string> ClaudePermission() =>
        ["> Create perm.txt", "", "● Write(perm.txt)", "", Rule, " Create file", " perm.txt", " Do you want to create perm.txt?", " > 1. Yes", "   2. Yes, and switch to accept edits (shift+tab)", "   3. No", "", " Esc to cancel · Tab to amend"];

    static List<string> ClaudeQuestion() =>
        ["> Ask me", Rule, " ☐ Color", "", "Do you prefer red or blue?", "", "> 1. Red", "     You prefer red.", "  2. Blue", "  3. Type something.", Rule, "  4. Chat about this", "", "Enter to select · ↑/↓ to navigate · Esc to cancel"];

    static List<string> CodexIdle(string? typed = null) =>
        ["› fix it", "", "• Fixed.", "", typed is null ? "› Ask Codex to do anything" : "› " + typed, "", "  GPT-6.1-Sol default · ~\\repo · Fix it", typed is null ? "  ? for shortcuts                                1 warning · f2 to view" : "                                                1 warning · f2 to view"];

    static List<string> CodexApproval() =>
        ["› push it", "", "  Would you like to run the following command?", "", "  $ git push", "", "› 1. Yes, proceed (y)", "  2. Yes, and don't ask again for commands that start with `git push` (p)", "  3. No, and tell Codex what to do differently (esc)", "", "  Press enter to confirm or esc to cancel"];

    // ---- what the agents record ----

    string ClaudeQueued(string text) => new JsonObject { ["type"] = "queue-operation", ["operation"] = "enqueue", ["timestamp"] = Copilot.At(second++), ["sessionId"] = ClaudeId, ["content"] = text }.ToJsonString();

    string ClaudePrompt(string text, string source = "typed")
    {
        var e = JsonNode.Parse(Claude.User(text, second++))!.AsObject();
        e["promptSource"] = source;
        return e.ToJsonString();
    }

    string ClaudeRead(string path) => new JsonObject
    {
        ["type"] = "attachment",
        ["isSidechain"] = false,
        ["attachment"] = new JsonObject { ["type"] = "file", ["filename"] = path, ["content"] = new JsonObject { ["type"] = "image" } },
        ["timestamp"] = Copilot.At(second++),
    }.ToJsonString();

    string CodexPrompt(string text, params string[] images) => Codex.Event(new
    {
        type = "item_completed",
        item = new
        {
            type = "UserMessage",
            content = images.Select(p => (object)new { type = "local_image", path = p }).Append(new { type = "text", text, text_elements = Array.Empty<object>() }).ToArray(),
        },
    }, second++);

    static string Typed(KeyPlan plan) => string.Concat(plan.Sends.Select(s => s.Text));

    // #8962 review: a withdrawal's keys, Ctrl+U up to the proved cursor, then Ctrl+E to show nothing is left past it; Codex's
    // one real Ctrl+U (#8504, SubmitKey.Clear).
    static bool Withdrawing(KeyPlan plan) => Typed(plan) is "\u0015" or "\u0005" || plan.Sends is [{ Text: "", Submit: SubmitKey.Clear }];
    void AssertWithdrew() => Assert.Equal(["\u0015", "\u0005"], console.Plans.TakeLast(2).Select(p => Typed(p.Plan)));
    static bool Clears(KeyPlan plan) => Typed(plan).Contains('\u0015') || plan.Sends.Any(s => s.Submit == SubmitKey.Clear);

    // What the agent does only after the reply has looked at it once more, as it was typed into.
    // Real delays and Task.Run raced the reply's 25 ms looks; a timer on the reply's own clock could
    // still fire before the reply's first look, and the test pass without what it is about (#486).
    void Later(Action then) => clock.OnNextWait(then);

    // ---- Claude Code ----

    [Fact]
    public async Task A_Claude_reply_is_typed_into_its_empty_input_box_as_one_line_then_Enter_and_delivered_once_recorded_as_typed()
    {
        console.Rows = ClaudeIdle();
        console.OnInject = plan => Fixture.Append(claude, ClaudePrompt(Typed(plan)));

        var result = await ReplyAsync(ClaudeId, "Looks good.\nShip it 🚀");

        Assert.Equal(new ReplyResult(AnswerOutcome.Delivered), result);
        var (pid, plan) = Assert.Single(console.Plans);
        Assert.Equal(300, pid);
        var send = Assert.Single(plan.Sends);
        Assert.Equal(("Looks good. Ship it 🚀", true), (send.Text, send.Enter));
        // Typed only while the box still reads as it did: the rule, the empty row, the rule.
        Assert.Equal([(4, Rule), (5, ">"), (6, Rule)], send.Expect!.Select(r => (r.Row, r.Text)));
    }

    [Fact]
    public async Task A_Claude_reply_calls_KeysGoing_once_just_before_its_first_keys_and_not_for_a_refusal_before_them()
    {
        console.Rows = ClaudeIdle();
        var calls = new List<int>();
        console.OnInject = plan => Fixture.Append(claude, ClaudePrompt(Typed(plan)));
        var typed = new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", KeysGoing = () => calls.Add(console.Plans.Count) };

        Assert.Equal(AnswerOutcome.Delivered, (await (replier ??= Replier()).ReplyAsync(typed, Peer)).Outcome);
        Assert.Equal([0], calls); // before any key went, and only once

        var refused = new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", RequireIdle = true, StillCurrent = () => true, KeysGoing = () => calls.Add(-1) };
        Assert.Equal(AnswerOutcome.Refused, (await replier.ReplyAsync(refused, Peer)).Outcome);
        Assert.Equal([0], calls);
    }

    [Fact]
    public async Task A_Claude_reply_that_requires_an_idle_session_is_refused_as_busy_while_it_works()
    {
        console.Rows = ClaudeIdle(); // the fixture's transcript ends on the person's prompt: the turn is still running
        var request = new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", RequireIdle = true, StillCurrent = () => true };

        var result = await (replier ??= Replier()).ReplyAsync(request, Peer);

        Assert.Equal((AnswerOutcome.Refused, ReplyRefusal.Busy), (result.Outcome, result.Refusal));
        Assert.Empty(console.Plans);
    }

    // Slice C of claudeBusyQueue (docs/message-delivery.md, #3828): the box must be positively empty or show exactly the known hint.
    [Theory]
    [InlineData("> half a thought")]
    [InlineData("> Try \"fix lint errors\"")]
    [InlineData("> /clear")]
    [InlineData("> !ls")]
    [InlineData("> Press up to edit")]
    [InlineData("> Press up to edit queued messages now")]
    [InlineData("> press up to edit queued messages")]
    public async Task A_Claude_reply_that_requires_an_empty_box_is_refused_for_a_draft_or_an_unknown_suggestion_with_no_keys(string row)
    {
        console.Rows = [.. ClaudeIdle().Take(5), row, .. ClaudeIdle().Skip(6)];
        var request = new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", RequireEmptyBox = true, StillCurrent = () => true };

        var result = await (replier ??= Replier()).ReplyAsync(request, Peer);

        Assert.Equal((AnswerOutcome.Refused, ReplyRefusal.Occupied), (result.Outcome, result.Refusal));
        Assert.Empty(console.Plans);
    }
    [Theory]
    [InlineData("> ")]
    [InlineData("> Press up to edit queued messages")]
    public async Task A_Claude_reply_that_requires_an_empty_box_is_typed_into_an_empty_box_or_the_exact_queued_hint(string row)
    {
        console.Rows = [.. ClaudeIdle().Take(5), row, .. ClaudeIdle().Skip(6)];
        console.OnInject = plan => Fixture.Append(claude, ClaudeQueued(Typed(plan)));
        var request = new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", RequireEmptyBox = true, StillCurrent = () => true };

        Assert.Equal(AnswerOutcome.Delivered, (await (replier ??= Replier()).ReplyAsync(request, Peer)).Outcome);
        Assert.Single(console.Plans);
    }

    // #4791: a top rule that carries a label. Such a box is typed into only while it is positively empty, flag or no flag.
    const string LabeledRule = "─────── fix the login bug ─";

    [Fact]
    public async Task A_Claude_reply_is_typed_into_an_empty_box_under_a_labeled_rule_held_to_that_rule()
    {
        console.Rows = [.. ClaudeIdle().Take(4), LabeledRule, .. ClaudeIdle().Skip(5)];
        console.OnInject = plan => Fixture.Append(claude, ClaudePrompt(Typed(plan)));

        Assert.Equal(AnswerOutcome.Delivered, (await ReplyAsync(ClaudeId, "Ship it")).Outcome);
        Assert.Equal([(4, LabeledRule), (5, ">"), (6, Rule)], Assert.Single(console.Plans).Plan.Sends[0].Expect!.Select(r => (r.Row, r.Text)));
    }

    [Theory]
    [InlineData("> half a thought")]
    [InlineData("> Try \"fix lint errors\"")]
    public async Task A_Claude_reply_never_types_into_a_box_with_words_under_a_labeled_rule(string row)
    {
        console.Rows = [.. ClaudeIdle().Take(4), LabeledRule, row, .. ClaudeIdle().Skip(6)];

        var result = await ReplyAsync(ClaudeId, "Ship it");

        Assert.Equal((AnswerOutcome.Refused, ReplyRefusal.Occupied), (result.Outcome, result.Refusal));
        Assert.Empty(console.Plans);
    }

    // D2b (#3828, #3856): a Claude reply confirmed by its queue entry is accepted into Claude's queue, not yet taken; one recorded as a prompt is not marked queued.
    [Fact]
    public async Task A_Claude_reply_confirmed_by_its_queue_entry_reports_the_queued_stage()
    {
        console.Rows = ClaudeIdle();
        console.OnInject = plan => Fixture.Append(claude, ClaudeQueued(Typed(plan)));

        var result = await ReplyAsync(ClaudeId, "Also add tests.");

        Assert.Equal((AnswerOutcome.Delivered, (ReplyStage?)ReplyStage.Queued), (result.Outcome, result.Stage));
    }
    [Fact]
    public async Task A_Claude_reply_recorded_as_a_prompt_reports_no_queued_stage()
    {
        console.Rows = ClaudeIdle();
        console.OnInject = plan => Fixture.Append(claude, ClaudePrompt(Typed(plan)));

        var result = await ReplyAsync(ClaudeId, "Ship it");

        Assert.Equal((AnswerOutcome.Delivered, (ReplyStage?)null), (result.Outcome, result.Stage));
    }

    // NoKeysSent (#3856): set only where no key could have gone; a typed reply, or an injector failing after keys, stays MayHaveBeenSent.
    [Fact]
    public async Task A_Claude_reply_stopped_before_any_key_is_NoKeysSent_whatever_stopped_it()
    {
        console.Rows = ClaudeIdle();
        var busy = await (replier ??= Replier()).ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", RequireIdle = true, StillCurrent = () => true }, Peer);
        Assert.Equal((AnswerOutcome.Refused, ReplyKeyDisposition.NoKeysSent), (busy.Outcome, busy.KeyDisposition));
        var gone = await ReplyAsync("no-such-session", "Ship it");
        Assert.Equal((AnswerOutcome.Stale, ReplyKeyDisposition.NoKeysSent), (gone.Outcome, gone.KeyDisposition));
        var current = true; console.BeforeInject = () => current = false;
        var stale = await replier.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", StillCurrent = () => current }, Peer);
        Assert.Equal((AnswerOutcome.Stale, ReplyKeyDisposition.NoKeysSent), (stale.Outcome, stale.KeyDisposition));
        Assert.Empty(console.Plans);
    }
    [Fact]
    public async Task A_Claude_reply_that_was_typed_or_whose_injector_failed_after_keys_is_MayHaveBeenSent()
    {
        console.Rows = ClaudeIdle();
        console.OnInject = plan => Fixture.Append(claude, ClaudePrompt(Typed(plan)));
        var typed = await ReplyAsync(ClaudeId, "Ship it");
        Assert.Equal((AnswerOutcome.Delivered, ReplyKeyDisposition.MayHaveBeenSent), (typed.Outcome, typed.KeyDisposition));
        console.OnInject = _ => throw new IOException("the worker died after typing");
        var failed = await ReplyAsync(ClaudeId, "Ship it again");
        Assert.Equal((AnswerOutcome.Unconfirmed, ReplyKeyDisposition.MayHaveBeenSent), (failed.Outcome, failed.KeyDisposition));
    }
    // Foreign callers cannot use another request's outcome to claim no earlier keys went (#804).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_foreign_request_stays_conservative_whether_the_original_sent_keys_or_not(bool delivered)
    {
        console.Rows = ClaudeIdle();
        console.OnInject = plan => Fixture.Append(claude, ClaudePrompt(Typed(plan)));
        var request = new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", RequireIdle = !delivered, StillCurrent = () => true };
        var first = await (replier ??= Replier()).ReplyAsync(request, Peer);
        Assert.Equal(delivered ? AnswerOutcome.Delivered : AnswerOutcome.Refused, first.Outcome);
        Assert.Equal(delivered ? ReplyKeyDisposition.MayHaveBeenSent : ReplyKeyDisposition.NoKeysSent, first.KeyDisposition);
        var foreign = await replier.ReplyAsync(request with { Id = "another-session" }, Peer);
        Assert.Equal((AnswerOutcome.Refused, ReplyKeyDisposition.MayHaveBeenSent), (foreign.Outcome, foreign.KeyDisposition));
        Assert.Null(foreign.Input);
        Assert.Null(foreign.Cleared);
        Assert.DoesNotContain("use a new request", foreign.Reason);
        var replay = await replier.ReplyAsync(request, Peer);
        Assert.Equal(first, replay);
        Assert.Equal(first.KeyDisposition, replay.KeyDisposition);
        Assert.Equal(delivered ? 1 : 0, console.Plans.Count);
    }
    [Fact]
    public async Task A_reply_refused_during_a_stop_is_NoKeysSent()
    {
        console.Rows = ClaudeIdle();
        var gate = new DeliveryGate(); replier = Replier(gate);
        using var stop = await gate.PrepareStopAsync(TimeSpan.FromSeconds(5));
        var blocked = await ReplyAsync(ClaudeId, "Ship it");
        Assert.Equal((AnswerOutcome.Busy, ReplyKeyDisposition.NoKeysSent), (blocked.Outcome, blocked.KeyDisposition));
        Assert.Empty(console.Plans);
    }
    [Fact]
    public async Task An_exception_before_any_key_is_NoKeysSent_and_the_keys_going_callback_having_run_is_not()
    {
        console.Rows = ClaudeIdle();
        var failed = await (replier ??= Replier()).ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", StillCurrent = () => throw new InvalidOperationException("fence down") }, Peer);
        Assert.Equal((AnswerOutcome.Refused, ReplyKeyDisposition.NoKeysSent), (failed.Outcome, failed.KeyDisposition));
        Assert.Empty(console.Plans);
        var going = 0;
        var late = await replier.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", StillCurrent = () => true, KeysGoing = () => { going++; throw new InvalidOperationException("arm failed"); } }, Peer);
        Assert.Equal(1, going);
        Assert.Equal(ReplyKeyDisposition.MayHaveBeenSent, late.KeyDisposition);
    }    [Fact]
    public async Task A_Claude_reply_whose_fence_fails_is_stale_and_a_strict_handoff_waits_for_idle()
    {
        console.Rows = ClaudeIdle();
        var current = true;
        console.BeforeInject = () => current = false;
        var stale = new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", StillCurrent = () => current };
        Assert.Equal(AnswerOutcome.Stale, (await (replier ??= Replier()).ReplyAsync(stale, Peer)).Outcome);
        Assert.Empty(console.Plans);

        var handoff = new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", RequireIdle = true, StillCurrent = () => true, HandoffText = () => throw new InvalidOperationException("must not reserve while busy") };
        Assert.Equal(AnswerOutcome.Refused, (await replier.ReplyAsync(handoff, Peer)).Outcome);
        Assert.Empty(console.Plans);
    }

    [Fact]
    public async Task A_Claude_replys_injector_fence_stops_the_keys_once_the_send_or_the_session_changes()
    {
        console.Rows = ClaudeIdle();
        console.OnInject = plan => Fixture.Append(claude, ClaudePrompt(Typed(plan)));
        var current = true;
        var request = new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", StillCurrent = () => current };

        Assert.Equal(AnswerOutcome.Delivered, (await (replier ??= Replier()).ReplyAsync(request, Peer)).Outcome);

        var fence = Assert.Single(console.Plans).Plan.Proceed!;
        Assert.Null(fence());
        current = false;
        Assert.NotNull(fence());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_fenced_Claude_reply_is_typed_only_while_the_fence_holds_at_both_looks(bool current)
    {
        console.Rows = ClaudeIdle();
        console.OnInject = plan => Fixture.Append(claude, ClaudePrompt(Typed(plan)));
        var request = new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "Ship it", StillCurrent = () => current };

        var result = await (replier ??= Replier()).ReplyAsync(request, Peer);

        Assert.Equal(current ? AnswerOutcome.Delivered : AnswerOutcome.Stale, result.Outcome);
        Assert.Equal(current ? 1 : 0, console.Plans.Count);
        Assert.All(console.Plans, p => Assert.NotNull(p.Plan.Proceed));
    }

    [Theory]
    [InlineData("\u276F")]
    [InlineData(">")]
    public async Task A_Claude_reply_into_its_box_drawn_with_a_no_break_space_after_the_pointer_is_held_to_the_box_as_drawn(string pointer)
    {
        // Claude Code draws its prompt as the pointer, '❯' or '>' (2.1), and a no-break space
        // (`[pointer,"\xA0"]`).
        // The worker trims only the window's ASCII padding, so the box is held to the row with
        // its no-break space; held without it, the worker read a changed box and every Claude
        // reply was refused (#843 review).
        console.Rows = [.. ClaudeIdle().Take(5), pointer + "\u00A0", .. ClaudeIdle().Skip(6)];
        console.OnInject = plan => Fixture.Append(claude, ClaudePrompt(Typed(plan)));

        var result = await ReplyAsync(ClaudeId, "Ship it");

        Assert.Equal(new ReplyResult(AnswerOutcome.Delivered), result);
        Assert.Equal((5, pointer + "\u00A0"), Assert.Single(Assert.Single(console.Plans).Plan.Sends).Expect![1] is var row ? (row.Row, row.Text) : default);
    }

    [Fact]
    public async Task A_Claude_reply_typed_while_it_works_is_delivered_by_the_queue_entry_that_records_it()
    {
        console.Rows = ClaudeIdle();
        console.OnInject = plan => Fixture.Append(claude, ClaudeQueued(Typed(plan)));

        Assert.Equal(AnswerOutcome.Delivered, (await ReplyAsync(ClaudeId, "Also add tests.")).Outcome);
        Assert.Single(console.Plans);
    }

    [Fact]
    public async Task A_queued_prompt_taken_later_does_not_confirm_a_second_reply_of_the_same_words()
    {
        submitPatience = TimeSpan.Zero;
        console.Rows = ClaudeIdle();
        console.OnInject = plan => Fixture.Append(claude, ClaudeQueued(Typed(plan)));
        Assert.Equal(AnswerOutcome.Delivered, (await ReplyAsync(ClaudeId, "again")).Outcome);

        // As the second reply is typed, Claude takes the first from its queue, recording it once
        // more, and swallows the second's keys.
        console.OnInject = _ => Fixture.Append(claude, ClaudePrompt("again", source: "queued"));

        var second = await ReplyAsync(ClaudeId, "again");

        Assert.Equal(AnswerOutcome.Unconfirmed, second.Outcome);
    }

    public static TheoryData<string> PromptScreens => ["permission", "question"];

    [Theory]
    [MemberData(nameof(PromptScreens))]
    public async Task A_Claude_reply_is_refused_with_nothing_typed_while_a_prompt_holds_its_screen(string prompt)
    {
        console.Rows = prompt == "permission" ? ClaudePermission() : ClaudeQuestion();

        var result = await ReplyAsync(ClaudeId, "1");

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Contains("input box is not on its screen", result.Reason);
        Assert.Empty(console.Plans);
    }

    [Fact]
    public async Task A_Codex_reply_is_refused_with_nothing_typed_while_words_are_already_in_its_input_box()
    {
        console.Rows = CodexIdle("half a thought");

        Assert.Contains("already typed in Codex's input box", (await ReplyAsync(CodexId, "hello")).Reason);
        Assert.Empty(console.Plans);
    }

    [Fact]
    public async Task A_reply_is_refused_with_nothing_typed_while_the_input_box_holds_a_command_it_would_complete()
    {
        // Claude leaves what it stripped of invisible characters in its box, unsent: a reply's
        // Enter would run it (#448).
        foreach (var held in new[] { "/", "/cle", "!", " \u3164!dir" })
        {
            console.Rows = ClaudeIdle(held);
            var result = await ReplyAsync(ClaudeId, "clear");
            Assert.Equal(AnswerOutcome.Refused, result.Outcome);
            Assert.Contains("holds a command that a reply would run", result.Reason);
        }
        Assert.Empty(console.Plans);
    }

    [Fact]
    public async Task A_Claude_box_showing_a_suggested_prompt_is_typed_into_since_its_screen_cannot_tell_that_from_typed_words()
    {
        // Claude 2.1 suggests a next prompt in its empty box, as text like any other.
        console.Rows = ClaudeIdle("Name one colour of the owl in a single word.");
        console.OnInject = plan => Fixture.Append(claude, ClaudePrompt(Typed(plan)));

        Assert.Equal(AnswerOutcome.Delivered, (await ReplyAsync(ClaudeId, "hello")).Outcome);
    }

    [Fact]
    public async Task A_reply_is_refused_when_the_input_box_changes_just_before_its_keys_go()
    {
        console.Rows = ClaudeIdle();
        console.BeforeInject = () => console.Rows = ClaudePermission();

        var result = await ReplyAsync(ClaudeId, "hello");

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Contains("screen changed", result.Reason);
        Assert.Empty(console.Typed);
    }

    [Theory]
    // The box holding the reply, as drawn: plain, or with Claude Code's pointer and no-break
    // space, and a no-break space at the row's end too. The Enter again is held to the rows as
    // the worker reads them, which trims only the window's ASCII padding (#843 review, Copilot
    // 5780796076).
    [InlineData("> a long reply")]
    [InlineData("\u276F\u00A0a long reply\u00A0")]
    public async Task A_Claude_reply_whose_Enter_was_taken_as_part_of_the_paste_gets_Enter_again_held_to_the_box_holding_it(string drawn)
    {
        console.Rows = ClaudeIdle();
        console.OnInject = plan =>
        {
            if (plan.Sends is [{ Text: "", Enter: true }]) { Fixture.Append(claude, ClaudePrompt("a long reply")); }
            else { console.Rows = [.. ClaudeIdle().Take(5), drawn, .. ClaudeIdle().Skip(6)]; }
        };

        var result = await ReplyAsync(ClaudeId, "a long reply");

        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(2, console.Plans.Count);
        var enter = Assert.Single(console.Plans[1].Plan.Sends);
        Assert.Equal(("", true), (enter.Text, enter.Enter));
        Assert.Equal((5, drawn), (enter.Expect![1].Row, enter.Expect[1].Text));
    }

    // Codex review of #3743: the Enter pressed again once Claude took the first as part of the paste is a send
    // like the first, so a fenced reply (Lite) whose authority is lost meanwhile presses nothing more.
    // Lost at the retry's own attach (#6814, Copilot review): the rows are unchanged, so only its Final stops the Enter.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task A_fenced_Claude_reply_presses_Enter_again_only_while_its_fence_holds_and_holds_the_keys_to_it(bool lost, bool atAttach)
    {
        console.Rows = ClaudeIdle();
        var (current, hooked) = (true, false);
        console.OnInject = plan =>
        {
            if (plan.Sends is [{ Text: "", Enter: true }]) { Fixture.Append(claude, ClaudePrompt("a long reply")); return; }
            console.Rows = [.. ClaudeIdle().Take(5), "> a long reply", .. ClaudeIdle().Skip(6)];
            // messaging killed, grant revoked or account changed while the paste was taken in, or as the retry attaches
            if (atAttach) { console.Attached = () => (current, hooked) = (false, true); }
            else if (lost) { current = false; }
        };
        var request = new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "a long reply", StillCurrent = () => current };

        var result = await (replier ??= Replier()).ReplyAsync(request, Peer);

        if (lost)
        {
            Assert.Single(console.Plans);
            Assert.NotEqual(AnswerOutcome.Delivered, result.Outcome);
            Assert.Equal(atAttach, hooked);
            // #8812 review: the reply left unrecorded in the box is marked, so a later ordinary reply is refused, never submitted with it.
            var next = await replier.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
            Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
            Assert.Single(console.Plans);
            return;
        }
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(2, console.Plans.Count);
        Assert.NotNull(console.Plans[1].Plan.Proceed);
    }

    // Claude Code drops the head of a burst it takes for a paste. The console here keeps only the last 300
    // characters of any one send, as the live one did to a 4514-character reply, and records the prompt on Enter.
    [Fact]
    public async Task A_long_Claude_reply_arrives_whole_because_no_one_send_is_long_enough_to_be_taken_for_a_paste()
    {
        var words = string.Concat(Enumerable.Range(1, 90).Select(i => $"word{i:000} ")).Trim();
        var typed = new System.Text.StringBuilder();
        console.Rows = ClaudeIdle();
        console.OnInject = plan =>
        {
            foreach (var send in plan.Sends)
            {
                typed.Append(send.Text.Length > 300 ? send.Text[^300..] : send.Text);
                if (send.Enter) { Fixture.Append(claude, ClaudePrompt(typed.ToString())); }
            }
        };

        var result = await ReplyAsync(ClaudeId, words);

        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        var sends = console.Plans.SelectMany(p => p.Plan.Sends).ToList();
        Assert.True(sends.Count > 1, "typed in one burst");
        Assert.All(sends, s => Assert.True(s.Text.Length <= 100));
        Assert.NotNull(sends[0].Expect);
        Assert.All(sends.Skip(1), s => Assert.Null(s.Expect));
        Assert.All(sends.SkipLast(1), s => Assert.False(s.Enter));
        Assert.True(sends[^1].Enter);
        Assert.Equal(words, typed.ToString().Trim());
    }

    [Fact]
    public async Task No_Enter_is_pressed_again_once_a_prompt_has_taken_the_input_box_and_the_reply_is_unconfirmed()
    {
        console.Rows = ClaudeIdle();
        console.OnInject = _ => console.Rows = ClaudePermission();

        var result = await ReplyAsync(ClaudeId, "go on");

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains("did not record the reply", result.Reason);
        Assert.DoesNotContain("at the machine", result.Reason);
        Assert.Single(console.Plans);
    }

    [Fact]
    public async Task An_input_box_that_has_not_taken_in_all_of_the_reply_yet_is_looked_at_again_before_Enter_is_pressed()
    {
        console.Rows = ClaudeIdle();
        console.OnInject = plan =>
        {
            if (plan.Sends is [{ Text: "", Enter: true }]) { Fixture.Append(claude, ClaudePrompt("drawn late")); return; }
            // The box shows only the start of the words until it has been looked at so; the rest comes after.
            console.Rows = ClaudeIdle("dra");
        };
        var part = ClaudeIdle("dra");
        var lookedAtPart = 0;
        console.AfterRead = rows =>
        {
            if (rows.SequenceEqual(part)) { lookedAtPart++; console.Rows = ClaudeIdle("drawn late"); }
        };

        Assert.Equal(AnswerOutcome.Delivered, (await ReplyAsync(ClaudeId, "drawn late")).Outcome);
        Assert.Equal(1, lookedAtPart);
        Assert.Equal(2, console.Plans.Count);
    }

    [Fact]
    public async Task A_Claude_reply_that_never_records_gets_two_more_Enters_at_most()
    {
        console.Rows = ClaudeIdle();
        console.OnInject = _ => console.Rows = ClaudeIdle("stuck");

        Assert.Equal(AnswerOutcome.Unconfirmed, (await ReplyAsync(ClaudeId, "stuck")).Outcome);
        Assert.Equal(3, console.Plans.Count);
    }

    [Fact]
    public async Task A_Claude_reply_with_files_mentions_each_ahead_of_the_words_and_is_delivered_once_Claude_has_read_every_one()
    {
        console.Rows = ClaudeIdle();
        var shot = Upload(Png(300), "Screen Shot.png");
        var notes = Upload("# plan\n"u8.ToArray(), "plan.md");
        console.OnInject = plan =>
        {
            var line = Typed(plan);
            Fixture.Append(claude, ClaudePrompt(line));
            foreach (var path in line.Split(' ').Where(w => w.StartsWith('@')).Select(w => w[1..])) { Fixture.Append(claude, ClaudeRead(path)); }
        };

        var result = await ReplyAsync(ClaudeId, "What do you see?", shot, notes);

        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        var bindings = System.Text.Json.JsonSerializer.SerializeToElement(result, ProtocolJson.Options).GetProperty("attachments").EnumerateArray().ToArray();
        Assert.Equal([shot, notes], bindings.Select(x => x.GetProperty("id").GetString()));
        var line = Typed(Assert.Single(console.Plans).Plan);
        Assert.Equal(line.Split(' ').Take(2), bindings.Select(x => x.GetProperty("ref").GetString()));
        Assert.Matches(@"^@\S+-Screen-Shot\.png @\S+-plan\.md What do you see\?$", line);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public async Task A_Claude_reply_with_a_file_queued_while_it_works_is_delivered_once_Claude_takes_it_and_reads_the_file()
    {
        console.Rows = ClaudeIdle();
        var shot = Upload(Png(300));
        console.OnInject = plan =>
        {
            var line = Typed(plan);
            Fixture.Append(claude, ClaudeQueued(line));
            Later(() => Fixture.Append(claude, ClaudePrompt(line, source: "queued"), ClaudeRead(line.Split(' ')[0][1..])));
        };

        Assert.Equal(AnswerOutcome.Delivered, (await ReplyAsync(ClaudeId, "and this", shot)).Outcome);
    }

    [Fact]
    public async Task A_prompt_queued_before_the_reply_and_taken_first_does_not_take_the_replys_files()
    {
        Fixture.Append(claude, ClaudeQueued("an earlier thought"));
        console.Rows = ClaudeIdle();
        var shot = Upload(Png(300));
        console.OnInject = plan =>
        {
            var line = Typed(plan);
            Fixture.Append(claude, ClaudeQueued(line));
            Later(() =>
            {
                Fixture.Append(claude, ClaudePrompt("an earlier thought", source: "queued"));
                Fixture.Append(claude, ClaudePrompt(line, source: "queued"), ClaudeRead(line.Split(' ')[0][1..]));
            });
        };

        Assert.Equal(AnswerOutcome.Delivered, (await ReplyAsync(ClaudeId, "and this", shot)).Outcome);
    }

    [Fact]
    public async Task A_Claude_reply_whose_file_Claude_reads_with_its_Read_tool_is_delivered_but_a_failed_read_is_not()
    {
        console.Rows = ClaudeIdle();
        var ok = true;
        console.OnInject = plan =>
        {
            var line = Typed(plan);
            var path = line.Split(' ')[0][1..];
            var id = "toolu_" + Guid.NewGuid().ToString("N");
            Fixture.Append(claude, ClaudePrompt(line),
                Claude.Assistant(second++, "tool_use", Claude.ToolUse(id, "Read", new JsonObject { ["file_path"] = path })),
                Claude.ToolResult(id, second++, error: !ok));
        };

        Assert.Equal(AnswerOutcome.Delivered, (await ReplyAsync(ClaudeId, "look", Upload(Png(300)))).Outcome);

        ok = false;
        Assert.Equal(AnswerOutcome.Unconfirmed, (await ReplyAsync(ClaudeId, "look again", Upload(Png(300)))).Outcome);
    }

    [Fact]
    public async Task A_prompt_queued_while_Claude_reads_a_replys_file_does_not_cost_the_reply_that_read()
    {
        console.Rows = ClaudeIdle();
        console.OnInject = plan =>
        {
            var line = Typed(plan);
            var id = "toolu_" + Guid.NewGuid().ToString("N");
            Fixture.Append(claude, ClaudePrompt(line),
                Claude.Assistant(second++, "tool_use", Claude.ToolUse(id, "Read", new JsonObject { ["file_path"] = line.Split(' ')[0][1..] })),
                ClaudeQueued("a later thought"),
                Claude.ToolResult(id, second++));
        };

        Assert.Equal(AnswerOutcome.Delivered, (await ReplyAsync(ClaudeId, "look", Upload(Png(300)))).Outcome);
    }

    // #7670 review: with the cursor reported, an empty Claude box's handoff checks include its caret, which the idle check holds to
    // the cursor read with the rows rather than failing for want of one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_idle_only_send_with_files_types_nothing_while_a_stale_idle_screen_still_shows_a_turn(bool cursor)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        Assert.Equal(SessionStatus.Idle, source.Get(ClaudeId)!.Status);
        if (cursor) { console.Cursor = new ScreenCell(2, 5); }
        console.Rows = ClaudeIdle();
        console.Rows[^1] += " · esc to interrupt";
        var shot = Upload(Png(100));
        ReplyRequest Send() => new() { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "look", RequireIdle = true,
            Attachments = [new AttachmentRef { Id = shot }] };

        var result = await Replier().ReplyAsync(Send(), Peer);

        Assert.Equal((AnswerOutcome.Refused, ReplyRefusal.Busy, ReplyKeyDisposition.NoKeysSent), (result.Outcome, result.Refusal, result.KeyDisposition));
        Assert.Empty(console.Plans);
        // The file stays for a retry once the turn has ended.
        console.Rows = ClaudeIdle();
        await Replier().ReplyAsync(Send(), Peer);
        Assert.NotEmpty(console.Plans);
    }

    // #7670 review: an agent's files to Claude go in the fenced handoff, so a draft, dialog or turn drawn before any key, between chunks
    // or before Enter stops it, and the @path mentions are part of the proven text.
    [Theory]
    [InlineData("none")]
    [InlineData("before")]
    [InlineData("between")]
    [InlineData("enter")]
    public async Task Files_to_Claude_in_a_handoff_are_mentioned_and_a_dialog_stops_it_before_keys_between_chunks_or_before_Enter(string at)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = ClaudeIdle();
        var words = "look " + new string('x', 120) + " end";
        void Dialog() => console.Rows[^1] = "eNtEr To CoNfIrM · eSc To CaNcEl";
        if (at == "before") { console.BeforeInject = Dialog; }
        var typed = ""; var first = true;
        console.OnInject = plan =>
        {
            typed += Typed(plan);
            console.Rows = ClaudeIdle(typed);
            if (plan.Sends.Any(s => s.Submit != SubmitKey.None))
            {
                var id = "toolu_" + Guid.NewGuid().ToString("N");
                Fixture.Append(claude, ClaudePrompt(typed),
                    Claude.Assistant(second++, "tool_use", Claude.ToolUse(id, "Read", new JsonObject { ["file_path"] = typed.Split(' ')[0][1..] })),
                    Claude.ToolResult(id, second++));
                return;
            }
            if (at == "between" && first || at == "enter" && typed.EndsWith(" end", StringComparison.Ordinal)) { console.BeforeInject = Dialog; }
            first = false;
        };
        var shot = Upload(Png(100));

        var result = await Replier().ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = words,
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => words,
            Attachments = [new AttachmentRef { Id = shot }] }, Peer);

        var outcome = at switch { "none" => AnswerOutcome.Delivered, "before" => AnswerOutcome.Refused, _ => AnswerOutcome.Unconfirmed };
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(at == "before" ? ReplyKeyDisposition.NoKeysSent : ReplyKeyDisposition.MayHaveBeenSent, result.KeyDisposition);
        Assert.Equal(at == "none" ? 1 : 0, console.Plans.SelectMany(p => p.Plan.Sends).Count(s => s.Submit != SubmitKey.None));
        if (at != "before") { Assert.StartsWith("@", typed); }
        if (at is "none" or "enter") { Assert.EndsWith(" end", typed); }
        if (at == "between") { Assert.DoesNotContain(" end", typed); }
        // Refused before any key, the file stays for a retry.
        if (at == "before") { Assert.Equal(1, store.Count); }
    }

    [Fact]
    public async Task A_Codex_handoff_with_files_is_refused_before_anything_is_claimed_or_typed()
    {
        console.Rows = CodexIdle();
        var shot = Upload(Png(100));

        var result = await Replier().ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "look",
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => "look",
            Attachments = [new AttachmentRef { Id = shot }] }, Peer);

        Assert.Equal((AnswerOutcome.Refused, ReplyKeyDisposition.NoKeysSent), (result.Outcome, result.KeyDisposition));
        Assert.Empty(console.Plans);
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public async Task A_Claude_reply_whose_file_is_never_read_is_unconfirmed()
    {
        console.Rows = ClaudeIdle();
        console.OnInject = plan => Fixture.Append(claude, ClaudePrompt(Typed(plan)));

        var result = await ReplyAsync(ClaudeId, "look", Upload(Png(100)));

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains("has not read every file", result.Reason);
        Assert.DoesNotContain("at the machine", result.Reason);
        Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(result, ProtocolJson.Options).TryGetProperty("attachments", out _));
    }

    // ---- Codex ----

    [Theory]
    [InlineData(ClaudeId, "Please test Enter to confirm")]
    [InlineData(CodexId, "Would you like to review this change?")]
    public async Task A_lane_handoff_accepts_dialog_phrases_only_inside_its_reserved_input(string id, string phrase)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = id == ClaudeId ? ClaudeIdle() : CodexIdle();
        console.Rows[2] = "Previous output: " + phrase;
        var frame = phrase + new string('x', 110);
        var typed = ""; var reserved = 0;
        console.OnInject = plan =>
        {
            typed += Typed(plan);
            console.Rows = id == ClaudeId ? ClaudeIdle(typed) : CodexIdle(typed);
            if (plan.Sends.Any(s => s.Submit != SubmitKey.None))
            { Fixture.Append(id == ClaudeId ? claude : rollout, id == ClaudeId ? ClaudePrompt(frame) : CodexPrompt(frame)); }
        };
        var result = await Replier().ReplyAsync(new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(),
            Text = "not reserved", RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true,
            HandoffText = () => { reserved++; return frame; } }, Peer);
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(frame, typed);
        Assert.Equal(1, reserved);
        Assert.Single(console.Plans.SelectMany(p => p.Plan.Sends), s => s.Submit != SubmitKey.None);
    }
    [Theory]
    [InlineData(ClaudeId, false)]
    [InlineData(CodexId, false)]
    [InlineData(ClaudeId, true)]
    [InlineData(CodexId, true)]
    public async Task An_urgent_lane_handoff_ignores_output_and_spinner_redraws_outside_the_unchanged_composer(string id, bool afterTyping)
    {
        Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, second++));
        await source.RefreshAsync();
        Assert.Equal(SessionStatus.Working, source.Get(id)!.Status);
        console.Rows = id == ClaudeId ? ClaudeIdle() : CodexIdle();
        void Redraw()
        {
            console.Rows[2] = "Unrelated output quotes: Enter to confirm / Would you like to review";
            console.Rows[^1] += " · spinner changed";
        }
        if (!afterTyping) { console.BeforeInject = Redraw; }
        var frame = "reserved urgent message"; var typed = ""; var reserved = 0;
        console.OnInject = plan =>
        {
            typed += Typed(plan);
            console.Rows = id == ClaudeId ? ClaudeIdle(typed) : CodexIdle(typed);
            if (plan.Sends.Any(s => s.Submit != SubmitKey.None))
            { Fixture.Append(id == ClaudeId ? claude : rollout, id == ClaudeId ? ClaudePrompt(frame) : CodexPrompt(frame)); }
            else if (afterTyping) { console.BeforeInject = Redraw; }
        };
        var result = await Replier().ReplyAsync(new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(),
            Text = frame, RequireEmptyBox = true, StillCurrent = () => true,
            HandoffText = () => { reserved++; return frame; } }, Peer);
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(1, reserved);
        Assert.Equal(frame, typed);
        Assert.Equal(2, console.Plans.Count);
    }
    [Theory]
    [InlineData(ClaudeId, false)]
    [InlineData(CodexId, false)]
    [InlineData(ClaudeId, true)]
    [InlineData(CodexId, true)]
    [InlineData(ClaudeId, false, "raw-turn")]
    [InlineData(CodexId, false, "raw-turn")]
    [InlineData(ClaudeId, true, "raw-turn")]
    [InlineData(CodexId, true, "raw-turn")]
    [InlineData(ClaudeId, true, "wrapped-draft")]
    [InlineData(CodexId, true, "wrapped-draft")]
    [InlineData(CodexId, false, "empty-footer")]
    [InlineData(ClaudeId, true, "paragraph-draft")]
    [InlineData(CodexId, true, "paragraph-draft")]
    [InlineData(ClaudeId, true, "paragraph-before")]
    [InlineData(CodexId, true, "paragraph-before")]
    public async Task A_lane_handoff_blocks_dialogs_turns_and_input_boundary_changes_before_any_write(string id, bool afterTyping, string change = "dialog")
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = id == ClaudeId ? ClaudeIdle() : CodexIdle();
        void Dialog()
        {
            if (change == "paragraph-draft") { console.Rows.InsertRange(id == ClaudeId ? 6 : 5, ["", "foreign first paragraph", "", "foreign second paragraph"]); }
            else if (change == "paragraph-before") { console.Rows.InsertRange(id == ClaudeId ? 5 : 4, [id == ClaudeId ? "> foreign first paragraph" : "› foreign first paragraph", ""]); }
            else if (change == "wrapped-draft") { console.Rows[id == ClaudeId ? 6 : 5] = "unexpected wrapped draft"; }
            else { console.Rows[^1] = change == "raw-turn" ? "eSc To InTeRrUpT" : change == "empty-footer" ? "spinner without empty-box evidence" : "eNtEr To CoNfIrM · eSc To CaNcEl"; }
        }
        if (!afterTyping) { console.BeforeInject = Dialog; }
        console.OnInject = plan =>
        {
            console.Rows = id == ClaudeId ? ClaudeIdle(Typed(plan)) : CodexIdle(Typed(plan));
            if (change is "paragraph-draft" or "paragraph-before") { Dialog(); }
            else { console.BeforeInject = Dialog; }
        };
        var frame = id == ClaudeId ? "Please test Enter to confirm" : "Would you like to review this change?";
        var request = new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = frame,
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => frame };
        var service = Replier();
        var result = await service.ReplyAsync(request, Peer);
        Assert.Equal(afterTyping ? AnswerOutcome.Unconfirmed : AnswerOutcome.Refused, result.Outcome);
        Assert.Equal(afterTyping ? ReplyKeyDisposition.MayHaveBeenSent : ReplyKeyDisposition.NoKeysSent, result.KeyDisposition);
        Assert.All(console.Plans.SelectMany(p => p.Plan.Sends), s => Assert.Equal(SubmitKey.None, s.Submit));
        Assert.Equal(afterTyping ? 1 : 0, console.Plans.Count);
        Assert.Equal(result, await service.ReplyAsync(request, Peer));
        Assert.Equal(afterTyping ? 1 : 0, console.Plans.Count);
    }
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_Codex_paragraph_added_into_the_window_padding_after_the_reserved_text_is_proven_stops_Enter(int paragraphs)
    {
        // #5301 review F1: a fixed 13-row window, so the moved status and footer land in existing padding.
        List<string> Window(string typed) => [.. CodexIdle(typed), .. Enumerable.Repeat("", 5)];
        console.Rows = [.. CodexIdle(), .. Enumerable.Repeat("", 5)];
        console.OnInject = plan =>
        {
            var rows = Window(Typed(plan));
            console.BeforeInject = () =>
            {
                List<string> added = [.. Enumerable.Range(1, paragraphs).SelectMany(p => new[] { $"foreign paragraph {p}", "" })];
                rows.InsertRange(6, added);
                console.Rows = [.. rows.Take(13)];
            };
            console.Rows = rows;
        };
        var frame = "reserved queued message";
        var result = await Replier().ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = frame,
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => frame }, Peer);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.All(Assert.Single(console.Plans).Plan.Sends, s => Assert.Equal(SubmitKey.None, s.Submit));
    }
    [Theory]
    [InlineData(ClaudeId)]
    [InlineData(CodexId)]
    public async Task A_lane_handoff_reserves_nothing_while_a_stale_idle_screen_still_shows_a_turn(string id)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        Assert.Equal(SessionStatus.Idle, source.Get(id)!.Status);
        console.Rows = id == ClaudeId ? ClaudeIdle() : CodexIdle();
        console.Rows[^1] += " · esc to interrupt";
        var reserved = 0;
        var result = await Replier().ReplyAsync(new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = "next",
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => { reserved++; return "next"; } }, Peer);
        Assert.Equal(ReplyKeyDisposition.NoKeysSent, result.KeyDisposition);
        Assert.Equal(0, reserved);
        Assert.Empty(console.Plans);
    }
    [Theory]
    [InlineData(ClaudeId, true)]
    [InlineData(CodexId, true)]
    [InlineData(ClaudeId, false)]
    [InlineData(CodexId, false)]
    [InlineData(ClaudeId, true, true)]
    [InlineData(CodexId, true, true)]
    public async Task A_lane_handoff_reserves_once_before_keys_confirms_only_the_reserved_text_and_never_retries_Enter(string id, bool record, bool parked = false)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        // A lane park stays separate from session status and still drains once the box is clear.
        if (parked) { source.QueueDeferral = _ => new QueueDeferral("draft", Fixture.T0, Fixture.T0, 0, true) { LaneError = "composer-unverified" }; }
        await source.RefreshAsync();
        Assert.Equal(SessionStatus.Idle, source.Get(id)!.Status);
        Assert.Equal(parked ? "composer-unverified" : null, source.Get(id)!.QueueDeferral?.LaneError);
        console.Rows = id == ClaudeId ? ClaudeIdle() : CodexIdle();
        var reserved = 0; var typed = "";
        var frame = "journal envelope q1" + new string('x', 110);
        console.OnInject = plan =>
        {
            Assert.Equal(1, reserved);
            typed += Typed(plan);
            Assert.StartsWith(typed, frame);
            console.Rows = id == ClaudeId ? ClaudeIdle(typed) : CodexIdle(typed);
            // Claude Code 2.1.334 reserves four rule cells and keeps a two-cell gutter on continuation rows.
            var lines = typed.Chunk(id == ClaudeId ? Rule.Length - 4 : 8).Select(chars => new string(chars)).ToArray();
            var row = id == ClaudeId ? 5 : 4;
            console.Rows[row] = (id == ClaudeId ? "> " : "› ") + lines[0];
            console.Rows.InsertRange(row + 1, lines.Skip(1).Select(line => id == ClaudeId ? "  " + line : line));
            if (record && plan.Sends.Any(s => s.Submit != SubmitKey.None))
            { Fixture.Append(id == ClaudeId ? claude : rollout, id == ClaudeId ? ClaudePrompt(frame) : CodexPrompt(frame)); }
        };
        var request = new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = "not the reserved words",
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => { reserved++; return frame; } };
        var service = Replier();
        var result = await service.ReplyAsync(request, Peer);
        Assert.Equal(record ? AnswerOutcome.Delivered : AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Equal(1, reserved);
        Assert.Equal(id == ClaudeId ? 3 : 2, console.Plans.Count);
        Assert.Equal(frame, typed);
        Assert.Equal(0, Assert.Single(console.Plans.SelectMany(p => p.Plan.Sends), s => s.Submit != SubmitKey.None).EnterDelayMs);
        Assert.Equal(result, await service.ReplyAsync(request, Peer));
        Assert.Equal(id == ClaudeId ? 3 : 2, console.Plans.Count);
        if (record || parked) { return; }
        // Audit item 3: the same unconfirmed result, returned to the lane, parks it typed-unconfirmed and a person sees it.
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var scheduler = new DeliveryLaneScheduler(journal, new DeliveryGate(), _ => (true, true), (_, _, _) => throw new InvalidOperationException(),
            _ => { }, time) { Dispatch = (lane, _) => { lane.HandoffText!(); return Task.FromResult(result); } };
        source.QueueDeferral = scheduler.ReadDeferral;
        var sender = new DeliverySender("agent"); var queued = Guid.NewGuid();
        scheduler.Offer(queued, id, sender, "next", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        Assert.True(scheduler.CanResume(id));
        await source.RefreshAsync();
        Assert.Equal((SessionStatus.Idle, null, "composer-unverified"),
            (source.Get(id)!.Status, source.Get(id)!.Attention, source.Get(id)!.QueueDeferral?.LaneError));
        Assert.StartsWith("unconfirmed: typed-unconfirmed since ", scheduler.Query(queued, id, sender).Reason);
    }
    // The lane handoff tests below start from an idle Claude box and hand off a frame longer than one send.
    async Task<string> IdleClaudeLaneAsync()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = ClaudeIdle();
        return "journal envelope q1 " + new string('x', 110);
    }

    static Task<ReplyResult> HandOffAsync(ReplyService service, string id, string frame) => service.ReplyAsync(new ReplyRequest { Id = id,
        Request = Guid.NewGuid().ToString(), Text = frame, RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => frame }, Peer);

    // #8504: a handoff whose reserved text stops being proven part way takes its own words back out, says which check
    // failed, and hands the lane a resume that offers it again; past MaxWithdrawals in a row the send just stays unconfirmed.
    // Claude takes Ctrl+U typed as a character; Codex ignores that, so its words come out with the real key (SubmitKey.Clear),
    // and its footer's "? for shortcuts", shown only while nothing at all is typed, proves the box empty without a Ctrl+E look.
    [Theory]
    [InlineData(ClaudeId)]
    [InlineData(CodexId)]
    public async Task A_stopped_lane_handoff_takes_its_fragment_back_out_names_the_check_and_offers_the_send_again(string id)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        List<string> Shows(string typed) => id == ClaudeId ? ClaudeIdle(typed) : CodexIdle(typed.Length == 0 ? null : typed);
        var frame = "journal envelope q1 " + new string('x', 110);
        var service = Replier();
        for (var attempt = 1; attempt <= ReplyService.MaxWithdrawals + 1; attempt++)
        {
            console.Rows = Shows("");
            console.Plans.Clear();
            var typed = "";
            console.OnInject = plan =>
            {
                if (Withdrawing(plan)) { typed = ""; console.Rows = id == ClaudeId ? ClaudeCleared() : Shows(""); return; }
                // The box never draws the last words of the first part, so the reserved text is never proven.
                typed += Typed(plan);
                console.Rows = Shows(typed[..^10]);
            };
            var result = await HandOffAsync(service, id, frame);
            Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
            Assert.Equal(ReplyKeyDisposition.MayHaveBeenSent, result.KeyDisposition);
            if (id == ClaudeId)
            {
                Assert.Equal(3, console.Plans.Count);
                AssertWithdrew();
                Assert.All(console.Plans.SelectMany(p => p.Plan.Sends), s => Assert.Equal(SubmitKey.None, s.Submit));
            }
            else
            {
                Assert.Equal(2, console.Plans.Count);
                Assert.True(console.Plans[^1].Plan.Sends is [{ Text: "", Submit: SubmitKey.Clear }]);
                Assert.All(console.Plans.SelectMany(p => p.Plan.Sends), s => Assert.DoesNotContain(s.Submit, new[] { SubmitKey.Enter, SubmitKey.Queue, SubmitKey.Tab }));
            }
            Assert.Equal("", typed);
            Assert.Contains(logged, l => l.Contains("stopped typing a lane handoff", StringComparison.Ordinal) && l.Contains("check=holds", StringComparison.Ordinal)
                && l.Contains("withdraw cleared", StringComparison.Ordinal));
            if (attempt <= ReplyService.MaxWithdrawals) { Assert.Equal(ReplyResult.ResumeCleared, await result.ResumeHandoff!()); }
            else { Assert.Null(result.ResumeHandoff); }
        }
    }

    // #8504: a Codex box that ignores the Clear key (it never takes its words out) is pressed at most a bounded number of
    // times, never with text or Enter, and its words stay marked: the send is not offered again and nothing joins them.
    [Fact]
    public async Task A_stopped_Codex_lane_handoff_whose_box_ignores_the_clear_key_is_marked_and_never_offered_again()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = CodexIdle();
        var frame = "journal envelope q1 " + new string('x', 110);
        var typed = "";
        console.OnInject = plan => { typed += Typed(plan); console.Rows = CodexIdle(typed[..^10]); };
        var service = Replier();
        var result = await HandOffAsync(service, CodexId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains(logged, l => l.Contains("stopped typing a lane handoff", StringComparison.Ordinal) && l.Contains("withdraw composer-unverified", StringComparison.Ordinal));
        Assert.True(console.Plans.Count > 1);
        Assert.All(console.Plans.Skip(1), p => Assert.True(p.Plan.Sends is [{ Text: "", Submit: SubmitKey.Clear }]));
        Assert.NotEqual(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
        var pressed = console.Plans.Count;
        var next = await service.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
        Assert.Equal(pressed, console.Plans.Count);
    }

    // #8504: words in the box that are not the start of the handoff (the owner typed on) are never cleared, and
    // they are marked: a later reply that would have gone on the end of them (#8328's m125 path) is refused.
    [Fact]
    public async Task A_stopped_lane_handoff_leaves_a_foreign_draft_alone_and_no_later_reply_joins_it()
    {
        var frame = await IdleClaudeLaneAsync();
        console.OnInject = plan => console.Rows = ClaudeIdle(Typed(plan) + " why aren't you working?");
        var service = Replier();
        var result = await HandOffAsync(service, ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Single(console.Plans);
        Assert.Contains(logged, l => l.Contains("check=holds", StringComparison.Ordinal) && l.Contains("withdraw foreign-draft", StringComparison.Ordinal));
        Assert.Equal("foreign-draft", await result.ResumeHandoff!());
        // #8504 review: the box then shows exactly the handoff's typed words again; its ownership stays lost, so nothing is pressed.
        console.Rows = ClaudeIdle(Typed(console.Plans[0].Plan));
        Assert.Equal("foreign-draft", await result.ResumeHandoff!());
        Assert.Single(console.Plans);
        var next = await service.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(AnswerOutcome.Refused, next.Outcome);
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
        Assert.Single(console.Plans);
        // Once the box is empty, nobody can say whether its words were sent or cleared: the lane goes on, nothing offered again.
        console.Rows = ClaudeIdle();
        Assert.Null(await result.ResumeHandoff!());
        Assert.Single(console.Plans);
    }

    // #8527 P1 (GPT review): a box that holds the handoff's words with its spacing changed (joined, doubled, or after a leading
    // space) is not the host's own typed text, whatever its letters: it is never pressed on, and the send is not offered again.
    // #8742 P1 (Q17): Codex too, now that its real Clear key is pressed: a space put inside a word is a person's edit.
    [Theory]
    [InlineData(ClaudeId, "joined")]
    [InlineData(ClaudeId, "double")]
    [InlineData(ClaudeId, "leading")]
    [InlineData(ClaudeId, "spaced")]
    [InlineData(CodexId, "joined")]
    [InlineData(CodexId, "double")]
    [InlineData(CodexId, "leading")]
    [InlineData(CodexId, "spaced")]
    public async Task A_stopped_lane_handoff_leaves_its_words_alone_once_their_spacing_differs(string id, string change)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        List<string> Shows(string typed) => id == ClaudeId ? ClaudeIdle(typed) : CodexIdle(typed.Length == 0 ? null : typed);
        console.Rows = Shows("");
        var frame = "journal envelope q12 harmless words " + new string('x', 110);
        string Changed(string typed) => change switch
        {
            "joined" => typed.Replace("journal envelope", "journalenvelope", StringComparison.Ordinal),
            "double" => typed.Replace("journal envelope", "journal  envelope", StringComparison.Ordinal),
            "spaced" => typed.Replace("journal envelope", "journal enve lope", StringComparison.Ordinal),
            _ => " " + typed,
        };
        var typed = "";
        console.OnInject = plan => { typed += Typed(plan); console.Rows = Shows(Changed(typed)); };
        var result = await HandOffAsync(Replier(), id, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.DoesNotContain(console.Plans, p => Clears(p.Plan));
        Assert.Contains(logged, l => l.Contains("stopped typing a lane handoff", StringComparison.Ordinal) && l.Contains("withdraw foreign-draft", StringComparison.Ordinal));
        Assert.Equal("foreign-draft", await result.ResumeHandoff!());
        Assert.DoesNotContain(console.Plans, p => Clears(p.Plan));
    }

    // #8527 review: once a box held words that were not the handoff's, it is never pressed on again, even when a later look
    // shows only the handoff's own start: until it reads empty the resume stays keyless, then the lane goes on.
    [Fact]
    public async Task A_lane_handoff_that_once_met_a_foreign_draft_never_presses_on_a_later_resume()
    {
        var frame = await IdleClaudeLaneAsync();
        var typed = "";
        console.OnInject = plan => { typed += Typed(plan); console.Rows = ClaudeIdle(typed + " why aren't you working?"); };
        var result = await HandOffAsync(Replier(), ClaudeId, frame);
        Assert.Contains(logged, l => l.Contains("withdraw foreign-draft", StringComparison.Ordinal));
        console.Rows = ClaudeIdle(typed[..^10]);
        Assert.Equal("foreign-draft", await result.ResumeHandoff!());
        Assert.Single(console.Plans);
        console.Rows = ClaudeIdle();
        Assert.Null(await result.ResumeHandoff!());
        Assert.Single(console.Plans);
    }

    // #8527 review: the Enter-only last send that typed nothing (its fence stopped it) wrote no Enter, whatever its submit
    // fields leave unset: the words still in the box are the host's own, taken back out and offered again.
    [Fact]
    public async Task A_lane_handoff_whose_Enter_typed_nothing_is_taken_back_out_and_offered_again()
    {
        var frame = await IdleClaudeLaneAsync();
        var typed = "";
        console.OnInject = plan =>
        {
            if (Withdrawing(plan)) { typed = ""; console.Rows = ClaudeCleared(); return; }
            typed += Typed(plan);
            console.Rows = ClaudeIdle(typed);
        };
        console.Result = plan => plan.Sends.Any(s => s.Submit != SubmitKey.None) ? new InjectionResult(InjectionStatus.NothingTyped, "stopped before typing") : null;
        var result = await HandOffAsync(Replier(), ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        AssertWithdrew();
        Assert.Equal("", typed);
        Assert.Equal(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
    }

    // #8527 review (CCR r4987168378): the bound the box is read back against counts only what the stopped send provably wrote.
    // A send that typed nothing adds none of its text, an interrupted one only its written count, an unknown count none: a
    // person's matching characters past that bound are not the host's, so the box is never pressed on and stays marked.
    [Theory]
    [InlineData("nothing", null, 1)]
    [InlineData("interrupted", 5, 6)]
    [InlineData("unknown", null, 5)]
    // #8527 review (r4987542642): a box showing all of the planned words still holds more than was provably written.
    [InlineData("nothing", null, 30)]
    [InlineData("interrupted", 5, 30)]
    [InlineData("unknown", null, 30)]
    public async Task A_stopped_lane_handoff_never_claims_text_its_last_send_did_not_write(string stop, int? written, int shown)
    {
        var frame = await IdleClaudeLaneAsync();
        var injects = 0;
        console.OnInject = plan => console.Rows = ClaudeIdle(frame[..(++injects == 1 ? 100 : 100 + shown)]);
        console.Result = _ => injects < 2 ? null : stop == "nothing"
            ? new InjectionResult(InjectionStatus.NothingTyped, WorkerInjector.ScreenChanged)
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = written, SubmitWritten = false, EnterWritten = false };
        var service = Replier();
        var result = await HandOffAsync(service, ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains(logged, l => l.Contains("stopped typing a lane handoff", StringComparison.Ordinal) && l.Contains("withdraw foreign-draft", StringComparison.Ordinal));
        Assert.DoesNotContain(console.Plans, p => Clears(p.Plan));
        Assert.Equal("foreign-draft", await result.ResumeHandoff!());
        Assert.DoesNotContain(console.Plans, p => Clears(p.Plan));
        console.Result = null;
        var next = await service.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
    }

    // #8527 review: an interrupted send's written count is the host's own, so a box holding exactly that much is taken back out.
    [Fact]
    public async Task A_stopped_lane_handoff_takes_out_what_its_interrupted_send_wrote()
    {
        var frame = await IdleClaudeLaneAsync();
        var injects = 0;
        console.OnInject = plan =>
        {
            if (Withdrawing(plan)) { console.Rows = ClaudeCleared(); return; }
            console.Rows = ClaudeIdle(frame[..(++injects == 1 ? 100 : 105)]);
        };
        console.Result = plan => injects < 2 || Withdrawing(plan) ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 5, SubmitWritten = false, EnterWritten = false };
        var result = await HandOffAsync(Replier(), ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        AssertWithdrew();
        Assert.Equal(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
    }

    // #8840 (#8527 review): rows are read with the window's padding trimmed, so a space a person typed after the stopped words
    // reads the same as none. Only the cursor, just past the words and what the host itself typed there, shows the box is its
    // own; one past that, or none at all, leaves the box alone and marked.
    [Theory]
    [InlineData("own-space")]
    [InlineData("added-space")]
    [InlineData("no-cursor")]
    // Copilot review: a person's space after the words, stepped back over with Left, leaves the cursor just past them; or one
    // typed after the box was read, before the keys. Neither is ever deleted.
    [InlineData("space-left")]
    [InlineData("space-before-keys")]
    public async Task A_stopped_lane_handoff_takes_out_only_a_box_whose_cursor_ends_at_its_words(string mode)
    {
        await IdleClaudeLaneAsync();
        var frame = "journal envelope q1 " + new string('x', 84) + " " + new string('x', 30);
        var shown = mode == "own-space" ? 105 : 104;
        var injects = 0;
        console.NoCursor = mode == "no-cursor";
        console.OnInject = plan =>
        {
            // Ctrl+U erases from the line's start to the cursor, Ctrl+E moves it to the input's end: the person's space stays.
            switch (Typed(plan))
            {
                case "\u0015": (console.Rows, console.Cursor) = mode == "space-left" ? (ClaudeIdle(" "), (ScreenCell?)new ScreenCell(2, 5)) : (ClaudeCleared(), null); return;
                case "\u0005": console.Cursor = null; return;
            }
            console.Rows = ClaudeIdle(frame[..(++injects == 1 ? 100 : shown)] + (mode is "added-space" or "space-left" ? " " : ""));
            if (injects == 2 && mode == "space-left") { console.Cursor = new ScreenCell(2 + shown, 5); }
            if (injects == 2 && mode == "space-before-keys") { console.BeforeInject = () => console.Rows = ClaudeIdle(frame[..shown] + " "); }
        };
        console.Result = plan => injects < 2 || Withdrawing(plan) ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = shown - 100, SubmitWritten = false, EnterWritten = false };
        var service = Replier();
        var result = await HandOffAsync(service, ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        if (mode == "own-space")
        {
            AssertWithdrew();
            Assert.Equal(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
            return;
        }
        Assert.Equal("foreign-draft", await result.ResumeHandoff!());
        // Ctrl+U goes only as far as the proved cursor (space-left's takes out the host's words before it); the person's space stays.
        Assert.DoesNotContain(console.Plans, p => mode != "space-left" && Typed(p.Plan).Contains('\u0015'));
        Assert.True(mode == "no-cursor" || console.Rows[5].Length > 2 && console.Rows[5].EndsWith(' '), console.Rows[5]);
        console.Result = null;
        var next = await service.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
    }

    // #8962 review: rows read trimmed, so a person's space after the cursor Ctrl+U stopped at reads as an empty box; Ctrl+E
    // then moves the cursor past it, which only a known cursor shows. A box whose cursor cannot be read after that look is
    // never credited as the host's clear: it stays parked, unverified.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stopped_lane_handoff_is_cleared_only_when_the_end_of_line_look_shows_the_cursor_at_the_start(bool unread)
    {
        await IdleClaudeLaneAsync();
        var frame = "journal envelope q1 " + new string('x', 84) + " " + new string('x', 30);
        var injects = 0;
        console.OnInject = plan =>
        {
            switch (Typed(plan))
            {
                case "\u0015": (console.Rows, console.Cursor) = (ClaudeCleared(), null); return;
                case "\u0005": console.NoCursor = unread; return;
            }
            console.Rows = ClaudeIdle(frame[..(++injects == 1 ? 100 : 105)]);
        };
        console.Result = plan => injects < 2 || Withdrawing(plan) ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 5, SubmitWritten = false, EnterWritten = false };
        var service = Replier();
        var result = await HandOffAsync(service, ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Equal(unread ? "composer-unverified" : ReplyResult.ResumeCleared, await result.ResumeHandoff!());
    }

    // Copilot review (#8962): a box the stopped handoff left marked can read empty with a person's space past the cursor, so
    // the next reply believes it empty only once the end-of-line look holds the cursor at its first cell.
    [Theory]
    [InlineData("unread")]
    [InlineData("space")]
    [InlineData("gone")]
    public async Task A_marked_box_that_reads_empty_takes_a_reply_only_after_the_end_of_line_look_shows_it_empty(string mode)
    {
        await IdleClaudeLaneAsync();
        var frame = "journal envelope q1 " + new string('x', 84) + " " + new string('x', 30);
        var injects = 0;
        console.OnInject = plan =>
        {
            switch (Typed(plan))
            {
                case "\u0015": (console.Rows, console.Cursor) = (ClaudeCleared(), null); return;
                case "\u0005": console.NoCursor = true; return;
            }
            console.Rows = ClaudeIdle(frame[..(++injects == 1 ? 100 : 105)]);
        };
        console.Result = plan => injects < 2 || Withdrawing(plan) ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 5, SubmitWritten = false, EnterWritten = false };
        var service = Replier();
        var result = await HandOffAsync(service, ClaudeId, frame);
        Assert.Equal("composer-unverified", await result.ResumeHandoff!());
        var pressed = console.Plans.Count;
        console.Result = null;
        console.NoCursor = mode == "unread";
        console.Cursor = mode == "unread" ? null : new ScreenCell(2, 5);
        console.OnInject = plan => { if (Typed(plan) == "\u0005") { console.Cursor = new ScreenCell(mode == "space" ? 3 : 2, 5); } };
        var next = await service.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        var after = console.Plans.Skip(pressed).Select(p => Typed(p.Plan)).ToList();
        if (mode == "gone")
        {
            Assert.Equal("\u0005", after[0]);
            Assert.Contains(after, a => a.Contains("the next message"));
            return;
        }
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
        Assert.Equal(mode == "unread" ? [] : ["\u0005"], after);
    }

    // Copilot review (#8962): a fenced reply's end-of-line look on a marked box is held to the request's fence, not just the
    // target guard, so a request that stops being current while the worker attaches types nothing.
    [Fact]
    public async Task A_fenced_reply_types_no_end_of_line_look_on_a_marked_box_once_it_stops_being_current()
    {
        await IdleClaudeLaneAsync();
        var frame = "journal envelope q1 " + new string('x', 84) + " " + new string('x', 30);
        var injects = 0;
        console.OnInject = plan =>
        {
            switch (Typed(plan))
            {
                case "\u0015": (console.Rows, console.Cursor) = (ClaudeCleared(), null); return;
                case "\u0005": console.NoCursor = true; return;
            }
            console.Rows = ClaudeIdle(frame[..(++injects == 1 ? 100 : 105)]);
        };
        console.Result = plan => injects < 2 || Withdrawing(plan) ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 5, SubmitWritten = false, EnterWritten = false };
        var service = Replier();
        var result = await HandOffAsync(service, ClaudeId, frame);
        Assert.Equal("composer-unverified", await result.ResumeHandoff!());
        var pressed = console.Plans.Count;
        (console.Result, console.NoCursor, console.Cursor, console.OnInject) = (null, false, new ScreenCell(2, 5), null);
        var current = true;
        console.Attached = () => current = false;
        var next = await service.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "the next message", StillCurrent = () => current }, Peer);
        Assert.NotEqual(AnswerOutcome.Delivered, next.Outcome);
        Assert.Empty(console.Plans.Skip(pressed));
    }

    // Copilot review (#8962): the end-of-line look is remembered across resumes, so a read that fails after it and a resume
    // that then finds a draft matching the handoff's start never erases that draft: it was typed after the host's words left.
    [Fact]
    public async Task A_resume_after_a_failed_read_past_the_end_of_line_look_leaves_a_matching_draft_alone()
    {
        await IdleClaudeLaneAsync();
        var frame = "journal envelope q1 " + new string('x', 84) + " " + new string('x', 30);
        var injects = 0;
        console.OnInject = plan =>
        {
            switch (Typed(plan))
            {
                case "\u0015": (console.Rows, console.Cursor) = (ClaudeCleared(), null); return;
                case "\u0005": console.FailReads = true; return;
            }
            console.Rows = ClaudeIdle(frame[..(++injects == 1 ? 100 : 105)]);
        };
        console.Result = plan => injects < 2 || Withdrawing(plan) ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 5, SubmitWritten = false, EnterWritten = false };
        var result = await HandOffAsync(Replier(), ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        (console.FailReads, console.Rows, console.Cursor) = (false, ClaudeIdle("journal"), new ScreenCell(9, 5));
        Assert.Equal("foreign-draft", await result.ResumeHandoff!());
        Assert.Equal(["\u0015", "\u0005"], console.Plans.Where(p => Withdrawing(p.Plan)).Select(p => Typed(p.Plan)));
        Assert.Equal("journal", console.Rows[5][2..].TrimEnd());
    }

    // Copilot review (#8962): after the end-of-line look the host's words are out, so anything the box shows then was typed
    // by someone else, even words that match the handoff's start: they are never pressed on.
    [Fact]
    public async Task A_draft_matching_the_handoff_typed_during_the_end_of_line_look_is_left_alone()
    {
        await IdleClaudeLaneAsync();
        var frame = "journal envelope q1 " + new string('x', 84) + " " + new string('x', 30);
        var injects = 0;
        console.OnInject = plan =>
        {
            switch (Typed(plan))
            {
                case "\u0015": (console.Rows, console.Cursor) = (ClaudeCleared(), null); return;
                case "\u0005": (console.Rows, console.Cursor) = (ClaudeIdle("journal"), new ScreenCell(9, 5)); return;
            }
            console.Rows = ClaudeIdle(frame[..(++injects == 1 ? 100 : 105)]);
        };
        console.Result = plan => injects < 2 || Withdrawing(plan) ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 5, SubmitWritten = false, EnterWritten = false };
        var result = await HandOffAsync(Replier(), ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Equal(["\u0015", "\u0005"], console.Plans.Where(p => Withdrawing(p.Plan)).Select(p => Typed(p.Plan)));
        Assert.Equal("foreign-draft", await result.ResumeHandoff!());
        Assert.Equal("journal", console.Rows[5][2..].TrimEnd());
    }

    // #8742 P1 (Q17): a Codex box is read back only within what its interrupted send wrote, as Claude's is: a person's matching
    // characters past that count are not the host's, so the real Clear key is never pressed; exactly that count comes out.
    // #8537 review: nor is a person's trailing non-ASCII space after it, which a Unicode trim would read as padding.
    // #10593 review (Q40): nor an ASCII one, which the row's padding trim hides; only the console's cursor shows it.
    [Theory]
    [InlineData("journal ", false)]
    [InlineData("journ", true)]
    [InlineData("journ ", false)]
    [InlineData("journ\u00A0", false)]
    [InlineData("journ\u3000", false)]
    public async Task A_stopped_Codex_lane_handoff_takes_out_only_what_its_interrupted_send_wrote(string shown, bool cleared)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = CodexIdle();
        var frame = "journal envelope q1 " + new string('x', 110);
        console.OnInject = plan => console.Rows = Withdrawing(plan) ? CodexIdle() : CodexIdle(shown);
        console.Result = plan => Withdrawing(plan) ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 5, SubmitWritten = false, EnterWritten = false };
        var result = await HandOffAsync(Replier(), CodexId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains(logged, l => l.Contains("stopped typing a lane handoff", StringComparison.Ordinal)
            && l.Contains(cleared ? "withdraw cleared" : "withdraw foreign-draft", StringComparison.Ordinal));
        Assert.Equal(cleared, console.Plans.Any(p => Clears(p.Plan)));
    }

    // #10593 review (Q40): "? for shortcuts" is not probed to hide whenever anything is typed, so a Codex box showing anything
    // but the placeholder it showed before the handoff (the handoff's words, or a person's) never counts as emptied, whatever
    // its footer says: the send is not offered again on top of it.
    [Theory]
    [InlineData("journ")]
    [InlineData("hello there")]
    public async Task A_stopped_Codex_lane_handoff_whose_box_still_shows_words_under_an_empty_footer_is_not_offered_again(string left)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = CodexIdle();
        var frame = "journal envelope q1 " + new string('x', 110);
        console.OnInject = plan => console.Rows = Withdrawing(plan) ? [.. CodexIdle(left)[..^1], CodexIdle()[^1]] : CodexIdle("journ");
        console.Result = plan => Withdrawing(plan) ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 5, SubmitWritten = false, EnterWritten = false };
        var result = await HandOffAsync(Replier(), CodexId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.DoesNotContain(logged, l => l.Contains("withdraw cleared", StringComparison.Ordinal));
        Assert.NotEqual(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
    }

    // #8527 review: an empty box after the host's press does not prove its press emptied it (a queued Enter, say, may have
    // sent the words): once the transcript has moved past the handoff's boundary nothing is pressed or offered again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stopped_lane_handoff_is_not_offered_again_once_the_transcript_moved(bool afterPress)
    {
        var frame = await IdleClaudeLaneAsync();
        var typed = "";
        console.OnInject = plan =>
        {
            if (Withdrawing(plan)) { typed = ""; console.Rows = ClaudeCleared(); if (afterPress) { Fixture.Append(claude, ClaudePrompt(frame[..20])); } return; }
            typed += Typed(plan);
            console.Rows = ClaudeIdle(typed[..^10]);
            if (!afterPress) { Fixture.Append(claude, ClaudePrompt("something else")); }
        };
        var result = await HandOffAsync(Replier(), ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        if (!afterPress) { Assert.DoesNotContain(console.Plans, p => Clears(p.Plan)); }
        Assert.DoesNotContain(logged, l => l.Contains("withdraw cleared", StringComparison.Ordinal));
        Assert.True(result.ResumeHandoff is null || await result.ResumeHandoff() != ReplyResult.ResumeCleared);
    }

    // #8527 P2: an injector that throws part way through a handoff may have left its words in the box, so they are marked.
    [Fact]
    public async Task A_lane_handoff_whose_injector_threw_part_way_marks_its_words()
    {
        var frame = await IdleClaudeLaneAsync();
        var typed = "";
        console.OnInject = plan => { typed += Typed(plan); console.Rows = ClaudeIdle(typed); };
        console.Result = plan => plan.Sends.Any(s => s.Submit != SubmitKey.None) ? throw new IOException("the worker went away") : null;
        var service = Replier();
        var result = await HandOffAsync(service, ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        console.Result = null;
        var next = await service.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
    }

    // #8504 P1 (MESSAGING R13): the Enter-only last send ending Interrupted after its Enter may have gone leaves an empty box
    // because Claude took the prompt; that is never "taken back out", so the send is not offered again as a duplicate.
    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task A_lane_handoff_whose_Enter_may_have_gone_is_never_withdrawn_or_offered_again(bool? submitted)
    {
        var frame = await IdleClaudeLaneAsync();
        var typed = "";
        console.OnInject = plan =>
        {
            typed += Typed(plan);
            if (plan.Sends.Any(s => s.Submit != SubmitKey.None)) { console.Rows = ClaudeIdle(); Fixture.Append(claude, ClaudePrompt(frame)); }
            else { console.Rows = ClaudeIdle(typed); }
        };
        console.Result = plan => plan.Sends.Any(s => s.Submit != SubmitKey.None)
            ? new InjectionResult(InjectionStatus.Interrupted, "the Enter attempt ended") { SubmitWritten = submitted, EnterWritten = submitted }
            : null;
        var result = await HandOffAsync(Replier(), ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.DoesNotContain(console.Plans, p => Clears(p.Plan));
        Assert.DoesNotContain(logged, l => l.Contains("withdraw cleared", StringComparison.Ordinal));
        Assert.True(result.ResumeHandoff is null || await result.ResumeHandoff() != ReplyResult.ResumeCleared);
    }

    // #8504 P1: a person pressed Enter on the fragment as the proof failed, so the box is empty on the first look. The host
    // pressed nothing, so the empty box proves nothing was taken back out: the send is not offered again.
    [Fact]
    public async Task A_stopped_lane_handoff_whose_fragment_a_person_sent_is_not_offered_again()
    {
        var frame = await IdleClaudeLaneAsync();
        console.OnInject = plan => { console.Rows = ClaudeIdle(); Fixture.Append(claude, ClaudePrompt(Typed(plan))); };
        var result = await HandOffAsync(Replier(), ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Single(console.Plans);
        Assert.Contains(logged, l => l.Contains("stopped typing a lane handoff", StringComparison.Ordinal) && l.Contains("withdraw emptied-unpressed", StringComparison.Ordinal));
        Assert.True(result.ResumeHandoff is null || await result.ResumeHandoff() != ReplyResult.ResumeCleared);
    }

    // #8504 review: a stopped Claude handoff as a lane sends it.
    async Task<ReplyRequest> HandoffAsync()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = ClaudeIdle();
        var frame = "journal envelope q1 " + new string('x', 110);
        return new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = frame, RequireIdle = true, RequireEmptyBox = true,
            StillCurrent = () => true, HandoffText = () => frame };
    }

    // #8504 review: only what the host proved it typed is its own, read back exactly: a person's continuation matching words
    // not yet typed, or a space put inside the typed ones, is a foreign draft and is never cleared.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stopped_lane_handoff_clears_only_the_words_it_typed_read_back_exactly(bool append)
    {
        var request = await HandoffAsync();
        console.OnInject = plan => console.Rows = ClaudeIdle(append ? Typed(plan) + "xxxxx" : Typed(plan).Replace("journal ", "journal  "));
        Assert.Equal(AnswerOutcome.Unconfirmed, (await Replier().ReplyAsync(request, Peer)).Outcome);
        Assert.Single(console.Plans);
        Assert.Contains(logged, l => l.Contains("withdraw foreign-draft", StringComparison.Ordinal));
    }

    // #8504 review: a clear the host pressed counts however its readback went: after a failed look, and after the last of
    // its rounds, the emptied box is still its own clear, so the send is offered again, not taken for a person's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stopped_lane_handoff_keeps_the_proof_of_its_own_clear(bool lastRound)
    {
        var request = await HandoffAsync();
        var clears = 0;
        console.OnInject = plan =>
        {
            if (!Withdrawing(plan)) { console.Rows = ClaudeIdle(Typed(plan)[..^10]); return; }
            if (Clears(plan) && ++clears == (lastRound ? 16 : 1)) { console.Rows = ClaudeCleared(); console.FailReads = !lastRound; }
        };
        var result = await Replier().ReplyAsync(request, Peer);
        console.FailReads = false;
        Assert.Equal(lastRound ? 16 : 1, clears);
        Assert.Equal(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
    }

    // #8504 review: an Enter attempt that typed nothing sent no key, so the words typed before it are taken back out.
    [Fact]
    public async Task A_lane_handoff_whose_Enter_typed_nothing_takes_its_words_back_out()
    {
        var request = await HandoffAsync();
        var typed = "";
        console.OnInject = plan => { typed = Withdrawing(plan) ? "" : typed + Typed(plan); console.Rows = Withdrawing(plan) ? ClaudeCleared() : ClaudeIdle(typed); };
        console.Result = plan => plan.Sends.Any(s => s.Submit != SubmitKey.None) ? new InjectionResult(InjectionStatus.NothingTyped, "the worker did not start") : null;
        await Replier().ReplyAsync(request, Peer);
        Assert.Contains(logged, l => l.Contains("withdraw cleared", StringComparison.Ordinal));
        Assert.Equal("", typed);
    }

    // #8504 review: a person sent the fragment and called it back into the box: the transcript moved past where the handoff
    // began, so nothing is cleared and the send is never offered again.
    [Fact]
    public async Task A_stopped_lane_handoff_whose_transcript_moved_is_never_cleared_or_offered_again()
    {
        var request = await HandoffAsync();
        console.OnInject = plan => { Fixture.Append(claude, ClaudePrompt(Typed(plan))); console.Rows = ClaudeIdle(Typed(plan)[..^10]); };
        var result = await Replier().ReplyAsync(request, Peer);
        Assert.DoesNotContain(console.Plans, p => Clears(p.Plan));
        Assert.True(result.ResumeHandoff is null || await result.ResumeHandoff() != ReplyResult.ResumeCleared);
    }

    // #8504 item 3: a person who begins typing into the empty box between the handoff's two looks gets nothing typed on
    // the end of their words; nothing is reserved, and the lane keeps the mail queued (Busy).
    [Theory]
    [InlineData(ClaudeId)]
    [InlineData(CodexId)]
    public async Task A_lane_handoff_types_nothing_when_someone_begins_typing_between_its_two_looks(string id)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        List<string> Shows(string typed) => id == ClaudeId ? ClaudeIdle(typed) : CodexIdle(typed.Length == 0 ? null : typed);
        console.Rows = Shows("");
        console.AfterRead = _ => { console.Rows = Shows("why aren't"); console.AfterRead = null; };
        var frame = "journal envelope q1 " + new string('x', 110);
        var reserved = false;
        var result = await Replier().ReplyAsync(new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = frame,
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => { reserved = true; return frame; } }, Peer);
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Equal(ReplyRefusal.Busy, result.Refusal);
        Assert.Equal(ReplyKeyDisposition.NoKeysSent, result.KeyDisposition);
        Assert.False(reserved);
        Assert.Empty(console.Plans);
        Assert.Contains(logged, l => l.Contains("changed between two looks (check=typed)", StringComparison.Ordinal));
    }

    // #8537 review (CCR r4987201999): the quiet look's wait and second read can outlast the lane's screen evidence, which the
    // fence would then read as stale on every retry; the evidence is refreshed after the look, before the fence is checked.
    [Theory]
    [InlineData(ClaudeId)]
    [InlineData(CodexId)]
    public async Task A_lane_handoff_refreshes_its_screen_evidence_after_the_quiet_look(string id)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = id == ClaudeId ? ClaudeIdle() : CodexIdle(null);
        var refreshed = clock.GetTimestamp();
        var reserved = false;
        var result = await Replier().ReplyAsync(new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = "journal envelope q1 short",
            RequireIdle = true, RequireEmptyBox = true,
            RefreshStillCurrent = () => { refreshed = clock.GetTimestamp(); return Task.CompletedTask; },
            StillCurrent = () => clock.GetElapsedTime(refreshed) < TimeSpan.FromMilliseconds(500),
            HandoffText = () => { reserved = true; return "journal envelope q1 short"; } }, Peer);
        Assert.True(reserved, $"{result.Outcome}: {result.Reason}");
        Assert.NotEmpty(console.Plans);
    }

    // #8527 review (GsvUR): a box still holding the typed words that the host may not press on (Codex, or a Claude whose
    // fence moved) is read against the transcript first: once that moved past the boundary, the words may have been sent,
    // so the send is never offered again, rather than parked as unverified.
    [Theory]
    [InlineData(CodexId, false)]
    [InlineData(ClaudeId, true)]
    public async Task A_stopped_lane_handoff_it_may_not_press_whose_transcript_moved_is_never_offered_again(string id, bool fenced)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = id == ClaudeId ? ClaudeIdle() : CodexIdle();
        var frame = "journal envelope q1 " + new string('x', 110);
        var current = true;
        console.OnInject = plan =>
        {
            Fixture.Append(id == ClaudeId ? claude : rollout, id == ClaudeId ? ClaudePrompt(Typed(plan)) : CodexPrompt(Typed(plan)));
            console.Rows = id == ClaudeId ? ClaudeIdle(Typed(plan)[..^10]) : CodexIdle(Typed(plan)[..^10]);
            current = !fenced;
        };
        var result = await Replier().ReplyAsync(new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = frame,
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => current, HandoffText = () => frame }, Peer);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.DoesNotContain(console.Plans, p => Clears(p.Plan));
        Assert.Contains(logged, l => l.Contains("withdraw transcript-advanced", StringComparison.Ordinal));
        Assert.Null(result.ResumeHandoff);
    }

    // #6158 F1: a Claude or Codex lane handoff reads the box's geometry too, so the batch trims to it and a summary can ride.
    [Theory]
    [InlineData(ClaudeId)]
    [InlineData(CodexId)]
    public async Task A_lane_handoff_gives_the_lane_its_read_composer_fit_before_reserving(string id)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = id == ClaudeId ? ClaudeIdle() : CodexIdle();
        Func<string, bool>? fit = null; var reserved = 0;
        await Replier().ReplyAsync(new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = "next", RequireIdle = true,
            RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => { Assert.NotNull(fit); reserved++; return "next"; },
            LimitHandoff = fits => { fit = fits; return false; } }, Peer);
        Assert.Equal(1, reserved); Assert.NotNull(fit);
        Assert.True(fit("next")); Assert.False(fit(new string('x', 200)));
    }
    // MSGREL-4B (owner Q2, Dec 6): the Copilot own-Enter rule for Claude and Codex lane handoffs.
    [Theory]
    [InlineData(ClaudeId, "own")]
    [InlineData(CodexId, "own")]
    [InlineData(ClaudeId, "nbsp")]
    [InlineData(ClaudeId, "foreign")]
    [InlineData(CodexId, "foreign")]
    [InlineData(ClaudeId, "recorded")]
    [InlineData(CodexId, "recorded")]
    [InlineData(ClaudeId, "revoked")]
    [InlineData(CodexId, "revoked")]
    [InlineData(ClaudeId, "wrapped")]
    [InlineData(CodexId, "wrapped")]
    [InlineData(ClaudeId, "dialog")]
    [InlineData(CodexId, "dialog")]
    [InlineData(ClaudeId, "empty")]
    [InlineData(CodexId, "empty")]
    [InlineData(ClaudeId, "advanced")]
    [InlineData(CodexId, "advanced")]
    // #5993: what changes while the worker starts and attaches, after Proceed and before the Enter, stops it too.
    [InlineData(ClaudeId, "late-revoked")]
    [InlineData(CodexId, "late-revoked")]
    [InlineData(ClaudeId, "late-recorded")]
    [InlineData(CodexId, "late-recorded")]
    [InlineData(ClaudeId, "late-uncertain")]
    [InlineData(CodexId, "late-uncertain")]
    public async Task An_unrecorded_lane_handoff_presses_one_fenced_Enter_only_on_its_own_exact_words(string id, string mode)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = id == ClaudeId ? ClaudeIdle() : CodexIdle();
        var words = "short reserved words";
        var current = true;
        var gate = new DeliveryGate();
        List<string> Shows(string typed) => id == ClaudeId ? ClaudeIdle(typed) : CodexIdle(typed);
        console.OnInject = plan =>
        {
            console.Rows = Shows(Typed(console.Plans[0].Plan));
            if (mode == "advanced" && plan.Sends.Any(s => s.Submit != SubmitKey.None))
            { Fixture.Append(id == ClaudeId ? claude : rollout, id == ClaudeId ? Claude.Assistant(second++, "end_turn", Claude.Text("Noted.")) : Codex.Event(new { type = "task_complete" }, second++)); }
        };
        var request = new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = words,
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => current, HandoffText = () => words };
        var service = Replier(gate);
        var result = await service.ReplyAsync(request, Peer);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        int Enters() => console.Plans.SelectMany(p => p.Plan.Sends).Count(s => s.Submit != SubmitKey.None);
        Assert.Equal(1, Enters());
        if (mode == "advanced") { Assert.Null(result.ResumeHandoff); return; }
        Assert.NotNull(result.ResumeHandoff);
        switch (mode)
        {
            case "nbsp": console.Rows[5] = "❯\u00A0" + words; break;
            case "foreign": console.Rows = Shows("someone else's words"); break;
            case "recorded": Fixture.Append(id == ClaudeId ? claude : rollout, id == ClaudeId ? ClaudePrompt(words) : CodexPrompt(words)); break;
            case "revoked": current = false; break;
            case "wrapped":
                console.Rows = Shows("short reserved");
                console.Rows.Insert(id == ClaudeId ? 6 : 5, "words");
                break;
            case "dialog": console.Rows = id == ClaudeId ? ClaudePermission() : CodexApproval(); break;
            case "empty": console.Rows = Shows(id == ClaudeId ? "" : null!); break;
            case "late-revoked": console.Attached = () => current = false; break;
            case "late-recorded": console.Attached = () => Fixture.Append(id == ClaudeId ? claude : rollout, id == ClaudeId ? ClaudePrompt(words) : CodexPrompt(words)); break;
            case "late-uncertain": console.Attached = () => gate.MarkWorkerUncertain(null); break;
            case "own": console.OnInject = _ => Fixture.Append(id == ClaudeId ? claude : rollout, id == ClaudeId ? ClaudePrompt(words) : CodexPrompt(words)); break;
        }
        var reason = await result.ResumeHandoff!();
        var own = mode is "own" or "nbsp";
        // #4791 item 4: an own Enter the agent records ("own") delivers; one it does not ("nbsp") keeps the lane parked.
        Assert.Equal(mode == "empty" ? null : mode == "foreign" ? "foreign-draft" : mode == "own" ? ReplyResult.ResumeDelivered : "composer-unverified", reason);
        Assert.Equal(own ? 2 : 1, Enters());
        Assert.Equal(own ? 1 : 0, logged.Count(line => line.Contains("lane recovered", StringComparison.Ordinal)));
        if (own) { Assert.Equal(0, console.Plans[^1].Plan.Sends.Single().EnterDelayMs); }
        // At most once per attempt: a second resume, even with the words still there, presses nothing.
        console.Rows = Shows(words);
        Assert.Equal(mode == "foreign" ? "foreign-draft" : "composer-unverified", await result.ResumeHandoff!());
        Assert.Equal(own ? 2 : 1, Enters());
    }
    [Theory]
    [InlineData(ClaudeId, "authority", true)]
    [InlineData(CodexId, "authority", true)]
    [InlineData(ClaudeId, "generation", true)]
    [InlineData(CodexId, "generation", true)]
    [InlineData(ClaudeId, "dialog", true)]
    [InlineData(CodexId, "dialog", true)]
    [InlineData(ClaudeId, "turn", true)]
    [InlineData(CodexId, "turn", true)]
    [InlineData(ClaudeId, "late-dialog", true)]
    [InlineData(CodexId, "late-dialog", true)]
    [InlineData(ClaudeId, "draft")]
    [InlineData(CodexId, "draft")]
    [InlineData(ClaudeId, "authority")]
    [InlineData(CodexId, "authority")]
    [InlineData(ClaudeId, "generation")]
    [InlineData(CodexId, "generation")]
    [InlineData(ClaudeId, "turn")]
    [InlineData(CodexId, "turn")]
    public async Task A_lane_handoff_rechecks_safety_before_and_after_typing(string id, string change, bool afterTyping = false)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = id == ClaudeId ? ClaudeIdle(change == "draft" ? "private draft" : "") : CodexIdle(change == "draft" ? "private draft" : null);
        var current = true; var reserved = 0;
        void Change()
        {
            if (change == "authority") { current = false; }
            if (change == "generation") { f.Processes.Run(id == ClaudeId ? AgentKind.Claude : AgentKind.Codex, id == ClaudeId ? 300 : 400, startedAt: Fixture.T0.AddHours(1)); }
            if (change == "dialog") { console.Rows = id == ClaudeId ? ClaudePermission() : CodexApproval(); }
            if (change == "late-dialog") { console.BeforeInject = () => console.Rows[^1] = "Enter to confirm · esc to cancel"; }
            if (change == "turn")
            {
                Fixture.Append(id == ClaudeId ? claude : rollout, id == ClaudeId ? Claude.User("new turn", second++) : Codex.Event(new { type = "task_started" }, second++));
                source.RefreshAsync().GetAwaiter().GetResult();
            }
        }
        console.AfterRead = _ => { if (!afterTyping && change is "authority" or "generation") { Change(); } };
        console.OnInject = plan => { console.Rows = id == ClaudeId ? ClaudeIdle(Typed(plan)) : CodexIdle(Typed(plan)); Change(); };
        var request = new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString(), Text = "next turn",
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => current, HandoffText = () =>
            {
                reserved++;
                if (!afterTyping && change == "turn") { Change(); }
                return new string('x', 110);
            } };
        var service = Replier();
        var result = await service.ReplyAsync(request, Peer);
        Assert.NotEqual(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(afterTyping ? ReplyKeyDisposition.MayHaveBeenSent : ReplyKeyDisposition.NoKeysSent, result.KeyDisposition);
        Assert.Equal(afterTyping || change == "turn" ? 1 : 0, reserved);
        if (!afterTyping) { Assert.Empty(console.Plans); return; }
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.All(Assert.Single(console.Plans).Plan.Sends, send => Assert.Equal(SubmitKey.None, send.Submit));
        Assert.Equal(id == ClaudeId ? 100 : 110, Typed(console.Plans[0].Plan).Length);
        Assert.Equal(result, await service.ReplyAsync(request, Peer));
        Assert.Single(console.Plans);
    }

    // #8812 review: a long fenced Claude reply asks its fence before each chunk by the bound process's own pid, start time and agent,
    // never by listing every process; one changed as the second chunk's worker attaches still stops that chunk and the Enter.
    [Theory]
    [InlineData("none")]
    [InlineData("generation")]
    [InlineData("provider")]
    [InlineData("gone")]
    public async Task A_fenced_Claude_reply_checks_its_own_process_by_pid_before_each_chunk(string change)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = ClaudeIdle();
        var (inside, scans, attaches) = (false, 0, 0);
        void Injecting() => inside = true;
        f.Processes.Queried = _ => { if (inside) { scans++; } };
        console.BeforeInject = Injecting;
        console.Attached = () =>
        {
            if (++attaches != 2) { return; }
            if (change == "generation") { f.Processes.Run(AgentKind.Claude, 300, startedAt: Fixture.T0.AddHours(1)); }
            if (change is "provider" or "gone") { f.Processes.Exit(AgentKind.Claude, 300); }
            if (change == "provider") { f.Processes.Run(AgentKind.Codex, 300); }
        };
        console.OnInject = _ =>
        {
            (inside, console.BeforeInject) = (false, Injecting);
            console.Rows = ClaudeIdle(string.Concat(console.Plans.Select(p => Typed(p.Plan))));
        };
        var request = new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "next turn",
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => new string('x', 110) };

        var result = await Replier().ReplyAsync(request, Peer);

        Assert.Equal(0, scans);
        Assert.True(f.Processes.Lookups >= 2 * attaches, $"{f.Processes.Lookups} lookups for {attaches} sends");
        if (change == "none") { Assert.Equal(3, console.Plans.Count); return; }
        Assert.Single(console.Plans);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        // A lane handoff stopped part way is withdrawn (#8504) and says so.
        Assert.Contains("no longer proves the reserved text", result.Reason);
    }

    // #8812 review: a Final that throws in a later chunk's worker, once an earlier chunk went, is no "stopped before typing";
    // thrown for the first chunk nothing went, and the receipt still says so.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_fenced_Claude_reply_whose_final_check_throws_after_a_chunk_went_never_says_it_stopped_before_typing(bool first)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = ClaudeIdle();
        var failing = false;
        console.Attached = () => failing |= first || console.Plans.Count == 1;
        console.OnInject = _ => console.Rows = ClaudeIdle(string.Concat(console.Plans.Select(p => Typed(p.Plan))));
        var request = new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "next turn",
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => failing ? throw new InvalidOperationException("fence down") : true,
            HandoffText = () => new string('x', 110) };

        var service = Replier();
        var result = await service.ReplyAsync(request, Peer);

        Assert.Equal(first ? 0 : 1, console.Plans.Count);
        if (first) { Assert.Contains("the final check failed", result.Reason); Assert.Contains("stopped before typing", result.Reason); return; }
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.DoesNotContain("stopped before typing", result.Reason);
        // A lane handoff stopped part way is withdrawn (#8504) under the same throwing fence, so its reason is only never "nothing went".
        Assert.DoesNotContain("nothing was typed", result.Reason);
        // #8812 review: the throwing check refuses the take-back as any failed fence does, so the words left are marked and the
        // take-back is kept to retry; no later direct reply is typed on the end of them.
        Assert.NotNull(result.ResumeHandoff);
        failing = false;
        var next = await service.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
        Assert.Single(console.Plans);
    }

    // #8812 review: a fenced direct Claude reply the worker stopped part way leaves its words marked, so a later ordinary reply
    // is refused rather than typed on the end of them and submitted with them.
    [Fact]
    public async Task A_fenced_direct_Claude_reply_stopped_part_way_leaves_its_words_marked()
    {
        console.Rows = ClaudeIdle();
        console.OnInject = plan => console.Rows = ClaudeIdle(Typed(plan)[..5]);
        console.Result = _ => new InjectionResult(InjectionStatus.Interrupted, "the fence stopped the keys") { TextWritten = 5 };
        var service = Replier();

        var result = await service.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "a fenced reply", StillCurrent = () => true }, Peer);

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        console.Result = null;
        var next = await service.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
        Assert.Single(console.Plans);
    }

    // #8812 review: a direct reply (no handoff) stopped by a throwing check after its image was pasted: keys went, so the receipt
    // is Unconfirmed and never says nothing was sent.
    [Fact]
    public async Task A_fenced_direct_reply_stopped_after_its_image_was_pasted_never_says_no_keys_went()
    {
        console.Rows = CodexIdle();
        var shot = Upload(Png(200), "a.png");
        CodexTakesImages();
        var failing = false;
        console.Attached = () => failing |= console.Plans.Count == 1;

        var result = await Replier().ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "What changed?",
            StillCurrent = () => failing ? throw new InvalidOperationException("fence down") : true, Attachments = [new AttachmentRef { Id = shot }] }, Peer);

        Assert.Single(console.Plans);
        Assert.Equal((AnswerOutcome.Unconfirmed, ReplyKeyDisposition.MayHaveBeenSent), (result.Outcome, result.KeyDisposition));
        Assert.Contains("part of the reply may have reached the session", result.Reason);
        Assert.DoesNotContain("stopped before typing", result.Reason);
        Assert.DoesNotContain("nothing was typed", result.Reason);
    }
    [Fact]
    public async Task A_Codex_reply_is_typed_into_its_empty_input_box_and_delivered_once_its_rollout_records_the_same_words()
    {
        console.Rows = CodexIdle();
        console.OnInject = plan => Fixture.Append(rollout, CodexPrompt(Typed(plan)));

        Assert.Equal(new ReplyResult(AnswerOutcome.Delivered), await ReplyAsync(CodexId, "Now run\nthe tests."));
        var (pid, plan) = Assert.Single(console.Plans);
        Assert.Equal(400, pid);
        var send = Assert.Single(plan.Sends);
        Assert.Equal(("Now run the tests.", true), (send.Text, send.Enter));
        Assert.Equal([4, 5, 6, 7], send.Expect!.Select(r => r.Row));
    }

    [Fact]
    public async Task An_older_Codex_that_records_a_user_message_event_confirms_a_reply_the_same_way()
    {
        console.Rows = CodexIdle();
        console.OnInject = plan => Fixture.Append(rollout, Codex.Event(new { type = "user_message", message = Typed(plan) }, second++));

        Assert.Equal(AnswerOutcome.Delivered, (await ReplyAsync(CodexId, "hello")).Outcome);
    }

    [Fact]
    public async Task A_Codex_reply_its_rollout_records_differently_or_not_at_all_is_unconfirmed()
    {
        submitPatience = TimeSpan.Zero;
        console.Rows = CodexIdle();
        console.OnInject = _ => Fixture.Append(rollout, CodexPrompt("something else"));
        Assert.Contains("recorded a different message", (await ReplyAsync(CodexId, "hello")).Reason);

        console.OnInject = null;
        Assert.Contains("did not record the reply", (await ReplyAsync(CodexId, "hello")).Reason);
    }

    [Fact]
    public async Task A_Codex_reply_whose_Enter_became_a_new_line_gets_Enter_again()
    {
        console.Rows = CodexIdle();
        console.OnInject = plan =>
        {
            if (plan.Sends is [{ Text: "", Enter: true }]) { Fixture.Append(rollout, CodexPrompt("Run the long command please")); }
            else { console.Rows = [.. CodexIdle("Run the long command").Take(5), "  please", "", "", "  GPT-6.1-Sol default · ~\\repo · Fix it"]; }
        };

        Assert.Equal(AnswerOutcome.Delivered, (await ReplyAsync(CodexId, "Run the long command please")).Outcome);
        Assert.Equal(2, console.Plans.Count);
        Assert.Equal([4, 5], console.Plans[1].Plan.Sends.Single().Expect!.Select(r => r.Row));
    }

    [Fact]
    public async Task A_Codex_reply_is_refused_with_nothing_typed_while_an_approval_holds_its_screen()
    {
        console.Rows = CodexApproval();

        var result = await ReplyAsync(CodexId, "y");

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Contains("input box is not on its screen", result.Reason);
        Assert.Empty(console.Plans);
    }

    // Plays Codex taking pasted image paths: the box shows "[Image #n]" for each, and the reply
    // is recorded with them, as `record` says, when Enter goes.
    void CodexTakesImages(Func<string, IReadOnlyList<string>, string>? record = null, bool asImages = true)
    {
        var pasted = new List<string>();
        console.OnInject = plan =>
        {
            var send = plan.Sends.Single();
            if (!send.Enter)
            {
                pasted.Add(send.Text);
                console.Rows = CodexIdle(asImages ? string.Concat(pasted.Select((_, i) => $"[Image #{i + 1}]")) : string.Join(' ', pasted));
                return;
            }
            var text = string.Concat(pasted.Select((_, i) => $"[Image #{i + 1}]")) + send.Text;
            Fixture.Append(rollout, record?.Invoke(text, pasted) ?? CodexPrompt(text, [.. pasted]));
        };
    }

    [Fact]
    public async Task A_Codex_reply_with_images_pastes_each_path_once_the_box_shows_the_ones_before_and_is_delivered_once_Codex_records_them_attached()
    {
        console.Rows = CodexIdle();
        var a = Upload(Png(200), "a.png");
        var b = Upload(Png(200), "b.png");
        CodexTakesImages();

        var result = await ReplyAsync(CodexId, "What changed?", a, b);
        Assert.Equal(new ReplyResult(AnswerOutcome.Delivered), result);
        Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(result, ProtocolJson.Options).TryGetProperty("attachments", out _));
        var sends = console.Plans.Select(p => p.Plan.Sends.Single()).ToList();
        Assert.Equal(3, sends.Count);
        Assert.All(sends.Take(2), s => Assert.Matches(@"^\S+-[ab]\.png$", s.Text));
        Assert.Equal((" What changed?", true), (sends[2].Text, sends[2].Enter));
        // Each held to the box as the sends before it left it.
        Assert.Equal("› [Image #1]", sends[1].Expect![0].Text);
        Assert.Equal("› [Image #1][Image #2]", sends[2].Expect![0].Text);
    }

    [Fact]
    public async Task A_large_image_held_on_disk_rather_than_in_memory_goes_to_Codex_like_any_other()
    {
        console.Rows = CodexIdle();
        CodexTakesImages();

        var large = Upload(Png(AttachmentLimits.Bytes + 50_000), "large.png", direct: true);

        Assert.Equal(AnswerOutcome.Delivered, (await ReplyAsync(CodexId, "see", large)).Outcome);
    }

    [Fact]
    public async Task A_Codex_image_path_its_box_shows_as_words_stops_the_reply_there_unconfirmed()
    {
        console.Rows = CodexIdle();
        CodexTakesImages(asImages: false);

        var result = await ReplyAsync(CodexId, "see", Upload(Png(100)));

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains("did not take an attachment as an image", result.Reason);
        Assert.DoesNotContain("at the machine", result.Reason);
        Assert.Single(console.Plans);
    }

    [Fact]
    public async Task A_Codex_reply_whose_image_Codex_did_not_attach_is_unconfirmed()
    {
        console.Rows = CodexIdle();
        CodexTakesImages(record: (text, _) => CodexPrompt(text));

        var result = await ReplyAsync(CodexId, "see", Upload(Png(100)));

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains("did not attach every image", result.Reason);
        Assert.DoesNotContain("at the machine", result.Reason);
    }

    [Fact]
    public async Task A_Codex_reply_whose_own_words_hold_an_image_marker_is_still_confirmed()
    {
        console.Rows = CodexIdle();
        console.OnInject = plan => Fixture.Append(rollout, CodexPrompt(Typed(plan)));

        Assert.Equal(AnswerOutcome.Delivered, (await ReplyAsync(CodexId, "[Image #1] is the wrong one")).Outcome);
    }

    [Fact]
    public async Task A_screen_that_cannot_be_read_part_way_through_a_Codex_image_reply_leaves_it_unconfirmed_and_its_files_staged()
    {
        console.Rows = CodexIdle();
        console.OnInject = _ => console.FailReads = true;

        var result = await ReplyAsync(CodexId, "see", Upload(Png(100)), Upload(Png(100)));

        // #995, #802: what went wrong is in the host's log, never in the reason.
        Assert.Equal(new ReplyResult(AnswerOutcome.Unconfirmed, "the machine couldn't deliver it"), result);
        Assert.Contains(logged, l => l.Contains("part way through a reply", StringComparison.Ordinal) && l.Contains("the console went away", StringComparison.Ordinal));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(f.Root, "profile", "attachments")).Length);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public async Task Codex_is_sent_images_only_and_a_reply_with_another_file_is_refused_keeping_the_file_for_another_try()
    {
        console.Rows = CodexIdle();
        var notes = Upload("# plan\n"u8.ToArray(), "plan.md");

        var result = await ReplyAsync(CodexId, "read this", notes);

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Contains("Codex takes only images", result.Reason);
        Assert.Empty(console.Plans);
        Assert.Equal(1, store.Count);
    }

    // #8710: a lite caller reads attachmentFailed from the flag, never from the reason's words.
    [Fact]
    public async Task A_Codex_handoff_with_attachments_is_refused_as_an_attachment_failure()
    {
        console.Rows = CodexIdle();
        var result = await Replier().ReplyAsync(new ReplyRequest
        {
            Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "see", StillCurrent = () => true, HandoffText = () => "see",
            Attachments = [new AttachmentRef { Id = Upload(Png(100)) }],
        }, Peer);

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.True(result.AttachmentFailed);
        Assert.Empty(console.Plans);
    }

    // An attachment id no upload ever had: Claim itself fails, and a Claude target has no other file check to refuse it first.
    [Fact]
    public async Task A_claim_failure_is_an_attachment_failure()
    {
        console.Rows = ClaudeIdle();

        var result = await ReplyAsync(ClaudeId, "read this", Guid.NewGuid().ToString());

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.True(result.AttachmentFailed);
        Assert.Empty(console.Plans);
    }

    [Fact]
    public async Task A_staging_failure_is_an_attachment_failure()
    {
        console.Rows = ClaudeIdle();
        store.Dispose();
        // A file where the staging folder should be: a spaced folder now stages by its short name (#1015).
        File.WriteAllText(Path.Combine(f.Root, "blocker"), "");
        store = new AttachmentStore(new AttachmentOptions { StagingRoot = Path.Combine(f.Root, "blocker", "attachments") }, sweep: false);

        var result = await ReplyAsync(ClaudeId, "see", Upload(Png(100)));

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.True(result.AttachmentFailed);
        Assert.Empty(console.Plans);
    }

    [Fact]
    public async Task A_refusal_unrelated_to_attachments_is_not_an_attachment_failure()
    {
        console.Rows = CodexIdle();
        var result = await Replier().ReplyAsync(new ReplyRequest
        { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "next turn", QueueSubmit = true }, Peer);

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.False(result.AttachmentFailed);
    }

    // ---- helpers ----

    string Upload(byte[] bytes, string name = "shot.png", bool direct = false)
    {
        var id = Guid.NewGuid().ToString();
        store.Start(Peer, new AttachmentStart { Attachment = id, Name = name, Size = bytes.Length, Sha256 = Attachments.Base64Url(SHA256.HashData(bytes)) }, direct);
        for (var at = 0; at < bytes.Length; at += AttachmentLimits.Chunk)
        {
            var n = Math.Min(AttachmentLimits.Chunk, bytes.Length - at);
            store.Chunk(Peer, new AttachmentChunk { Attachment = id, Offset = at, Data = Convert.ToBase64String(bytes, at, n) });
        }
        return id;
    }

    static byte[] Png(int size)
    {
        var bytes = new byte[size];
        Random.Shared.NextBytes(bytes);
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        return bytes;
    }

    sealed class Probe : IAgentHaBridgeProbe
    {
        public string? Active() => null;
    }

    sealed class NoGuard : ITargetGuard
    {
        public string? Refuse(int processId) => null;
    }

    // A console as the injector sees one: its visible rows, and a plan whose first send is held
    // to rows that no longer read so types nothing, as the worker does.
    sealed class Screen : IConsoleInjector
    {
        public volatile List<string> Rows = [];
        public readonly List<(int Pid, KeyPlan Plan)> Plans = [];
        public readonly List<KeyPlan> Typed = [];
        public Action<KeyPlan>? OnInject;
        public Action? BeforeInject;
        // Runs once Proceed has passed, while the worker starts and attaches; Final is asked after it (#5993).
        public Action? Attached;

        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            BeforeInject?.Invoke();
            BeforeInject = null;
            // As the real injector: a fence that fails stops the keys before any are typed.
            if (plan.Proceed?.Invoke() is { } stop) { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, $"stopped before typing: {stop}")); }
            Attached?.Invoke();
            // As the worker injector: a Final that throws is a refusal, "the final check failed".
            string? why;
            try { why = plan.Final?.Invoke(); }
            catch (InvalidOperationException) { why = "the final check failed"; }
            if (why is not null) { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, $"stopped before typing: {why}")); }
            var rows = Rows;
            var cursor = At(rows);
            if (plan.Sends[0].Expect is { } expect && expect.Any(e => e.Row >= rows.Count || Worker.Read(rows[e.Row]) != Worker.Read(e.Text)) ||
                plan.Sends[0].Checks?.Any(check => !check.Passes(rows, cursor)) == true)
            {
                return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, WorkerInjector.ScreenChanged));
            }
            lock (Plans) { Plans.Add((processId, plan)); Typed.Add(plan); }
            OnInject?.Invoke(plan);
            return Task.FromResult(Result?.Invoke(plan) ?? new InjectionResult(InjectionStatus.Typed, "ok"));
        }

        // What the worker reports for a plan it ran, when not plain Typed (an Enter that ended uncertain, say).
        public Func<KeyPlan, InjectionResult?>? Result;

        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        {
            if (FailReads) { throw new IOException("the console went away"); }
            var rows = Rows;
            AfterRead?.Invoke(rows);
            return Task.FromResult(new ConsoleScreen([.. rows.Select(Worker.Read)], null) { Cursor = At(rows) });
        }

        // The one cursor both a read and the worker's checks at the keys see, as the worker reads it with the rows.
        ScreenCell? At(List<string> rows) => Cursor ?? (NoCursor ? null : ClaudeCaret(rows) ?? CodexCaret(rows));

        // The console cursor the worker reports with the rows; none by default, as a host before #8003.
        public ScreenCell? Cursor;

        // What the agent does once it has been looked at, with what was seen.
        public Action<List<string>>? AfterRead;

        public volatile bool FailReads;

        // The console's cursor, as Claude leaves it: just past the last character drawn in a box with words in it, padding included.
        public volatile bool NoCursor;

        static ScreenCell? ClaudeCaret(List<string> rows)
        {
            var bottom = rows.FindLastIndex(IsRule);
            var top = bottom < 1 ? -1 : rows.FindLastIndex(bottom - 1, IsRule);
            if (top < 0 || bottom - top < 2 || !rows[top + 1].StartsWith('>') || rows[top + 1].Length < 2) { return null; }
            // Claude's own hint and placeholder are not typed words: those screens keep the caret unknown, as they were drawn.
            return rows[top + 1][2..] is "Press up to edit queued messages" or ['T', 'r', 'y', ' ', '"', ..] ? null : new ScreenCell(rows[bottom - 1].Length, bottom - 1);
            static bool IsRule(string row) => row.Length >= 10 && row.All(c => c == '─');
        }

        // Codex's, as it draws its own: on the placeholder's first cell, or just past a typed row's last character, padding included.
        static ScreenCell? CodexCaret(List<string> rows) => rows.FindLastIndex(r => r.StartsWith("› ", StringComparison.Ordinal)) is var at and >= 0
            ? new ScreenCell(rows[at] == "› Ask Codex to do anything" ? 2 : rows[at].Length, at) : null;
    }
}
