using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Discovery;
using AgentBridge.Protocol;
using Xunit;

public class SourceTests
{
    const string Id = "88888888-8888-4888-8888-888888888888";

    static List<SessionEvent> Drain(SessionSubscription s) => DiscoveryTests.Drain(s);
    static Task<bool> Forget(SessionSource source, string id, SessionProcess? gone) => source.ForgetGoneAsync(id, gone, remove => { remove(); return true; });

    // #10752 review (Q43 P2-2): a console resume between the old process's exit and the next pass is found by the fresh pass the end runs
    // first, bound to its new process, so the row is not forgotten.
    [Fact]
    public async Task A_console_resume_before_the_next_pass_is_not_forgotten_as_gone()
    {
        using var f = new Fixture();
        Fixture.Append(f.CopilotSession(Id, lockPid: null), Copilot.User("go", 1));
        f.Processes.Run(AgentKind.Copilot, 100, $"copilot --session-id {Id}", Fixture.T0.AddMinutes(-5));
        await using var source = f.Source();
        await source.RefreshAsync();
        var bound = source.ProcessOf(Id);
        f.Processes.Exit(AgentKind.Copilot, 100);
        f.Processes.Run(AgentKind.Copilot, 101, $"copilot --resume --session-id {Id}", Fixture.T0.AddMinutes(-1));
        Assert.False(await Forget(source, Id, bound));
        Assert.Equal(101, source.ProcessOf(Id)?.Id);
    }

