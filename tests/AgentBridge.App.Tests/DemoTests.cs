using System.Threading.Channels;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// The demo host the app runs with --demo: every example session reaches the window's view
// model, and it answers as a cooperative host would.
[Trait("Category", "Network")]
public sealed class DemoTests
{
    [Fact]
    public async Task The_demo_shows_every_example_session_and_takes_an_answer()
    {
        await using var demo = DemoHost.Start();
        await using var connection = new HostConnection(ct => LocalClient.ConnectAsync(demo.Endpoint, TimeSpan.FromSeconds(1), ct), new LockedDispatcher()) { RetryDelay = TimeSpan.FromMilliseconds(100) };
        var deliveries = new Deliveries(connection, new LockedDispatcher()) { RetryDelay = TimeSpan.FromMilliseconds(50) };
        var main = new MainViewModel(connection, new CardContext { Deliveries = deliveries, Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel());
        // Started once the window's model listens, as the app does: it builds cards from the
        // upserts it hears.
        connection.Start();

        // The usage rows are refreshed when the link says connected, which can come a moment
        // after the sessions' upserts: they arrive on the connection's other thread.
        await Wait.UntilAsync(() => main.Sessions.Count == DemoHost.Examples().Count && main.Usage.Rows.Count == 2, "every demo session and the usage");
        var choice = main.Sessions.Single(c => c.Id == "demo-choice");
        choice.Question!.Choose(choice.Question.Fields[0].Options[0]);

        // The card's receipt is there from the question going, and says the outcome once it comes.
        await Wait.UntilAsync(() => choice.Question is null && choice.HasReceipt && choice.ReceiptText == "You answered · \u2068PostgreSQL (Recommended)\u2069", "the question to be answered");
    }

    // A completed setup moves the demo's readiness on as a real host's does (it saves intake with the
    // owned record), so the row that showed "Hooks registered…" no longer offers Set up (#705 review).
    // The self-test's Launch gallery (#7717) draws each outcome from a real request: the next launch gets the scripted one, once,
    // and asking again with the same request still answers it.
    [Fact]
    public async Task A_scripted_launch_outcome_answers_the_next_launch_only()
    {
        await using var demo = DemoHost.Start();
        await using var connection = new HostConnection(ct => LocalClient.ConnectAsync(demo.Endpoint, TimeSpan.FromSeconds(1), ct), new LockedDispatcher()) { RetryDelay = TimeSpan.FromMilliseconds(100) };
        connection.Start();
        await Wait.UntilAsync(() => connection.Status is not null, "the demo's status");
        var choices = await connection.CallAsync<LaunchOptions>(LaunchProtocol.Options);
        LaunchRequest Request() => new()
        {
            Request = Guid.NewGuid().ToString(), Agent = "copilot", Permissions = LaunchProtocol.AllowAll,
            Workspace = choices.Workspaces[0].Label, Prompt = "Draw the gallery",
        };
        var first = Request();
        demo.NextLaunch = new LaunchResult(LaunchOutcome.Busy, "another session is still starting");

        var scripted = await connection.CallAsync<LaunchResult>(LaunchProtocol.Launch, first);
        var again = await connection.CallAsync<LaunchResult>(LaunchProtocol.Launch, first);
        var next = await connection.CallAsync<LaunchResult>(LaunchProtocol.Launch, Request());

        Assert.Equal((LaunchOutcome.Busy, "another session is still starting"), (scripted.Outcome, scripted.Reason));
        Assert.Equal(LaunchOutcome.Busy, again.Outcome);
        Assert.Equal(LaunchOutcome.Started, next.Outcome);
        Assert.Null(demo.NextLaunch);
    }

    [Fact]
    public async Task A_completed_demo_setup_moves_its_agent_on_so_its_row_offers_no_set_up()
    {
        await using var demo = DemoHost.Start();
        await using var connection = new HostConnection(ct => LocalClient.ConnectAsync(demo.Endpoint, TimeSpan.FromSeconds(1), ct), new LockedDispatcher()) { RetryDelay = TimeSpan.FromMilliseconds(100) };
        connection.Start();
        await Wait.UntilAsync(() => connection.Status is not null, "the demo's status");
        async Task<AgentReadinessRow> Copilot() =>
            new((await connection.CallAsync<AgentReadinessReport>(HostOps.AgentsRefresh)).Agents.Single(a => a.Id == "copilot"), canManage: true);
        Assert.Equal("Set up", (await Copilot()).SetUpVerb);

        var result = await connection.CallAsync<AgentSetupResult>(HostOps.AgentsSetup, new AgentSetupRequest("copilot", "install"));
        var row = await Copilot();

        Assert.True(result.Completed);
        Assert.Null(row.SetUpVerb);
        Assert.Equal("Not tested yet", row.Status);
        Assert.DoesNotContain("intake is off", row.Checks);
    }

    [Fact]
    public async Task Heavy_sessions_added_reach_the_window_and_the_heavy_one_gives_its_whole_tool_history()
    {
        await using var demo = DemoHost.Start();
        await using var connection = new HostConnection(ct => LocalClient.ConnectAsync(demo.Endpoint, TimeSpan.FromSeconds(1), ct), new LockedDispatcher()) { RetryDelay = TimeSpan.FromMilliseconds(100) };
        var main = new MainViewModel(connection, new CardContext { Deliveries = new Deliveries(connection, new LockedDispatcher()), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection }, new UsageViewModel());
        connection.Start();
        await Wait.UntilAsync(() => main.Sessions.Count == DemoHost.Examples().Count, "every demo session");

        await demo.AddHeavyAsync();

        await Wait.UntilAsync(() => main.Sessions.Count == DemoHost.Examples().Count + DemoHost.HeavySessions, "the heavy sessions");
        var heavy = await connection.ReadAsync<Session>(Ops.SessionGet, new { id = DemoHost.HeavyId }, TimeSpan.FromSeconds(5));
        Assert.Equal(Limits.History, heavy.Activity.History?.Count);
    }

    [Fact]
    public async Task A_session_removed_while_its_finished_turn_waits_to_be_written_stays_removed()
    {
        await using var demo = DemoHost.Start();
        // Each pause is held until the test lets it end, so the removal lands in the finishing
        // update's own pause, after the check made before it.
        var pauses = Channel.CreateUnbounded<(TimeSpan Length, TaskCompletionSource Over)>();
        demo.Pause = length =>
        {
            var over = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pauses.Writer.TryWrite((length, over));
            return over.Task;
        };
        async Task<TaskCompletionSource> Next(int ms)
        {
            var (length, over) = await pauses.Reader.ReadAsync().AsTask().WaitAsync(FakeHost.Patience);
            Assert.Equal(TimeSpan.FromMilliseconds(ms), length);
            return over;
        }
        var before = demo.Count;
        var now = DateTimeOffset.UtcNow;

        var put = demo.PutAsync(new Session { Id = "gallery-gone", Agent = AgentKind.Copilot, Status = SessionStatus.Working, StatusSince = now, UpdatedAt = now, Activity = new Activity { Response = "Working on it." } });
        (await Next(400)).SetResult();
        (await Next(3000)).SetResult();
        var finishing = await Next(400);
        Assert.Equal(before + 1, demo.Count);
        var remove = demo.RemoveSessionAsync("gallery-gone");
        (await Next(400)).SetResult();
        await remove.WaitAsync(FakeHost.Patience);
        finishing.SetResult();
        await put.WaitAsync(FakeHost.Patience);

        Assert.Equal(before, demo.Count);
    }
}

// The self-test's live-resize pass (#765) needs a window as heavy as a real one: more than 15
// sessions, a conversation of over 200 items, a full tool history and a strip of delegates, all
// within what a host may send.
public sealed class HeavyDemoTests
{
    [Fact]
    public void The_heavy_demo_is_as_heavy_as_a_real_window_and_within_what_a_host_may_send()
    {
        var sessions = DemoHost.Heavy(Make.T0);
        var heavy = sessions.Single(s => s.Id == DemoHost.HeavyId);
        var blocks = MarkdownModel.Parse(heavy.Activity.Response);
        var items = blocks.Sum(b => b is MdList list ? list.Items.Count : 1);

        Assert.True(DemoHost.Examples().Count + sessions.Count > 15);
        Assert.True(items >= 200, $"{items} items");
        Assert.Equal(Limits.History, heavy.Activity.History!.Count);
        Assert.InRange(heavy.Subagents!.Count, 9, Limits.Subagents);
        Assert.Same(heavy, SessionBudget.Fit(heavy));
        Assert.DoesNotContain(sessions.Select(s => s.Id), DemoHost.Examples().Select(s => s.Id).Contains);
    }

