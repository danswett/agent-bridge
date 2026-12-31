using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// The window's list of cards, over a host on a real pipe: its order, holding still while
// someone types, toasts only for news, and a toast's session opened once it arrives.
[Trait("Category", "Network")]
public sealed class MainTests : IAsyncLifetime
{
    readonly FakeHost host = new();
    readonly FakeTimeProvider clock = new(Make.T0);
    readonly List<ToastNotice> shown = [];
    // The tests' UI thread: the host's events and the timer's ticks take turns on it.
    readonly LockedDispatcher ui = new();
    HostConnection connection = null!;
    MainViewModel main = null!;
    int syncs;

    sealed class Sink(List<ToastNotice> shown) : IToastSink
    {
        public void Show(ToastNotice notice) { lock (shown) { shown.Add(notice); } }
        public void Withdraw(string tag) { }
    }

    public Task InitializeAsync()
    {
        host.Sessions.Add(Make.Session("old", response: "Earlier.", updated: Make.T0));
        host.Sessions.Add(Make.Session("asking", question: Make.Choice(), updated: Make.T0.AddMinutes(1)));
        host.Start();
        // Started last, as App.xaml.cs does: MainViewModel builds its cards from the upserts it
        // hears, so one constructed after the snapshot arrived had no cards, and a counter
        // attached late missed sessions.synced ("timed out waiting for the snapshot").
        connection = host.Connect(ui, start: false);
        connection.Sessions.Synced += () => Interlocked.Increment(ref syncs);
        var deliveries = new Deliveries(connection, ui);
        var planner = new ToastPlanner(new Sink(shown), clock) { Capabilities = () => connection.Capabilities };
        main = new MainViewModel(connection, new CardContext { Deliveries = deliveries, Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection, Time = clock }, new UsageViewModel(), toasts: planner, order: new SessionOrder(null, clock)) { Time = clock };
        connection.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await connection.DisposeAsync();
        await host.DisposeAsync();
    }

    string[] Order() => TestUi.Read<string[]>(() => [.. main.Sessions.Select(c => c.Id)]);

    // Read in full, sessions.synced included, and not just its cards: until then a session asked
    // for that is not in the snapshot is taken to have ended and is forgotten, and upserts are
    // the baseline rather than news. Waiting only for the two cards let a test act in the gap
    // between the last card and sessions.synced, and the session it asked for never opened.
    Task SnapshotAsync() => Wait.UntilAsync(() => main.Sessions.Count == 2 && Volatile.Read(ref syncs) > 0, "the snapshot");

    [Fact]
    public async Task Upserts_never_move_a_card_in_your_order_while_three_sessions_update_in_turn_and_a_new_one_lands_at_the_top_once()
    {
        await SnapshotAsync();
        Assert.Equal(["asking", "old"], Order());

        await host.SendAsync(Events.SessionUpsert, Make.Session("third", updated: Make.T0.AddMinutes(2)));
        await Wait.UntilAsync(() => main.Sessions.Any(c => c.Id == "third"), "the new card");
        Assert.Equal(["third", "asking", "old"], Order());

        // Each update is waited for on its own card, never by polling the order (#101).
        var turn = 0;
        foreach (var id in new[] { "old", "asking", "third", "old" })
        {
            var response = $"Update {++turn}";
            await host.SendAsync(Events.SessionUpsert, Make.Session(id, status: SessionStatus.Working, response: response, updated: Make.T0.AddMinutes(10 + turn)));
            await Wait.UntilAsync(() => main.Sessions.Single(c => c.Id == id).Response == response, $"{id}'s update");
            Assert.Equal(["third", "asking", "old"], Order());
        }
    }

    [Fact]
    public async Task In_most_recent_an_updated_card_moves_up()
    {
        await SnapshotAsync();
        ui.Post(() => main.SortIndex = (int)SessionSort.Recent);

        await host.SendAsync(Events.SessionUpsert, Make.Session("old", status: SessionStatus.Working, updated: Make.T0.AddMinutes(2)));

        await Wait.UntilAsync(() => main.Sessions.Single(c => c.Id == "old").Session.Status == SessionStatus.Working, "the update");
        Assert.Equal(["old", "asking"], Order());
    }

    // The app ticks every second on the UI thread (MainViewModel.Tick); a test moves the clock and ticks.
    void Pass(TimeSpan by)
    {
        clock.Advance(by);
        ui.Post(main.Tick);
    }

    [Fact]
    public async Task Most_recent_applies_pending_activity_in_one_batch_five_seconds_after_the_last_without_another_host_event()
    {
        await SnapshotAsync();
        ui.Post(() => main.SortIndex = (int)SessionSort.Recent);
        await Update("old", 2);
        Assert.Equal(["old", "asking"], Order());
        Pass(TimeSpan.FromSeconds(1));
        await Update("asking", 3);
        Assert.Equal(["old", "asking"], Order());
        Pass(TimeSpan.FromMilliseconds(3999));
        Assert.Equal(["old", "asking"], Order());
        Pass(TimeSpan.FromMilliseconds(1));
        Assert.Equal(["asking", "old"], Order());
    }