    // #10751: an end that proved a session's process gone drops its row at once, so the fleet roster stops publishing it; a row bound to
    // another process than the one proven gone is kept.
    [Fact]
    public async Task A_dead_session_is_no_longer_published_after_its_end()
    {
        using var f = new Fixture();
        Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("go", 1));
        f.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0);
        await using var source = f.Source();
        using var subscription = source.Subscribe();
        await source.RefreshAsync(); Drain(subscription);
        var bound = source.ProcessOf(Id);
        Assert.False(await Forget(source, Id, new(101, Fixture.T0)));
        Assert.Single(source.Snapshot());
        f.Processes.Exit(AgentKind.Copilot, 100);
        Assert.True(await Forget(source, Id, bound));
        Assert.Empty(source.Snapshot());
        Assert.Null(source.Get(Id));
        Assert.Contains(Drain(subscription), e => e.Name == Events.SessionRemove);
        await source.RefreshAsync();
        Assert.Empty(source.Snapshot());
    }

    // #10752 review: a hold a pass started while the end waited for it leaves discovery incomplete, so nothing is accepted as gone then,
    // not even a row the pass did not list; nor before the first pass has read anything.
    [Fact]
    public async Task A_dead_session_is_not_forgotten_while_discovery_is_held_or_unread()
    {
        using var f = new Fixture();
        Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("go", 1));
        f.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0);
        await using var source = f.Source();
        Assert.False(await Forget(source, Id, null));
        await source.RefreshAsync();
        var bound = source.ProcessOf(Id);
        f.Processes.Unreadable(AgentKind.Copilot);
        f.Processes.Exit(AgentKind.Copilot, 100);
        await source.RefreshAsync();
        Assert.NotNull(source.Held);
        Assert.False(await Forget(source, Id, bound));
        Assert.False(await Forget(source, Guid.NewGuid().ToString(), null));
        Assert.Single(source.Snapshot());
    }

    [Fact]
    public async Task Queue_deferrals_update_list_get_and_upserts_without_changing_the_delivery_guard()
    {
        using var f = new Fixture();
        Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("go", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        using var subscription = source.Subscribe();
        await source.RefreshAsync(); Drain(subscription);
        QueueDeferral? deferral = new("composerNotEmpty", f.Time.GetUtcNow(), f.Time.GetUtcNow(), 120, true);
        source.QueueDeferral = _ => deferral;
        f.Time.Advance(TimeSpan.FromSeconds(1)); await source.RefreshAsync();
        Assert.Equal(deferral, source.Get(Id)!.QueueDeferral);
        Assert.Equal(deferral, Assert.Single(source.List().Sessions).QueueDeferral);
        Assert.Equal(deferral, ((Session)Assert.Single(Drain(subscription)).Data).QueueDeferral);
        Assert.Null(source.GetForDelivery(Id)!.QueueDeferral);
        deferral = null;
        f.Time.Advance(TimeSpan.FromSeconds(1)); await source.RefreshAsync();
        Assert.Null(source.Get(Id)!.QueueDeferral);
        Assert.Null(((Session)Assert.Single(Drain(subscription)).Data).QueueDeferral);
    }

    // Chief S53, HOLD plan B2: a stuck mailbox hold is on the session itself, read on each commit, and goes with the hold.
    [Fact]
    public async Task A_stuck_mailbox_hold_is_published_on_the_session_and_cleared_when_it_ends()
    {
        using var f = new Fixture();
        Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("go", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        using var subscription = source.Subscribe();
        await source.RefreshAsync(); Drain(subscription);
        MailboxStuck? stuck = new("reader-unproven", 2, f.Time.GetUtcNow());
        source.MailboxStuck = _ => stuck;
        f.Time.Advance(TimeSpan.FromSeconds(1)); await source.RefreshAsync();
        Assert.Equal(stuck, source.Get(Id)!.MailboxStuck);
        Assert.Equal(stuck, ((Session)Assert.Single(Drain(subscription)).Data).MailboxStuck);
        stuck = null;
        f.Time.Advance(TimeSpan.FromSeconds(1)); await source.RefreshAsync();
        Assert.Null(source.Get(Id)!.MailboxStuck);
        Assert.Null(((Session)Assert.Single(Drain(subscription)).Data).MailboxStuck);
    }

    // #10391: the cap's flag is shown as soon as the host records it, not at the next transcript change.
    [Fact]
    public async Task A_compaction_cap_is_published_on_the_session_as_soon_as_it_is_recorded()
    {
        using var f = new Fixture();
        Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("go", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        using var subscription = source.Subscribe();
        await source.RefreshAsync(); Drain(subscription);
        CompactionCap cap = new(15, 15, "reached", f.Time.GetUtcNow());
        source.CompactionCap = _ => cap;
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await source.CompactionCapChangedAsync(Id);
        Assert.Equal(cap, source.Get(Id)!.CompactionCap);
        Assert.Equal(cap, ((Session)Assert.Single(Drain(subscription)).Data).CompactionCap);
        Assert.Null(source.GetForDelivery(Id)!.CompactionCap);
    }

    [Theory]
    [InlineData("composer-unverified")]
    [InlineData("foreign-draft")]
    public async Task A_parked_lane_does_not_make_a_working_or_successfully_completed_turn_errored(string reason)
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        var deferral = new QueueDeferral(reason, f.Time.GetUtcNow(), f.Time.GetUtcNow(), 0, true) { LaneError = reason };
        source.QueueDeferral = _ => deferral;
        await source.RefreshAsync();
        Assert.Equal((SessionStatus.Working, null, deferral), (source.Get(Id)!.Status, source.Get(Id)!.Attention, source.Get(Id)!.QueueDeferral));
        Fixture.Append(events, Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        f.Time.Advance(TimeSpan.FromSeconds(1)); await source.RefreshAsync();
        Assert.Equal((SessionStatus.Idle, null, deferral), (source.Get(Id)!.Status, source.Get(Id)!.Attention, source.Get(Id)!.QueueDeferral));
        Assert.Equal(SessionStatus.Idle, Assert.Single(source.List().Sessions).Status);
        Assert.Null(source.GetForDelivery(Id)!.QueueDeferral);

        Fixture.Append(events, Copilot.Event("session.error", new { errorType = "query", message = "fatal failure" }, 5));
        f.Time.Advance(TimeSpan.FromSeconds(1)); await source.RefreshAsync();
        Assert.Equal((AttentionKind.Error, deferral), (source.Get(Id)!.Attention!.Kind, source.Get(Id)!.QueueDeferral));
        await source.SetEndingAsync(Id, true);
        Assert.Equal(SessionStatus.Ending, source.Get(Id)!.Status);
        Assert.Equal(AttentionKind.Error, source.Get(Id)!.Attention!.Kind);
    }

    [Fact]
    public async Task Old_lane_evidence_without_a_transcript_does_not_invent_a_session_fault()
    {
        using var f = new Fixture();
        f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        var before = f.Time.GetUtcNow().AddHours(-1);
        var deferral = new QueueDeferral("composer-unverified", before, before, 0, true) { LaneError = "composer-unverified" };
        source.QueueDeferral = _ => deferral;

        await source.RefreshAsync();

        Assert.Equal((SessionStatus.Idle, null, deferral), (source.Get(Id)!.Status, source.Get(Id)!.Attention, source.Get(Id)!.QueueDeferral));
    }

    [Fact]
    public async Task An_unbound_start_stays_unknown_across_an_unobserved_return_host_restart_and_replacement()
    {
        using var f = new Fixture();
        var stateFile = Path.Combine(f.Root, "host-state.json");
        var events = f.CopilotSession(Id, lockPid: null);
        Fixture.Append(events, Copilot.User("first", 1));
        var firstStart = Fixture.T0.AddMinutes(-5);
        var replacementStart = Fixture.T0.AddMinutes(-1);
        File.SetLastWriteTimeUtc(events, firstStart.AddMinutes(1).UtcDateTime);
        f.Processes.Run(AgentKind.Copilot, 100, $"copilot --resume --session-id {Id}", firstStart);
        DateTimeOffset? beforeRestart;
        await using (var source = f.Source(stateFile: stateFile))
        {
            await source.RefreshAsync();
            beforeRestart = source.Get(Id)!.StartedAt;
        }

        var other = f.CopilotSession("99999999-9999-4999-8999-999999999999", 100, lockWrite: firstStart.AddMinutes(2));
        Fixture.Append(other, Copilot.User("switched", 2));
        File.SetLastWriteTimeUtc(other, firstStart.AddMinutes(3).UtcDateTime);
        Fixture.Append(events, Copilot.User("returned", 3));
        File.SetLastWriteTimeUtc(events, firstStart.AddMinutes(4).UtcDateTime);
        await using var restarted = f.Source(stateFile: stateFile);
        await restarted.RefreshAsync();
        var afterRestart = restarted.Get(Id)!.StartedAt;
        f.Processes.Exit(AgentKind.Copilot, 100);
        f.Processes.Run(AgentKind.Copilot, 101, $"copilot --resume --session-id {Id}", replacementStart);
        await restarted.RefreshAsync();

        Assert.Null(beforeRestart);
        Assert.Null(afterRestart);
        Assert.Null(restarted.Get(Id)!.StartedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Neither_workspace_creation_nor_transcript_metadata_proves_a_tracker_session_start(bool workspace)
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        var discovered = new DiscoveredSession(Id, AgentKind.Copilot, null,
            workspace ? Path.GetDirectoryName(events) : null, 100, ProcessStartedAt: Fixture.T0);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time, hostId: "host-id");
        tracker.State.StartedAt = Fixture.T0.AddDays(-1);

        Assert.Null(tracker.Update(discovered).StartedAt);
    }

    [Fact]
    public async Task Queued_unbound_upserts_keep_their_own_process_and_no_startedAt()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, lockPid: null);
        Fixture.Append(events, Copilot.User("first", 1));
        var firstStart = Fixture.T0.AddMinutes(-5);
        var replacementStart = Fixture.T0.AddMinutes(-1);
        f.Processes.Run(AgentKind.Copilot, 200, $"copilot --resume --session-id {Id}", firstStart);
        await using var source = f.Source();
        using var subscription = source.Subscribe();
        Drain(subscription);

        await source.RefreshAsync();
        f.Processes.Exit(AgentKind.Copilot, 200);
        f.Processes.Run(AgentKind.Copilot, 201, $"copilot --resume --session-id {Id}", replacementStart);
        await source.RefreshAsync();
        f.Time.Advance(TimeSpan.FromSeconds(1));

        var sessions = Drain(subscription)
            .Where(e => e.Name == Events.SessionUpsert)
            .Select(e => (Session)e.Data).ToArray();
        Assert.Equal(new int?[] { 200, 201 }, sessions.Select(s => s.ProcessId));
        Assert.All(sessions, s => Assert.Null(s.StartedAt));
    }

    [Fact]
    public async Task A_session_shown_as_ending_stays_so_as_its_transcript_moves_and_shows_its_own_status_again_if_ending_fails()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        await source.RefreshAsync();
        var marked = f.Time.GetUtcNow();

        await source.SetEndingAsync(Id, true);
        Assert.Equal((SessionStatus.Ending, marked, marked), (source.Get(Id)!.Status, source.Get(Id)!.StatusSince, source.Get(Id)!.UpdatedAt));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        Fixture.Append(events, Copilot.Assistant("still going", 3));
        await source.RefreshAsync();
        Assert.Equal((SessionStatus.Ending, marked, "still going"), (source.Get(Id)!.Status, source.Get(Id)!.StatusSince, source.Get(Id)!.Activity.Response));

        await source.SetEndingAsync(Id, false);
        var back = source.Get(Id)!;
        Assert.Equal(SessionStatus.Working, back.Status);
        // Something a client shows changed, so it is newer than the ending it replaces.
        Assert.Equal(marked.AddSeconds(1), back.UpdatedAt);
        // A session that has gone is not brought back.
        await source.SetEndingAsync("00000000-0000-4000-8000-000000000000", true);
        Assert.Null(source.Get("00000000-0000-4000-8000-000000000000"));
    }

    [Fact]
    public async Task Upserts_for_one_session_are_coalesced_to_one_per_interval_and_the_latest_state_arrives()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        using var subscription = source.Subscribe();
        Assert.Equal(Events.SessionsSynced, Assert.Single(Drain(subscription)).Name);

        Fixture.Append(events, Copilot.User("go", 1));
        await source.RefreshAsync();
        Assert.Single(Drain(subscription));

        f.Time.Advance(TimeSpan.FromMilliseconds(100));
        Fixture.Append(events, Copilot.TurnStart(2), Copilot.Assistant("half", 3));
        await source.RefreshAsync();
        Fixture.Append(events, Copilot.Assistant("whole", 4), Copilot.TurnEnd(5));
        await source.RefreshAsync();
        Assert.Empty(Drain(subscription));

        f.Time.Advance(TimeSpan.FromMilliseconds(149));
        Assert.Empty(Drain(subscription));
        f.Time.Advance(TimeSpan.FromMilliseconds(1));
        var latest = (Session)Assert.Single(Drain(subscription)).Data;
        Assert.Equal(("whole", SessionStatus.Idle), (latest.Activity.Response, latest.Status));
        Assert.Null(latest.Activity.History);
    }

    [Fact]
    public async Task Hook_usage_and_model_events_change_nothing_and_send_no_upsert()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("answer", 3), Copilot.TurnEnd(4));
        await source.RefreshAsync();
        var before = source.Get(Id)!;
        var revision = source.Revision;
        using var subscription = source.Subscribe();
        Drain(subscription);
        f.Time.Advance(TimeSpan.FromSeconds(1));

        Fixture.Append(events,
            Copilot.Event("hook.start", new { hookInvocationId = "h", hookType = "agentStop", input = new { } }, 10),
            Copilot.Event("hook.end", new { hookInvocationId = "h", hookType = "agentStop", success = true }, 11),
            Copilot.Event("session.usage_record", new { usage = new { tokens = 5 } }, 12),
            Copilot.Event("model.turn_ended", new { kind = "x", turn = 1 }, 13),
            Copilot.Event("system.notification", new { kind = new { type = "shell_completed", shellId = "1" } }, 14),
            Copilot.TurnStart(15, agentId: "sub"), Copilot.TurnEnd(16, agentId: "sub"));
        await source.RefreshAsync();
        f.Time.Advance(TimeSpan.FromSeconds(1));

        Assert.Empty(Drain(subscription));
        Assert.Equal(revision, source.Revision);
        Assert.Equal(before.UpdatedAt, source.Get(Id)!.UpdatedAt);
        Assert.Equal(Fixture.T0.AddSeconds(4), before.UpdatedAt);
    }

    [Fact]
    public async Task A_pass_that_finds_nothing_changed_neither_builds_nor_serialises_any_session_again()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source(drivers: new SessionDrivers());
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("working on it", 3));
        await source.RefreshAsync();
        var (builds, commits, before) = (source.Builds, source.Commits, source.Get(Id));

        await source.RefreshAsync();
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await source.RefreshAsync();

        Assert.Equal((builds, commits), (source.Builds, source.Commits));
        Assert.Same(before, source.Get(Id));

        Fixture.Append(events, Copilot.Assistant("done", 4));
        await source.RefreshAsync();
        Assert.Equal((builds + 1, commits + 1), (source.Builds, source.Commits));
        Assert.NotSame(before, source.Get(Id));
    }

    [Fact]
    public void An_unchanged_session_costs_its_pass_a_look_at_its_files_and_nothing_built()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        // Long enough that building the session, which serialises it to compare, allocates far more
        // than the bound below: the response alone is 32 KB as a string.
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant(new string('x', 16 * 1024), 3));
        // Written well before it is looked at, as most transcripts are on most passes.
        File.SetLastWriteTimeUtc(events, DateTime.UtcNow.AddMinutes(-5));
        var discovered = new DiscoveredSession(Id, AgentKind.Copilot, events, Path.GetDirectoryName(events), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        var built = tracker.Update(discovered);
        tracker.Update(discovered);

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var again = tracker.Update(discovered);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        Assert.Same(built, again);
        Assert.Equal(1, tracker.Builds);
        Assert.InRange(allocated, 0, 4096);
    }

    // Found in review (#634): a read that parsed new lines and then failed said Unreadable, and the
    // session the new lines changed was not built again until something else changed.
    [Fact]
    public void A_read_that_takes_new_lines_and_then_fails_still_builds_the_session_again()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("working on it", 3));
        var discovered = new DiscoveredSession(Id, AgentKind.Copilot, events, Path.GetDirectoryName(events), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        var built = tracker.Update(discovered);

        Fixture.Append(events, Copilot.Assistant("done", 4));
        tracker.Tail!.AfterParse = () => throw new IOException("the drive went away");
        var after = tracker.Update(discovered);

        Assert.Equal(2, tracker.Builds);
        Assert.NotSame(built, after);
        Assert.Contains("done", after.Activity.Response);
    }

    [Fact]
    public void A_session_carries_the_effort_and_context_its_state_holds_and_leaves_them_out_when_unknown()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("working on it", 3));
        var discovered = new DiscoveredSession(Id, AgentKind.Copilot, events, Path.GetDirectoryName(events), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        var unknown = tracker.Update(discovered);

        tracker.State.Effort = "high";
        tracker.State.Context = " ";
        Fixture.Append(events, Copilot.Assistant("done", 4));
        var known = tracker.Update(discovered);

        Assert.Equal((null, null), (unknown.Effort, unknown.Context));
        Assert.Equal(("high", null), (known.Effort, known.Context));
    }

    [Fact]
    public async Task An_event_of_a_visible_kind_that_changes_nothing_does_not_move_updatedAt()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        await source.RefreshAsync();
        var revision = source.Revision;

        Fixture.Append(events, Copilot.TurnStart(9));
        await source.RefreshAsync();

        Assert.Equal(revision, source.Revision);
        Assert.Equal(Fixture.T0.AddSeconds(2), source.Get(Id)!.UpdatedAt);
    }

    [Fact]
    public async Task Subscribing_sends_every_live_session_then_synced_and_then_live_changes()
    {
        using var f = new Fixture();
        const string other = "99999999-9999-4999-8999-999999999999";
        Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("first", 1));
        var second = f.CopilotSession(other, 101);
        Fixture.Append(second, Copilot.User("second", 2));
        f.Processes.Run(AgentKind.Copilot, 100);
        f.Processes.Run(AgentKind.Copilot, 101);
        await using var source = f.Source();
        await source.RefreshAsync();

        using var subscription = source.Subscribe();
        Assert.Equal(new SubscribeResult(source.Revision, 2), subscription.Result);
        var snapshot = Drain(subscription);
        Assert.Equal([Events.SessionUpsert, Events.SessionUpsert, Events.SessionsSynced], snapshot.Select(e => e.Name));
        Assert.Equal([other, Id], snapshot.Take(2).Select(e => ((Session)e.Data).Id));
        Assert.Equal(source.Revision, ((SessionsSynced)snapshot[2].Data).Revision);

        f.Time.Advance(TimeSpan.FromSeconds(1));
        Fixture.Append(second, Copilot.Assistant("reply", 3));
        f.Processes.Exit(AgentKind.Copilot, 100);
        await source.RefreshAsync();
        var live = Drain(subscription);
        Assert.Equal([Events.SessionRemove, Events.SessionUpsert], live.Select(e => e.Name));
        Assert.Equal(Id, ((SessionRemoved)live[0].Data).Id);
    }

    [Fact]
    public async Task Subscribing_again_resends_the_whole_snapshot_and_the_replaced_subscription_hears_nothing_more()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("first", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var first = source.Subscribe();
        Drain(first);

        // What a channel does on a second sessions.subscribe: drop the first, start again.
        first.Dispose();
        using var second = source.Subscribe();
        f.Time.Advance(TimeSpan.FromSeconds(1));
        Fixture.Append(events, Copilot.Assistant("later", 2));
        await source.RefreshAsync();

        Assert.Equal(new SubscribeResult(source.Revision - 1, 1), second.Result);
        Assert.Equal([Events.SessionUpsert, Events.SessionsSynced, Events.SessionUpsert], Drain(second).Select(e => e.Name));
        Assert.Empty(Drain(first));
        Assert.True(first.Events.Completion.IsCompleted);
    }

    [Fact]
    public async Task Resuming_from_a_revision_sends_only_the_sessions_changed_since_and_names_every_live_one()
    {
        using var f = new Fixture();
        const string changed = "99999999-9999-4999-8999-999999999999", ended = "77777777-7777-4777-8777-777777777777";
        Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("still", 1));
        var second = f.CopilotSession(changed, 101);
        Fixture.Append(second, Copilot.User("second", 2));
        Fixture.Append(f.CopilotSession(ended, 102), Copilot.User("third", 3));
        foreach (var pid in new[] { 100, 101, 102 }) { f.Processes.Run(AgentKind.Copilot, pid); }
        await using var source = f.Source();
        await source.RefreshAsync();
        long held;
        using (var first = source.Subscribe()) { held = ((SessionsSynced)Drain(first).Last().Data).Revision; }

        f.Time.Advance(TimeSpan.FromSeconds(1));
        Fixture.Append(second, Copilot.Assistant("reply", 4));
        f.Processes.Exit(AgentKind.Copilot, 102);
        await source.RefreshAsync();
        using var resumed = source.Subscribe(held);

        Assert.Equal(new SubscribeResult(source.Revision, 1, Resumed: true), resumed.Result);
        var events = Drain(resumed);
        Assert.Equal([Events.SessionUpsert, Events.SessionsSynced], events.Select(e => e.Name));
        Assert.Equal("reply", ((Session)events[0].Data).Activity.Response);
        var synced = (SessionsSynced)events[1].Data;
        Assert.Equal(source.Revision, synced.Revision);
        Assert.Equal([changed, Id], synced.Live!);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(5L)]
    public async Task A_revision_the_source_has_not_reached_gets_the_whole_snapshot(long ahead)
    {
        using var f = new Fixture();
        Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("go", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();

        using var subscription = source.Subscribe(ahead < 0 ? ahead : source.Revision + ahead);

        Assert.Equal(new SubscribeResult(source.Revision, 1), subscription.Result);
        var events = Drain(subscription);
        Assert.Equal([Events.SessionUpsert, Events.SessionsSynced], events.Select(e => e.Name));
        Assert.Null(((SessionsSynced)events[1].Data).Live);
    }

    [Fact]
    public async Task A_live_change_carries_a_revision_short_of_another_sessions_change_still_waiting_out_its_interval()
    {
        using var f = new Fixture();
        const string other = "99999999-9999-4999-8999-999999999999";
        var events = f.CopilotSession(Id, 100);
        var second = f.CopilotSession(other, 101);
        f.Processes.Run(AgentKind.Copilot, 100);
        f.Processes.Run(AgentKind.Copilot, 101);
        await using var source = f.Source();
        await source.RefreshAsync();
        using var subscription = source.Subscribe();
        Drain(subscription);
        f.Time.Advance(TimeSpan.FromSeconds(1));

        Fixture.Append(events, Copilot.User("go", 1));
        await source.RefreshAsync();
        Assert.Equal(source.Revision, Assert.Single(Drain(subscription)).Revision);
        // Within its interval: held back, and the revision it was made at with it.
        f.Time.Advance(TimeSpan.FromMilliseconds(100));
        Fixture.Append(events, Copilot.Assistant("waiting", 2));
        await source.RefreshAsync();
        var waiting = source.Revision;
        Fixture.Append(second, Copilot.User("other", 3));
        await source.RefreshAsync();

        // A client that resumed from the other session's revision would never hear of "waiting".
        var otherUpsert = Assert.Single(Drain(subscription));
        Assert.Equal(other, ((Session)otherUpsert.Data).Id);
        Assert.Equal(waiting - 1, otherUpsert.Revision);
        f.Time.Advance(TimeSpan.FromMilliseconds(150));
        var late = Assert.Single(Drain(subscription));
        Assert.Equal(("waiting", source.Revision), (((Session)late.Data).Activity.Response, late.Revision));
    }

    [Fact]
    public async Task The_list_is_paged_so_every_page_fits_a_message_and_the_cursor_reaches_every_session()
    {
        using var f = new Fixture();
        var ids = Enumerable.Range(0, 7).Select(i => $"{i:D8}-0000-4000-8000-000000000000").ToList();
        for (var i = 0; i < ids.Count; i++)
        {
            Fixture.Append(f.CopilotSession(ids[i], 100 + i), Copilot.User("go", 1), Copilot.Assistant(new string((char)('a' + i), 15_000), 2 + i));
            f.Processes.Run(AgentKind.Copilot, 100 + i);
        }
        await using var source = f.Source();
        await source.RefreshAsync();

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = source.List(cursor);
            Assert.InRange(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(page, ProtocolJson.Options).Length, 1, ProtocolJson.MaxMessageBytes - 128);
            Assert.NotEmpty(page.Sessions);
            seen.AddRange(page.Sessions.Select(s => s.Id));
            cursor = page.Next;
            pages++;
        }
        while (cursor is not null);

        Assert.True(pages > 1);
        Assert.Equal(Enumerable.Reverse(ids), seen);
        Assert.Throws<ArgumentException>(() => source.List("not-a-cursor"));
    }

    [Fact]
    public async Task The_revision_goes_up_once_per_change_and_not_on_a_pass_that_changes_nothing()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();

        await source.RefreshAsync();
        var first = source.Revision;
        await source.RefreshAsync();
        Assert.Equal(first, source.Revision);

        Fixture.Append(events, Copilot.User("go", 1));
        await source.RefreshAsync();
        Assert.Equal(first + 1, source.Revision);
    }

    [Fact]
    public async Task Watching_picks_up_appended_lines_without_an_explicit_refresh()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("go", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(watch: true), f.Processes);
        await source.StartAsync();
        using var subscription = source.Subscribe();

        Fixture.Append(events, Copilot.Assistant("seen by the watcher or the poll", 2));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var e in subscription.Events.ReadAllAsync(timeout.Token))
        {
            if (e.Data is Session { Activity.Response: "seen by the watcher or the poll" }) { return; }
        }
    }

    [Fact]
    public async Task The_watcher_says_which_transcript_was_written_so_a_delivery_waiting_on_it_looks_again_at_once()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("go", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(watch: true), f.Processes);
        var writes = new TranscriptWrites();
        source.TranscriptWritten += writes.Written;
        await source.StartAsync();
        using var next = writes.Next(events);
        Assert.False(next.Written.IsCompleted);

        Fixture.Append(events, Copilot.Assistant("written", 2));

        await next.Written.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void A_transcript_is_kept_only_while_a_delivery_waits_on_it_and_waiters_on_it_share_one_signal()
    {
        var writes = new TranscriptWrites();
        var path = Path.Combine(Path.GetTempPath(), "events.jsonl");
        var first = writes.Next(path);
        var second = writes.Next(path);
        Assert.Same(first.Written, second.Written);

        first.Dispose();
        Assert.Equal(1, writes.Waited);
        second.Dispose();
        Assert.Equal(0, writes.Waited);

        using var third = writes.Next(path);
        writes.Written(path);
        Assert.True(third.Written.IsCompleted);
        Assert.Equal(0, writes.Waited);
    }

    [Fact]
    public async Task A_Changed_handler_that_throws_does_not_stop_the_handlers_after_it()
    {
        using var f = new Fixture();
        Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("go", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        var heard = new TaskCompletionSource<SessionChange>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Changed += (_, _) => throw new InvalidOperationException("first handler fails");
        source.Changed += (_, change) => heard.TrySetResult(change);

        await source.RefreshAsync();

        var change = await heard.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((SessionChangeKind.Upserted, Id), (change.Kind, change.Id));
    }

    [Fact]
    public async Task Discovery_still_runs_every_poll_interval_while_transcript_writes_keep_waking_the_loop()
    {
        using var f = new Fixture();
        await using var source = f.Source();
        var woken = 0;
        var discovered = 0;

        // Transcript appends wake the loop every 50 ms, more often than the 200 ms poll.
        for (var i = 0; i < 20; i++)
        {
            f.Time.Advance(TimeSpan.FromMilliseconds(50));
            woken++;
            if (source.DiscoveryDue(woke: true)) { discovered++; }
        }

        Assert.Equal(20, woken);
        Assert.InRange(discovered, 4, 5);
    }

    [Fact]
    public async Task A_full_scan_and_watch_cycle_never_writes_under_the_agent_and_bridge_roots()
    {
        using var f = new Fixture();
        Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("go", 1), Copilot.ToolStart("q1", "ask_user", new { message = "?" }, 2));
        const string claudeId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", codexId = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
        var claude = f.ClaudeTranscript(claudeId);
        Fixture.Append(claude, Claude.User("hi", 1), Claude.Assistant(2, "end_turn", Claude.Text("hello")));
        f.ClaudeRegistration(claudeId, 200, claude, "idle", Fixture.T0.AddSeconds(5));
        var codex = f.CodexTranscript(codexId);
        Fixture.Append(codex, Codex.Event(new { type = "task_started" }, 1));
        f.CodexRegistration(codexId, 300, codex);
        File.WriteAllText(Path.Combine(f.CodexRegistrations, codexId + ".approval.json"), "{\"SessionId\":\"x\",\"DecisionId\":\"d\",\"Question\":\"q\"}");
        // agent-ha-bridge's spool sits beside the registration folders.
        var spool = Path.Combine(f.Runtime, "agent-bridge-spool");
        Directory.CreateDirectory(spool);
        File.WriteAllText(Path.Combine(spool, "event-1.json"), "{}");
        f.Processes.Run(AgentKind.Copilot, 100);
        f.Processes.Run(AgentKind.Claude, 200);
        f.Processes.Run(AgentKind.Codex, 300);
        // File times have coarse resolution on some file systems: let any write the setup
        // made settle before the listing that is compared.
        await Task.Delay(50);
        var before = f.Listing();

        await using (var source = new SessionSource(f.Options(watch: true), f.Processes))
        {
            await source.StartAsync();
            using var subscription = source.Subscribe();
            await Task.Delay(700);
            await source.RefreshAsync();
            Assert.Equal(3, source.Snapshot().Count);
            source.List();
            source.Get(Id);
        }

        Assert.Equal(before, f.Listing());
    }
}