    // The heavy response is close to the protocol's limit (16,076 of 16,384 bytes in #748). Over
    // it, the app cuts it on receipt keeping its end (ReceivedLimits.Fit), so every block moves up
    // and the resize pass's blocks at fixed places (HeavyMiddle, HeavyTall) are other blocks: its
    // checks fail with "setup: ..." in the self-test, far from the cause. This fails here first (#946).
    [Fact]
    public void The_heavy_response_fits_the_protocols_limit_so_the_app_draws_it_uncut()
    {
        var heavy = DemoHost.Heavy(Make.T0).Single(s => s.Id == DemoHost.HeavyId);
        var bytes = System.Text.Encoding.UTF8.GetByteCount(heavy.Activity.Response!);

        Assert.True(bytes <= Limits.Response,
            $"DemoHost.HeavyResponse() is {bytes} bytes, over Limits.Response ({Limits.Response}). The app would cut its start on receipt and "
            + "move every block the self-test's resize pass finds by index (HeavyMiddle, HeavyTall). Shorten its text rather than adding to it, "
            + "and keep the blocks' count and order so those indices hold.");
        Assert.Same(heavy, ReceivedLimits.Fit(heavy));
    }

    [Fact]
    public void The_heavy_response_ends_with_a_run_of_linked_paragraphs_after_the_blocks_it_had_before()
    {
        var heavy = DemoHost.Heavy(Make.T0).Single(s => s.Id == DemoHost.HeavyId);
        var blocks = MarkdownModel.Parse(heavy.Activity.Response);
        static bool Linked(MdBlock b) => b is MdParagraph p && p.Inlines.Any(i => i is MdLink);
        var run = blocks.Skip(blocks.Count - 1 - DemoHost.HeavyLinkedRun).Take(DemoHost.HeavyLinkedRun).ToList();

        Assert.Equal(DemoHost.HeavyLinkedRun, run.Count);
        Assert.All(run, b => Assert.True(Linked(b)));
        Assert.False(Linked(blocks[blocks.Count - 2 - DemoHost.HeavyLinkedRun]));
        Assert.False(Linked(blocks[^1]));
        // The tall block just before the run, after the 192 blocks the resize pass's other checks
        // used, so the block in their middle (DemoHost.HeavyMiddle) is the same.
        Assert.Equal(DemoHost.HeavyTall, blocks.Count - 2 - DemoHost.HeavyLinkedRun);
        Assert.Equal(192, DemoHost.HeavyTall);
    }