    [Fact]
    public async Task Ending_the_last_typing_hold_applies_pending_activity_without_another_host_event()
    {
        await SnapshotAsync();
        ui.Post(() =>
        {
            main.SortIndex = (int)SessionSort.Recent;
            Card("asking").Editing = true;
            Card("old").Editing = true;
        });
        await Update("old", 2);
        Pass(TimeSpan.FromSeconds(6));
        ui.Post(() => Card("old").Editing = false);
        Assert.Equal(["asking", "old"], Order());
        ui.Post(() => Card("asking").Editing = false);
        Assert.Equal(["old", "asking"], Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_session_or_question_alone_bypasses_the_hold_and_keeps_focus_and_typing_on_its_row(bool question)
    {
        await SnapshotAsync();
        await host.SendAsync(Events.SessionUpsert, Make.Session("third", updated: Make.T0.AddMinutes(2)));
        await Wait.UntilAsync(() => main.Sessions.Count == 3, "the third row");
        var focused = Card("third");
        ui.Post(() =>
        {
            main.SortIndex = (int)SessionSort.Recent;
            main.Selected = focused;
            focused.Editing = true;
        });
        await Update("old", 10);
        Assert.Equal(["third", "asking", "old"], Order());
        var attention = question ? "asking" : "new";
        await host.SendAsync(Events.SessionUpsert, Make.Session(attention, question: question ? Make.Choice() with { Id = "new-question" } : null, updated: Make.T0));
        await Wait.UntilAsync(() => question ? Card(attention).Session.Question?.Id == "new-question" : main.Sessions.Count == 4, "attention");
        Assert.Equal(question ? ["asking", "third", "old"] : ["new", "third", "asking", "old"], Order());
        Assert.Same(focused, TestUi.Read(() => main.Selected));
        Assert.True(TestUi.Read(() => focused.Editing));
    }

    [Theory]
    [InlineData(ListHold.Pointer)]
    [InlineData(ListHold.Focus)]
    public async Task A_pointer_over_the_list_or_focus_in_it_holds_pending_activity_until_it_ends(ListHold hold)
    {
        await SnapshotAsync();
        ui.Post(() =>
        {
            main.SortIndex = (int)SessionSort.Recent;
            main.Hold(hold, true);
        });
        await Update("old", 2);
        Pass(TimeSpan.FromSeconds(6));
        Assert.Equal(["asking", "old"], Order());
        ui.Post(() => main.Hold(hold, false));
        Assert.Equal(["old", "asking"], Order());
    }

    [Fact]
    public async Task A_focused_row_that_a_new_question_moves_asks_for_its_focus_back()
    {
        await SnapshotAsync();
        ui.Post(() =>
        {
            main.SortIndex = (int)SessionSort.Recent;
            main.Hold(ListHold.Focus, true, Card("old"));
        });
        await host.SendAsync(Events.SessionUpsert, Make.Session("old", question: Make.Choice() with { Id = "other" }, updated: Make.T0));
        await Wait.UntilAsync(() => Card("old").Session.Question?.Id == "other", "the question");
        Assert.Equal(["old", "asking"], Order());
        Assert.True(TestUi.Read(() => Card("old").WantsRowFocus));
    }

    // A view ends one hold before the next begins (LostFocus before GotFocus): the release waits for
    // the events that follow, and asks again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Passing_from_one_hold_to_the_next_applies_nothing(bool typing)
    {
        await SnapshotAsync();
        var queued = new Queue<Action>();
        void Set(string id, bool on)
        {
            if (typing) { Card(id).Editing = on; } else { main.Hold(ListHold.Focus, on); }
        }
        ui.Post(() =>
        {
            main.AfterEvents = queued.Enqueue;
            main.SortIndex = (int)SessionSort.Recent;
            Set("asking", true);
        });
        await Update("old", 2);
        Pass(TimeSpan.FromSeconds(6));
        ui.Post(() => Set("asking", false));
        // News between the two events moves nothing either.
        await Update("old", 3);
        Pass(TimeSpan.FromSeconds(1));
        Assert.Equal(["asking", "old"], Order());
        ui.Post(() => { Set("old", true); queued.Dequeue()(); });
        Assert.Equal(["asking", "old"], Order());
        ui.Post(() => { Set("old", false); queued.Dequeue()(); });
        Assert.Equal(["old", "asking"], Order());
    }

    [Fact]
    public async Task A_new_session_after_the_interval_goes_to_the_top_alone()
    {
        await SnapshotAsync();
        ui.Post(() => main.SortIndex = (int)SessionSort.Recent);
        await Update("old", 2);
        await Update("asking", 3);
        Assert.Equal(["old", "asking"], Order());
        clock.Advance(TimeSpan.FromSeconds(6));
        await host.SendAsync(Events.SessionUpsert, Make.Session("new", updated: Make.T0));
        await Wait.UntilAsync(() => main.Sessions.Count == 3, "the new row");
        Assert.Equal(["new", "old", "asking"], Order());
    }

    // Opening, leaving or ending a session in a collapsed group, and unfolding one, arrange the list again: under a hold that
    // moves nothing, and the group keeps its header.
    [Theory]
    [InlineData("open")]
    [InlineData("leave")]
    [InlineData("end")]
    [InlineData("unfold")]
    public async Task Most_recent_with_a_collapsed_group_keeps_a_held_batch_waiting(string action)
    {
        await SnapshotAsync();
        await host.SendAsync(Events.SessionUpsert, Make.Session("third", updated: Make.T0.AddMinutes(2)));
        await Wait.UntilAsync(() => main.Sessions.Count == 3, "the third row");
        var work = "";
        ui.Post(() =>
        {
            main.SortIndex = (int)SessionSort.Recent;
            work = main.CreateGroup("Work");
            main.MoveToGroup(Card("asking"), work);
            main.SetGroupCollapsed(work, true);
            if (action is "leave" or "end") { main.Selected = Card("asking"); }
            main.Hold(ListHold.Pointer, true);
        });
        await Update("old", 10);
        Pass(TimeSpan.FromSeconds(6));
        Assert.Equal(["asking", "third", "old"], Order());
        if (action == "end")
        {
            await host.SendAsync(Events.SessionRemove, new SessionRemoved("asking"));
            await Wait.UntilAsync(() => main.Sessions.Count == 2, "the session's end");
        }
        else
        {
            ui.Post(() =>
            {
                if (action == "unfold") { main.SetGroupCollapsed(work, false); }
                else { main.Selected = Card(action == "open" ? "asking" : "old"); }
            });
        }
        Assert.Equal(action == "end" ? ["third", "old"] : ["asking", "third", "old"], Order());
        Assert.Equal(work, TestUi.Read(() => Assert.Single(main.Sessions[0].GroupHeaders).Id));
        ui.Post(() => main.Hold(ListHold.Pointer, false));
        Assert.Equal(action == "end" ? ["old", "third"] : ["asking", "old", "third"], Order());
    }

    async Task Update(string id, int minute)
    {
        await host.SendAsync(Events.SessionUpsert, Make.Session(id, status: SessionStatus.Working, response: $"update {minute}", updated: Make.T0.AddMinutes(minute)));
        await Wait.UntilAsync(() => Card(id).Response == $"update {minute}", "meaningful activity");
    }

    [Fact]
    public async Task In_most_recent_output_ticks_and_reconnect_snapshots_do_not_move_a_card()
    {
        await SnapshotAsync();
        ui.Post(() => main.SortIndex = (int)SessionSort.Recent);
        await host.SendAsync(Events.SessionUpsert, Make.Session("old", response: "Tick.", updated: Make.T0.AddMinutes(2)));
        await Wait.UntilAsync(() => Card("old").Response == "Tick.", "the output tick");
        Assert.Equal(["asking", "old"], Order());
        ui.Post(() =>
        {
            connection.Sessions.BeginSnapshot();
            connection.Sessions.Upsert(Make.Session("old", status: SessionStatus.Working, updated: Make.T0.AddMinutes(9)));
            connection.Sessions.Upsert(Card("asking").Session);
            connection.Sessions.EndSnapshot();
        });
        Assert.Equal(["asking", "old"], Order());
    }

    [Fact]
    public async Task The_menu_and_keyboard_move_and_pin_cards_and_pinned_cards_sit_under_their_own_heading()
    {
        await SnapshotAsync();
        var old = Card("old");
        var asking = Card("asking");

        ui.Post(() => Assert.False(asking.Row!.CanMoveUp));
        ui.Post(() => Assert.True(old.Row!.MoveUp()));
        Assert.Equal(["old", "asking"], Order());

        ui.Post(() => asking.Row!.TogglePin());
        Assert.Equal(["asking", "old"], Order());
        TestUi.Read(() =>
        {
            Assert.True(asking.Pinned);
            Assert.Equal("Pinned", asking.GroupHeader);
            Assert.Equal("Sessions", old.GroupHeader);
            // Alone in its group, a pinned card can't move.
            Assert.False(asking.Row!.CanMoveDown);
            return true;
        });

        ui.Post(() => asking.Row!.TogglePin());
        Assert.Equal(["asking", "old"], Order());
        TestUi.Read(() =>
        {
            Assert.False(asking.Pinned);
            Assert.Null(asking.GroupHeader);
            Assert.Null(old.GroupHeader);
            return true;
        });

        // A drag of the top card onto the foot of the other.
        ui.Post(() => Assert.True(old.Row!.Drop(asking.Row!.Key, after: true)));
        Assert.Equal(["old", "asking"], Order());
        // The dragged card takes focus, as after a keyboard move.
        Assert.True(TestUi.Read(() => asking.WantsRowFocus));
        // Its row, not the session: that focus is for a session opened to be answered.
        Assert.False(TestUi.Read(() => asking.WantsFocus));
    }

    [Fact]
    public async Task A_row_not_open_gets_news_only_for_a_reply_and_opening_it_clears_the_dot()
    {
        await SnapshotAsync();
        var old = Card("old");
        // The open row is the selected one (ui.md §6.1, #180).
        ui.Post(() => main.Selected = Card("asking"));

        await host.SendAsync(Events.SessionUpsert, Make.Session("old", response: "Tool activity.", updated: Make.T0.AddMinutes(4)));
        await Wait.UntilAsync(() => old.Response == "Tool activity.", "non-message activity");
        Assert.False(TestUi.Read(() => old.Unread));
        await host.SendAsync(Events.SessionUpsert, Make.Session("old", updated: Make.T0.AddMinutes(5)) with { Activity = new() { Response = "Later.", ResponseTurn = "reply-1" } });
        await Wait.UntilAsync(() => old.Response == "Later.", "the update");
        Assert.True(TestUi.Read(() => old.Unread));

        // An open card's news is seen as it comes.
        await host.SendAsync(Events.SessionUpsert, Make.Session("asking", question: Make.Choice(), updated: Make.T0.AddMinutes(6)) with { Activity = new() { Response = "Still asking.", ResponseTurn = "reply-1" } });
        await Wait.UntilAsync(() => Card("asking").Response == "Still asking.", "the other update");
        Assert.False(TestUi.Read(() => Card("asking").Unread));

        ui.Post(() => main.Selected = old);
        Assert.False(TestUi.Read(() => old.Unread));
        Assert.True(TestUi.Read(() => old.Selected && !Card("asking").Selected));

        // Once another row is open, the first one's news is news again.
        await host.SendAsync(Events.SessionUpsert, Make.Session("asking", question: Make.Choice(), updated: Make.T0.AddMinutes(7)) with { Activity = new() { Response = "Asking again.", ResponseTurn = "reply-2" } });
        await Wait.UntilAsync(() => Card("asking").Response == "Asking again.", "the third update");
        Assert.True(TestUi.Read(() => Card("asking").Unread));
    }

    [Fact]
    public async Task A_session_its_host_removes_folds_into_ended_and_the_others_keep_their_places()
    {
        await SnapshotAsync();
        Assert.False(TestUi.Read(() => main.HasEnded));

        await host.SendAsync(Events.SessionRemove, new SessionRemoved("asking"));
        await Wait.UntilAsync(() => main.HasEnded, "the ended group");

        Assert.Equal(["old"], Order());
        TestUi.Read(() =>
        {
            Assert.Equal("Ended · 1", main.EndedHeader);
            var row = Assert.Single(main.Ended);
            Assert.Equal("A session", row.Title);
            Assert.StartsWith("ended ", row.Meta, StringComparison.Ordinal);
            return true;
        });
    }

    SessionCardViewModel Card(string id) => TestUi.Read(() => main.Sessions.Single(c => c.Id == id));

    [Fact]
    public async Task A_move_the_person_makes_while_typing_in_a_card_still_moves_it()
    {
        await SnapshotAsync();
        var old = Card("old");
        TestUi.Read(() => Card("asking").Editing = true);

        ui.Post(() => Assert.True(old.Row!.MoveUp()));

        Assert.Equal(["old", "asking"], Order());
    }

    [Fact]
    public async Task A_list_with_every_session_folded_away_does_not_say_there_are_none()
    {
        await SnapshotAsync();
        await host.SendAsync(Events.SessionUpsert, Make.Session("asking", updated: Make.T0.AddMinutes(3)));
        await Wait.UntilAsync(() => Card("asking").Question is null, "the answer");
        var empty = TestUi.Read(() =>
        {
            var told = new List<bool>();
            main.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.Empty)) { told.Add(main.Empty); } };
            var work = main.CreateGroup("Work");
            foreach (var c in main.Sessions.ToList()) { main.MoveToGroup(c, work); }
            main.SetGroupCollapsed(work, true);
            Assert.Empty(main.Sessions);
            Assert.NotEmpty(told);
            return told[^1] || main.Empty;
        });
        Assert.False(empty);
    }

    [Fact]
    public async Task Headings_follow_the_cards_on_screen_while_an_update_is_held_for_someone_typing()
    {
        await SnapshotAsync();
        await host.SendAsync(Events.SessionUpsert, Make.Session("third", updated: Make.T0.AddMinutes(2)));
        await Wait.UntilAsync(() => main.Sessions.Any(c => c.Id == "third"), "the new card");
        ui.Post(() => main.SortIndex = (int)SessionSort.Recent);
        ui.Post(() => Card("asking").Row!.TogglePin());
        ui.Post(() => Card("old").Row!.TogglePin());
        Assert.Equal(["asking", "old", "third"], Order());
        TestUi.Read(() => Card("third").Editing = true);

        // Most recent would put "old" first among the pinned, but someone is typing.
        await host.SendAsync(Events.SessionUpsert, Make.Session("old", response: "Later.", updated: Make.T0.AddMinutes(9), turns: 2));
        await Wait.UntilAsync(() => Card("old").Response == "Later.", "the update");

        Assert.Equal(["asking", "old", "third"], Order());
        TestUi.Read(() =>
        {
            Assert.Equal("Pinned", Card("asking").GroupHeader);
            Assert.Null(Card("old").GroupHeader);
            Assert.Equal("Sessions", Card("third").GroupHeader);
            return true;
        });
    }

    [Fact]
    public async Task A_seen_mark_that_cannot_be_written_at_the_next_tick_turns_the_list_to_most_recent()
    {
        await SnapshotAsync();
        var folder = Path.Combine(Path.GetTempPath(), "abo-" + Guid.NewGuid().ToString("N")[..8]);
        var file = Path.Combine(folder, "order.json");
        try
        {
            var cards = new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection };
            var other = TestUi.Read(() => new MainViewModel(connection, cards, new UsageViewModel(), order: new SessionOrder(file)) { Time = clock });
            var told = 0;
            other.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.SortIndex)) { told++; } };
            File.Delete(file);
            Directory.CreateDirectory(file);

            // An open row's update is only marked seen: nothing is written, nothing fails yet. Open is
            // the selected row (#180).
            ui.Post(() => other.Selected = other.Sessions.Single(c => c.Id == "old"));
            await host.SendAsync(Events.SessionUpsert, Make.Session("old", updated: Make.T0.AddMinutes(9)) with { Activity = new() { Response = "Later.", ResponseTurn = "reply-write-failure", TurnCount = 2 } });
            await Wait.UntilAsync(() => other.Sessions.Single(c => c.Id == "old").Response == "Later.", "the update");
            Assert.Equal((int)SessionSort.Yours, TestUi.Read(() => other.SortIndex));
            Assert.Equal(["asking", "old"], TestUi.Read<string[]>(() => [.. other.Sessions.Select(c => c.Id)]));

            // Through the next sweep, five seconds on (#7700).
            for (var i = 0; i < 6; i++) { TestUi.Read(() => { clock.Advance(TimeSpan.FromSeconds(1)); other.Tick(); return 0; }); }

            TestUi.Read(() =>
            {
                Assert.Equal((int)SessionSort.Recent, other.SortIndex);
                Assert.True(told > 0);
                Assert.Equal(["old", "asking"], other.Sessions.Select(c => c.Id));
                return true;
            });
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task The_sort_picker_says_most_recent_once_the_order_can_no_longer_be_saved()
    {
        await SnapshotAsync();
        var folder = Path.Combine(Path.GetTempPath(), "abo-" + Guid.NewGuid().ToString("N")[..8]);
        var file = Path.Combine(folder, "order.json");
        try
        {
            var cards = new CardContext { Deliveries = new Deliveries(connection, ui), Folds = new FoldStore(null), Capabilities = () => connection.Capabilities, Host = connection };
            var other = TestUi.Read(() => new MainViewModel(connection, cards, new UsageViewModel(), order: new SessionOrder(file)));
            Assert.Equal((int)SessionSort.Yours, TestUi.Read(() => other.SortIndex));
            var told = 0;
            other.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.SortIndex)) { told++; } };

            // The file's place taken by a folder: the next save fails. A pin saves at once.
            File.Delete(file);
            Directory.CreateDirectory(file);
            ui.Post(() => other.Sessions.Single(c => c.Id == "old").Row!.TogglePin());

            TestUi.Read(() =>
            {
                Assert.Equal((int)SessionSort.Recent, other.SortIndex);
                Assert.True(told > 0);
                return true;
            });
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task No_card_moves_while_someone_is_typing_in_any_card()
    {
        await SnapshotAsync();
        // Most recent: the only order in which an update moves a card.
        ui.Post(() => main.SortIndex = (int)SessionSort.Recent);
        TestUi.Read(() => main.Sessions.Single(c => c.Id == "asking").Editing = true);

        await host.SendAsync(Events.SessionUpsert, Make.Session("old", status: SessionStatus.Working, updated: Make.T0.AddMinutes(2)));
        await Wait.UntilAsync(() => main.Sessions.Single(c => c.Id == "old").Session.Status == SessionStatus.Working, "the update");

        Assert.Equal(["asking", "old"], Order());
    }

    // #7700: off screen the app has no clock of its own; it wakes for a toast when one is due, and for nothing else.
    [Fact]
    public async Task Off_screen_the_app_wakes_only_when_a_toast_is_due()
    {
        await SnapshotAsync();
        var told = 0;
        TestUi.Read(() => { main.OnScreen = false; main.DueChanged += () => told++; return 0; });
        Assert.Equal(TimeSpan.FromSeconds(2), TestUi.Read(() => main.NextDue));

        clock.Advance(TimeSpan.FromSeconds(2));
        TestUi.Read(() => { main.Tick(); return 0; });
        lock (shown) { Assert.Single(shown); }
        Assert.Null(TestUi.Read(() => main.NextDue));

        await host.SendAsync(Events.SessionUpsert, Make.Session("old", question: Make.Choice(), updated: Make.T0.AddMinutes(2)));
        await Wait.UntilAsync(() => main.Sessions.Single(c => c.Id == "old").Question is not null, "the new question");
        Assert.True(TestUi.Read(() => told) > 0);
        Assert.Equal(TimeSpan.FromSeconds(2), TestUi.Read(() => main.NextDue));
        clock.Advance(TimeSpan.FromSeconds(2));
        TestUi.Read(() => { main.Tick(); return 0; });
        lock (shown) { Assert.Equal(2, shown.Count); }
    }

    // Idle off screen (no timer), a sign-in that comes due arms the timer at once and is toasted on that wake.
    [Fact]
    public async Task Off_screen_and_idle_a_sign_in_arms_the_timer_and_is_toasted_on_that_wake()
    {
        await SnapshotAsync();
        clock.Advance(ToastPlanner.QuestionDelay);
        TestUi.Read(() => { main.Tick(); main.OnScreen = false; return 0; });
        lock (shown) { shown.Clear(); }
        Assert.Null(TestUi.Read(() => main.NextDue));
        var told = 0;
        TestUi.Read(() => { main.DueChanged += () => told++; return 0; });

        var needing = JsonSerializer.SerializeToNode(Make.Session("old", response: "Earlier.", updated: Make.T0.AddMinutes(2)), ProtocolJson.Options)!.AsObject();
        needing["attention"] = new System.Text.Json.Nodes.JsonObject { ["kind"] = "signInNeeded", ["agent"] = "copilot", ["account"] = "octo" };
        await host.SendAsync(Events.SessionUpsert, needing);
        await Wait.UntilAsync(() => AuthState.Of(main.Sessions.Single(c => c.Id == "old").Session) is not null, "the sign-in");

        Assert.True(TestUi.Read(() => told) > 0);
        Assert.Equal(TimeSpan.Zero, TestUi.Read(() => main.NextDue));
        TestUi.Read(() => { main.Tick(); return 0; });
        lock (shown) { Assert.Contains(shown, t => t.Tag.StartsWith("signin:", StringComparison.Ordinal)); }
    }

    // A finished turn's toast, off screen, is raised on its due second, as the 1 s tick raised it.
    [Fact]
    public async Task Off_screen_a_finished_turn_is_toasted_no_later_than_the_tick_toasted_it()
    {
        await SnapshotAsync();
        clock.Advance(ToastPlanner.QuestionDelay);
        TestUi.Read(() => { main.Tick(); main.OnScreen = false; return 0; });
        lock (shown) { shown.Clear(); }

        await host.SendAsync(Events.SessionUpsert, Make.Session("old", status: SessionStatus.Working, updated: Make.T0.AddMinutes(2)));
        await Wait.UntilAsync(() => main.Sessions.Single(c => c.Id == "old").Session.Status == SessionStatus.Working, "the turn");
        await host.SendAsync(Events.SessionUpsert, Make.Session("old", response: "Done now.", turns: 2, updated: Make.T0.AddMinutes(3)));
        await Wait.UntilAsync(() => main.Sessions.Single(c => c.Id == "old").Session.Activity.TurnCount == 2, "the finished turn");
        Assert.Equal(ToastPlanner.FinishedDelay, TestUi.Read(() => main.NextDue));
        clock.Advance(ToastPlanner.FinishedDelay);
        TestUi.Read(() => { main.Tick(); return 0; });
        lock (shown) { Assert.Single(shown); }
    }

    // However far off the next toast, the app off screen sleeps until it is due, not on a ceiling: resume and a
    // wall-clock change re-arm the timer (#7700).
    [Fact]
    public async Task Off_screen_the_app_sleeps_until_the_next_toast_however_far_off()
    {
        await SnapshotAsync();
        var needing = JsonSerializer.SerializeToNode(Make.Session("old", response: "Earlier.", updated: Make.T0.AddMinutes(2)), ProtocolJson.Options)!.AsObject();
        needing["attention"] = new System.Text.Json.Nodes.JsonObject { ["kind"] = "signInNeeded", ["agent"] = "copilot", ["account"] = "octo" };
        await host.SendAsync(Events.SessionUpsert, needing);
        await Wait.UntilAsync(() => AuthState.Of(main.Sessions.Single(c => c.Id == "old").Session) is not null, "the sign-in");
        clock.Advance(ToastPlanner.QuestionDelay);
        TestUi.Read(() => { main.Tick(); main.OnScreen = false; return 0; });
        lock (shown) { Assert.Contains(shown, t => t.Tag.StartsWith("signin:", StringComparison.Ordinal)); }

        Assert.Equal(ToastPlanner.SignInRepeat, TestUi.Read(() => main.NextDue));
    }

    // Off screen, a session of a sign-in group that ends changes the toast's count now: the timer is re-armed.
    [Fact]
    public async Task Off_screen_a_session_leaving_a_sign_in_group_rearms_the_timer()
    {
        await SnapshotAsync();
        foreach (var id in new[] { "old", "asking" })
        {
            var needing = JsonSerializer.SerializeToNode(Make.Session(id, response: "Earlier.", updated: Make.T0.AddMinutes(2)), ProtocolJson.Options)!.AsObject();
            needing["attention"] = new System.Text.Json.Nodes.JsonObject { ["kind"] = "signInNeeded", ["agent"] = "copilot", ["account"] = "octo" };
            await host.SendAsync(Events.SessionUpsert, needing);
            await Wait.UntilAsync(() => AuthState.Of(main.Sessions.Single(c => c.Id == id).Session) is not null, "the sign-in");
        }
        clock.Advance(ToastPlanner.QuestionDelay);
        TestUi.Read(() => { main.Tick(); main.OnScreen = false; return 0; });
        var told = 0;
        TestUi.Read(() => { main.DueChanged += () => told++; return 0; });

        await host.SendAsync(Events.SessionRemove, new SessionRemoved("asking"));
        await Wait.UntilAsync(() => main.Sessions.All(c => c.Id != "asking"), "the removal");

        Assert.True(TestUi.Read(() => told) > 0, "the count change is due now, not at the old timer");
        Assert.Equal(TimeSpan.Zero, TestUi.Read(() => main.NextDue));
    }

    // Back on screen, what moved with the clock while it was away is drawn at once, not at the next tick.
    [Fact]
    public async Task Back_on_screen_the_cards_times_are_current_at_once()
    {
        await SnapshotAsync();
        TestUi.Read(() => { main.OnScreen = false; return 0; });
        clock.Advance(TimeSpan.FromMinutes(30));

        TestUi.Read(() => { main.OnScreen = true; return 0; });
        Assert.Equal($"updated {Words.Ago(Make.T0, clock.GetUtcNow())}", TestUi.Read(() => main.Sessions.Single(c => c.Id == "old").UpdatedText));
        // The next sweep, five seconds on (#7700).
        Assert.Equal(TimeSpan.FromSeconds(5), TestUi.Read(() => main.NextDue));
    }

    // Idle off screen the timer is stopped; a catch-up that throws on the way back must still re-arm it.
    [Fact]
    public async Task Back_on_screen_the_timer_is_rearmed_even_when_catching_up_throws()
    {
        await SnapshotAsync();
        clock.Advance(ToastPlanner.QuestionDelay);
        TestUi.Read(() => { main.Tick(); main.OnScreen = false; return 0; });
        Assert.Null(TestUi.Read(() => main.NextDue));
        var told = 0;
        TestUi.Read(() =>
        {
            main.DueChanged += () => told++;
            main.Sessions.Single(c => c.Id == "old").PropertyChanged += (_, _) => throw new InvalidOperationException("a binding failed");
            return 0;
        });
        clock.Advance(TimeSpan.FromMinutes(30));

        Assert.Throws<InvalidOperationException>(() => TestUi.Read(() => { main.OnScreen = true; return 0; }));
        Assert.Equal(1, TestUi.Read(() => told));
        Assert.Equal(TimeSpan.FromSeconds(5), TestUi.Read(() => main.NextDue));
    }

    // Minimised for ten minutes while a session works (#7700, the #2316 gate): the app's due timer is never armed,
    // so the UI thread is not woken by any of its jobs; shown again, it is current at once and sweeps on its schedule.
    [Fact]
    public async Task Minimised_ten_minutes_with_a_session_working_the_due_timer_is_never_armed()
    {
        await SnapshotAsync();
        clock.Advance(ToastPlanner.QuestionDelay);
        TestUi.Read(() => { main.Tick(); main.OnScreen = false; return 0; });
        var armed = false;
        var arms = 0;
        var due = new DueTimerPolicy(clock, () => TestUi.Read(() => main.NextDue), () => armed, _ => { armed = true; arms++; }, () => armed = false);
        TestUi.Read(() => { main.DueChanged += () => due.Arm(force: false); return 0; });
        due.Arm(force: true);

        var end = clock.GetUtcNow() + TimeSpan.FromMinutes(10);
        for (var n = 1; clock.GetUtcNow() < end; n++)
        {
            var at = clock.GetUtcNow();
            await host.SendAsync(Events.SessionUpsert, Make.Session("old", status: SessionStatus.Working, response: $"Step {n}.", updated: at));
            await Wait.UntilAsync(() => main.Sessions.Single(c => c.Id == "old").Session.UpdatedAt == at, $"update {n}");
            clock.Advance(TimeSpan.FromSeconds(30));
        }

        Assert.Equal(0, arms);
        TestUi.Read(() => { main.OnScreen = true; return 0; });
        Assert.Equal($"updated {Words.Ago(end - TimeSpan.FromSeconds(30), clock.GetUtcNow())}", TestUi.Read(() => main.Sessions.Single(c => c.Id == "old").UpdatedText));
        Assert.Equal(TimeSpan.FromSeconds(5), TestUi.Read(() => main.NextDue));
    }

    // A view's bindings off screen (#7700): stopped, kept stopped through an update, and brought up to date once
    // as it is shown, unless it is not loaded, when it updates them itself as it loads.
    [Fact]
    public void A_views_bindings_stop_off_screen_and_catch_up_once_when_shown()
    {
        var log = new List<string>();
        var live = true;
        var bindings = new ShownBindings(() => log.Add("update"), () => log.Add("stop"), () => live);

        bindings.Shown = false;
        bindings.Update();
        bindings.Shown = false;
        bindings.Shown = true;
        Assert.Equal(["stop", "update", "stop", "update"], log);

        log.Clear();
        live = false;
        bindings.Shown = false;
        bindings.Shown = true;
        bindings.Update();
        Assert.Equal(["update"], log);
    }

    // Idle on screen the app wakes for each job's due time, not every second (#7700): the 1 s tick woke it
    // 60 times a minute; the sweep is every five seconds.
    [Fact]
    public async Task Idle_on_screen_the_app_wakes_for_the_sweep_not_every_second()
    {
        await SnapshotAsync();
        clock.Advance(ToastPlanner.QuestionDelay);
        TestUi.Read(() => { main.Tick(); return 0; });
        var wakes = 0;
        var until = clock.GetUtcNow() + TimeSpan.FromMinutes(1);
        while (clock.GetUtcNow() < until)
        {
            var wait = TestUi.Read(() => main.NextDue) ?? TimeSpan.FromMinutes(1);
            clock.Advance(wait < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : wait);
            TestUi.Read(() => { main.Tick(); return 0; });
            wakes++;
        }
        Assert.InRange(wakes, 11, 13);
    }

    // Idle on screen with nothing working the sweep wakes when a card's words next change, not every five seconds
    // (#7700), and no text is staler than the five-second sweep left it; a session that starts working brings it back.
    [Fact]
    public async Task Idle_on_screen_with_nothing_working_the_sweep_wakes_only_when_words_change()
    {
        await SnapshotAsync();
        await host.SendAsync(Events.SessionUpsert, Make.Session("asking", response: "Done.", updated: Make.T0.AddMinutes(1)));
        await Wait.UntilAsync(() => TestUi.Read(() => main.NeedsYou.Count) == 0, "the question answered");
        TestUi.Read(() => { main.Tick(); return 0; });
        var wakes = 0;
        var until = clock.GetUtcNow() + TimeSpan.FromMinutes(10);
        while (clock.GetUtcNow() < until)
        {
            var wait = TestUi.Read(() => main.NextDue) ?? TimeSpan.FromMinutes(1);
            clock.Advance(wait < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : wait);
            TestUi.Read(() => { main.Tick(); return 0; });
            wakes++;
            Assert.Equal($"updated {Words.Ago(Make.T0, clock.GetUtcNow())}", TestUi.Read(() => main.Sessions.Single(c => c.Id == "old").UpdatedText));
        }
        Assert.InRange(wakes, 1, 40);

        await host.SendAsync(Events.SessionUpsert, Make.Session("old", status: SessionStatus.Working, updated: clock.GetUtcNow()));
        await Wait.UntilAsync(() => TestUi.Read(() => main.Sessions.Single(c => c.Id == "old").Session.Status) == SessionStatus.Working, "working");
        TestUi.Read(() => { main.Tick(); return 0; });
        Assert.True(TestUi.Read(() => main.NextDue) <= TimeSpan.FromSeconds(5));
    }

    // Whether text drawn now is what the clock read at most five seconds ago: the sweep's staleness and no more (#7700).
    internal static bool Fresh(string drawn, Func<DateTimeOffset, string> words, DateTimeOffset now) =>
        Enumerable.Range(0, 51).Any(k => words(now - TimeSpan.FromMilliseconds(100 * k)) == drawn);

    async Task IdleAsync()
    {
        await SnapshotAsync();
        await host.SendAsync(Events.SessionUpsert, Make.Session("asking", response: "Done.", updated: Make.T0.AddMinutes(1)));
        await Wait.UntilAsync(() => TestUi.Read(() => main.NeedsYou.Count) == 0, "the question answered");
    }

    // Choosing a delegate re-arms the timer (#7700): its detail is then fetched again, and its time counted, at the
    // sweep, not at an idle wake a minute off.
    [Fact]
    public async Task Choosing_a_delegate_rearms_the_due_timer()
    {
        await IdleAsync();
        var longAgo = Make.T0 - TimeSpan.FromDays(3);
        await host.SendAsync(Events.SessionUpsert, Make.Session("old", updated: Make.T0) with
        {
            Subagents = [new Subagent { Id = "d1", Kind = SubagentKind.Background, Status = SubagentStatus.Ended, Outcome = SubagentOutcome.Done, StartedAt = longAgo - TimeSpan.FromHours(1), EndedAt = longAgo }],
        });
        var card = main.Sessions.Single(c => c.Id == "old");
        await Wait.UntilAsync(() => TestUi.Read(() => card.Delegates.Events.Count) == 1, "the delegate listed");
        // Past every card's seconds: nothing on screen moves for a while.
        clock.Advance(TimeSpan.FromMinutes(3));
        TestUi.Read(() => { main.Tick(); return 0; });
        for (var i = 0; i < 5 && TestUi.Read(() => main.NextDue) is { } wait && wait <= TimeSpan.FromSeconds(5); i++)
        {
            clock.Advance(wait);
            TestUi.Read(() => { main.Tick(); return 0; });
        }
        Assert.True(TestUi.Read(() => main.NextDue) > TimeSpan.FromSeconds(5));
        var told = 0;
        TestUi.Read(() => { main.DueChanged += () => told++; return 0; });

        TestUi.Read(() => { card.Delegates.Select("d1"); return 0; });

        Assert.True(TestUi.Read(() => told) > 0);
        Assert.True(TestUi.Read(() => main.NextDue) <= TimeSpan.FromSeconds(5));
    }

    // Needs you hides the ended rows, so their clocks arm nothing; cleared, they are shown again and the timer is armed for them at once
    // (#10047 CCR), never left at a deadline set while they were hidden.
    [Fact]
    public async Task Clearing_the_needs_you_filter_rearms_the_due_timer_for_the_ended_rows()
    {
        await IdleAsync();
        await host.SendAsync(Events.SessionUpsert, Make.Session("gone", updated: Make.T0));
        await Wait.UntilAsync(() => main.Sessions.Any(c => c.Id == "gone"), "the session");
        // Off the cards' minutes too.
        clock.Advance(TimeSpan.FromSeconds(23));
        var endedAt = clock.GetUtcNow();
        await host.SendAsync(Events.SessionRemove, new SessionRemoved("gone"));
        await Wait.UntilAsync(() => main.Sessions.All(c => c.Id != "gone"), "the removal");
        TestUi.Read(() => { main.NeedsYouFilter = true; return 0; });
        // Past every card's seconds and the ended row's first minutes: nothing shown moves for a while. Off the row's
        // minute, so the deadlines armed from here fall between its turns.
        clock.Advance(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(17));
        TestUi.Read(() => { main.Tick(); return 0; });
        for (var i = 0; i < 5 && TestUi.Read(() => main.NextDue) is { } wait && wait <= TimeSpan.FromSeconds(5); i++)
        {
            clock.Advance(wait);
            TestUi.Read(() => { main.Tick(); return 0; });
        }
        // Until the hidden row's "ended 4m ago" is due before the timer armed while it was hidden.
        TimeSpan ShownChange() => Words.NextChange(endedAt, clock.GetUtcNow()) - clock.GetUtcNow();
        for (var i = 0; i < 10 && TestUi.Read(() => main.NextDue) is { } wait && ShownChange() >= wait - TimeSpan.FromSeconds(2); i++)
        {
            clock.Advance(wait);
            TestUi.Read(() => { main.Tick(); return 0; });
        }
        var before = TestUi.Read(() => main.NextDue);
        var shown = ShownChange();
        Assert.True(before > TimeSpan.FromSeconds(5) && shown < before - TimeSpan.FromSeconds(1), $"armed {before}, ended row {shown}");
        var told = 0;
        TestUi.Read(() => { main.DueChanged += () => told++; return 0; });

        TestUi.Read(() => { main.NeedsYouFilter = false; return 0; });

        Assert.True(TestUi.Read(() => told) > 0);
        Assert.Equal(shown, TestUi.Read(() => main.NextDue));
    }

    // A delegate's "· 2s" since it reported back, or since it started while not yet reported, counts in seconds: the
    // card's next time change is never later than either label next reads differently (#7700), though "finished
    // just now" beside the first reads the same for ten.
    [Fact]
    public async Task A_delegates_time_since_it_reported_back_or_started_wakes_the_sweep_as_it_changes()
    {
        await IdleAsync();
        var at = clock.GetUtcNow();
        var ended = at - TimeSpan.FromSeconds(2);
        var started = at - TimeSpan.FromSeconds(1);
        await host.SendAsync(Events.SessionUpsert, Make.Session("old", updated: Make.T0) with
        {
            Subagents =
            [
                new Subagent { Id = "d1", Kind = SubagentKind.Background, Status = SubagentStatus.Ended, Outcome = SubagentOutcome.Done, StartedAt = ended - TimeSpan.FromMinutes(1), EndedAt = ended },
                new Subagent { Id = "d2", Kind = SubagentKind.Background, Status = SubagentStatus.Idle, StartedAt = started },
            ],
        });
        var card = main.Sessions.Single(c => c.Id == "old");
        await Wait.UntilAsync(() => TestUi.Read(() => card.Delegates.Events.Count) == 2, "the delegates listed");
        string Labels(DateTimeOffset t) => $"{Words.Duration(ended, t)}|{Words.Duration(started, t)}";
        for (var now = at; now < at + TimeSpan.FromMinutes(3); now += TimeSpan.FromMilliseconds(250))
        {
            var next = TestUi.Read(() => card.Delegates.NextChange(now));
            Assert.NotNull(next);
            var drawn = Labels(now);
            for (var t = now; t < next; t += TimeSpan.FromMilliseconds(250)) { Assert.Equal(drawn, Labels(t)); }
        }
    }
    // An age reads differently first at the time NextAgeChange gives (#7700).
    [Fact]
    public void An_age_changes_next_when_NextAgeChange_says()
    {
        var at = Make.T0;
        foreach (var gone in new[] { 0, 30, 59, 60, 61, 3599, 3600, 86399, 86400, 3 * 86400 + 7 })
        {
            var now = at.AddSeconds(gone);
            var next = Words.NextAgeChange(at, now);
            Assert.True(next > now, $"{gone}s");
            Assert.Equal(Words.Age(at, now), Words.Age(at, next - TimeSpan.FromTicks(1)));
            Assert.NotEqual(Words.Age(at, now), Words.Age(at, next));
        }
    }
    // A last-seen or card time is redrawn when its words next change, not on a guess (#7700).
    [Fact]
    public void A_times_words_change_next_when_NextChange_says()
    {
        var at = Make.T0;
        foreach (var gone in new[] { 3, 9, 10, 45, 59, 60, 61, 3599, 3600, 47 * 3600 + 30, 48 * 3600, 5 * 86400 + 7 })
        {
            var now = at.AddSeconds(gone);
            var next = Words.NextChange(at, now);
            Assert.True(next > now, $"{gone}s");
            Assert.Equal(Words.Ago(at, now), Words.Ago(at, next - TimeSpan.FromTicks(1)));
            Assert.NotEqual(Words.Ago(at, now), Words.Ago(at, next));
        }
    }

    [Fact]
    public async Task A_question_pending_when_the_app_connects_is_toasted_but_a_turn_finished_before_is_not()
    {
        await SnapshotAsync();
        await Wait.UntilAsync(() =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            ui.Post(main.Tick);
            lock (shown) { return shown.Count == 1; }
        }, "the question's toast");

        clock.Advance(TimeSpan.FromSeconds(5));
        ui.Post(main.Tick);
        var toast = Assert.Single(shown);
        Assert.Equal(ToastPlanner.Tag("asking"), toast.Tag);

        await host.SendAsync(Events.SessionUpsert, Make.Session("old", status: SessionStatus.Working, updated: Make.T0.AddMinutes(2)));
        await host.SendAsync(Events.SessionUpsert, Make.Session("old", status: SessionStatus.Idle, response: "Done.", updated: Make.T0.AddMinutes(3), turns: 2));
        // A second at a time: the finished turn is due three seconds after the planner hears of
        // it, which is a moment after the card does.
        await Wait.UntilAsync(() =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            ui.Post(main.Tick);
            lock (shown) { return shown.Count == 2; }
        }, "the finished toast");
        Assert.Contains("finished", shown[1].Xml);
    }

    [Fact]
    public async Task A_session_asked_for_before_it_arrives_opens_when_it_does()
    {
        var opened = new List<string>();
        main.OpenRequested += c => opened.Add(c.Id);
        await SnapshotAsync();
        // On the UI thread, as a toast click or the tray asks.
        ui.Post(() => main.Open("later"));
        Assert.Empty(opened);
        await host.SendAsync(Events.SessionUpsert, Make.Session("later", updated: Make.T0.AddMinutes(5)));
        await Wait.UntilAsync(() => opened.Count == 1, "the session to open");
        Assert.Equal(["later"], opened);

        ui.Post(() => main.Open("old"));
        Assert.Equal(["later", "old"], opened);
        Assert.Same(Card("old"), TestUi.Read(() => main.Selected));
    }

    [Fact]
    public async Task A_session_a_toast_opens_takes_keyboard_focus_whether_it_is_there_already_or_arrives_later()
    {
        // As Needs you's open does: the session view puts it on the question's heading, never on
        // an answer (#484). A search or the list opening one asks for none.
        await SnapshotAsync();
        ui.Post(() => main.Open(null, "asking", focus: true));
        Assert.True(TestUi.Read(() => Card("asking").WantsFocus));

        ui.Post(() => main.Open(null, "later", focus: true));
        await host.SendAsync(Events.SessionUpsert, Make.Session("later", updated: Make.T0.AddMinutes(5)));
        await Wait.UntilAsync(() => TestUi.Read(() => main.Selected?.Id == "later"), "the session to open");
        Assert.True(TestUi.Read(() => Card("later").WantsFocus));

        ui.Post(() => main.Open("old"));
        Assert.False(TestUi.Read(() => Card("old").WantsFocus));
    }

    [Fact]
    public async Task Search_finds_sessions_holding_every_word_typed_in_their_title_repository_or_branch_titles_starting_with_it_first()
    {
        await SnapshotAsync();
        await host.SendAsync(Events.SessionUpsert, Make.Session("plan", title: "Plan migration to Windows app", updated: Make.T0.AddMinutes(3)));
        await Wait.UntilAsync(() => main.Sessions.Count == 3, "the first new card");
        await host.SendAsync(Events.SessionUpsert, Make.Session("fix", title: "Fix the plan banner", updated: Make.T0.AddMinutes(4)) with { Repository = "danswett/agent-ha-bridge", Branch = "fix/banner" });
        await Wait.UntilAsync(() => main.Sessions.Count == 4, "the second new card");
        Assert.Equal(["fix", "plan", "asking", "old"], Order());

        IReadOnlyList<SearchHit> Find(string q) => TestUi.Read(() => main.Search(q));
        // A title starting with the words comes before one only holding them, however the list has them.
        Assert.Equal(["plan", "fix"], Find("plan").Select(h => h.SessionId));
        Assert.Equal(["plan", "fix"], Find("PLAN").Select(h => h.SessionId));
        Assert.Equal(["plan"], Find("migration").Select(h => h.SessionId));
        Assert.Equal(["fix"], Find("plan ha-bridge").Select(h => h.SessionId));
        Assert.Equal(["fix"], Find("fix/").Select(h => h.SessionId));
        Assert.Empty(Find("plan nowhere"));
        Assert.Empty(Find("   "));
        var plain = Find("a session");
        Assert.Equal(["asking", "old"], plain.Select(h => h.SessionId));
        Assert.All(plain, h => Assert.Equal(("A session", "danswett/agent-bridge", (string?)null), (h.Title, h.Detail, h.Machine)));
    }

    // Owner request 09:33 PT Nov 24: search finds a session by its id too, the full GUID or any prefix of 4 or more hex characters, in any case,
    // with or without dashes. A match on the id shows the session even when no word of its title matches; fewer than 4 characters match names only.
    [Fact]
    public async Task Search_also_finds_a_session_by_its_id_a_full_guid_or_a_prefix_of_four_or_more_hex_characters_any_case_with_or_without_dashes()
    {
        await SnapshotAsync();
        const string guid = "0287fdf0-1a2b-4c3d-8e9f-0123456789ab";
        await host.SendAsync(Events.SessionUpsert, Make.Session(guid, title: "Zebra planning", updated: Make.T0.AddMinutes(3)));
        await Wait.UntilAsync(() => main.Sessions.Count == 3, "the new card");
        IReadOnlyList<SearchHit> Find(string q) => TestUi.Read(() => main.Search(q));

        foreach (var query in new[] { guid, guid.ToUpperInvariant(), guid.Replace("-", ""), "0287fdf0", "0287FDF0", "0287-fdf0", "0287-FDF0-1a2b", "0287", "0287fd" })
        {
            Assert.Equal([guid], Find(query).Select(h => h.SessionId));        // the name matches none of these words
        }
        // Fewer than 4 characters, a prefix the id does not start with, and a query longer than an id match nothing by id.
        foreach (var query in new[] { "0", "02", "028", "8700", "fdf0", "0287fdf1", guid + "c", "0287 fdf0" }) { Assert.Empty(Find(query)); }
        Assert.Empty(Find("askin"));                                       // not hex: never an id match, though "asking" starts with it
        // The name still matches as before, and a title match is not lost to the id rule.
        Assert.Equal([guid], Find("zebra").Select(h => h.SessionId));
        Assert.Equal([guid], Find("ZEBRA plan").Select(h => h.SessionId));
        Assert.Equal(["asking", "old"], Find("a session").Select(h => h.SessionId));
    }

    [Fact]
    public async Task Search_lists_the_session_whose_id_the_query_names_first_so_newer_title_matches_never_push_it_past_the_cap()
    {
        await SnapshotAsync();
        const string guid = "cafe2026-1a2b-4c3d-8e9f-0123456789ab";
        await host.SendAsync(Events.SessionUpsert, Make.Session(guid, title: "Zebra planning", updated: Make.T0.AddMinutes(1)));
        for (var i = 0; i < 8; i++)
        {
            await host.SendAsync(Events.SessionUpsert, Make.Session($"note{i}", title: $"cafe2026 notes {i}", updated: Make.T0.AddMinutes(2 + i)));
        }
        await Wait.UntilAsync(() => main.Sessions.Count == 11, "the new cards");

        var found = TestUi.Read(() => main.Search("cafe2026")).Select(h => h.SessionId).ToList();

        Assert.Equal([guid, "note7", "note6", "note5", "note4", "note3", "note2", "note1"], found);
    }

    [Fact]
    public async Task Choosing_a_search_result_opens_its_session_as_a_toast_click_does()
    {
        var opened = new List<string>();
        main.OpenRequested += c => opened.Add(c.Id);
        await SnapshotAsync();

        ui.Post(() => main.Open(main.Search("session").First(h => h.SessionId == "old")));
        await Wait.UntilAsync(() => opened.Count == 1, "the session to open");
        Assert.Equal(["old"], opened);
        Assert.Same(Card("old"), TestUi.Read(() => main.Selected));
    }
}