    [Fact]
    public void The_heavy_response_has_a_quoted_log_taller_than_any_view_with_a_link_on_its_first_line_and_its_last()
    {
        var heavy = DemoHost.Heavy(Make.T0).Single(s => s.Id == DemoHost.HeavyId);
        var blocks = MarkdownModel.Parse(heavy.Activity.Response);

        var quote = Assert.IsType<MdQuote>(blocks[DemoHost.HeavyTall]);
        var text = Assert.IsType<MdParagraph>(Assert.Single(quote.Blocks)).Inlines;
        var breaks = text.Select((inline, at) => (inline, at)).Where(x => x.inline is MdBreak).Select(x => x.at).ToList();
        // A line a case, 24 px each: over 1000 px, more than the conversation's view in the self-test's 900 px window.
        Assert.True(breaks.Count >= 40, $"{breaks.Count} lines");
        Assert.Contains(text.Take(breaks[0]), i => i is MdLink);
        Assert.Contains(text.Skip(breaks[^1] + 1), i => i is MdLink);
        Assert.DoesNotContain(text.Skip(breaks[0] + 1).Take(breaks[^1] - breaks[0]), i => i is MdLink);
        Assert.True(ConversationKeyboard.Focusable(quote));
    }

    // #6850: the demo is a host that queues, so it says which mode it used, its own reply and a
    // scripted one alike; else the app reads the absent mode as an older host's steer and shows
    // "can't queue a reply" under every normal reply in the self-test.
    [Fact]
    [Trait("Category", "Network")]
    public async Task The_demo_says_the_mode_it_used_for_its_own_reply_and_a_scripted_one()
    {
        await using var demo = DemoHost.Start();
        await using var connection = new HostConnection(ct => LocalClient.ConnectAsync(demo.Endpoint, TimeSpan.FromSeconds(1), ct), new LockedDispatcher()) { RetryDelay = TimeSpan.FromMilliseconds(100) };
        connection.Start();
        await Wait.UntilAsync(() => connection.Status is not null, "the demo's status");
        var id = DemoHost.Examples()[0].Id;
        Task<ReplyResult> Reply(ReplyMode mode) => connection.CallAsync<ReplyResult>(Ops.SessionReply,
            new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString("N"), Text = "Carry on", Mode = mode });

        Assert.Equal(ReplyMode.Queue, (await Reply(ReplyMode.Queue)).Mode);
        Assert.Equal(ReplyMode.Steer, (await Reply(ReplyMode.Steer)).Mode);
        demo.Script(id, () => Task.FromResult<object?>(new ReplyResult(AnswerOutcome.Delivered)));
        var scripted = await Reply(ReplyMode.Queue);
        Assert.Equal((AnswerOutcome.Delivered, ReplyMode.Queue), (scripted.Outcome, scripted.Mode));
    }
}
