using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #1618 G5b: a row's menu moves its session into a group, makes a new group for it, or takes it out (ui.md Groups).
public sealed class GroupMenuTests
{
    readonly FakeTimeProvider clock = new(Make.T0);
    readonly LockedDispatcher ui = new();

    HostConnection Host() => new(_ => Task.FromException<AgentBridge.Local.LocalChannel>(new InvalidOperationException("Offline test")), ui);

    MainViewModel Show(HostConnection local, params string[] ids)
    {
        var machine = new Machine(Machine.LocalKey, local, new CardContext { Host = local, Deliveries = new Deliveries(local, ui), Folds = new FoldStore(null), Capabilities = () => local.Capabilities });
        var main = new MainViewModel(machine, new UsageViewModel(clock), order: new SessionOrder(null, clock));
        local.Sessions.BeginSnapshot();
        foreach (var id in ids) { local.Sessions.Upsert(Make.Session(id)); }
        local.Sessions.EndSnapshot();
        return main;
    }

    static SessionCardViewModel Card(MainViewModel main, string id) => main.AllCards.Single(c => c.Id == id);
    static GroupHeader Header(MainViewModel main, string id) => main.Sessions.SelectMany(c => c.GroupHeaders).Concat(main.TrailingGroupHeaders).Single(h => h.Id == id);

    [Fact]
    public async Task A_row_moved_or_unpinned_into_a_collapsed_group_sends_focus_to_its_header_which_names_the_group()
    {
        await using var local = Host();
        var main = Show(local, "a", "b", "c");
        var work = main.CreateGroup("Work");
        main.SetGroupCollapsed(work, true);
        var a = Card(main, "a");
        a.WantsRowFocus = true;
        a.Row!.MoveToGroup(work);
        Assert.False(a.WantsRowFocus);
        Assert.Equal("Moved to Work", Header(main, work).Focus);
        Header(main, work).Actions!.TookFocus();
        main.SetPinned(Card(main, "b"), true);  // anything that draws the list again: the request is gone
        Assert.Null(Header(main, work).Focus);
        main.MoveToGroup(Card(main, "b"), work);  // pinned, so still shown
        var b = Card(main, "b");
        b.WantsRowFocus = true;
        b.Row!.TogglePin();
        Assert.False(b.WantsRowFocus);
        Assert.Equal("Unpinned into Work", Header(main, work).Focus);
    }

    [Fact]
    public async Task A_header_that_took_focus_keeps_it_through_updates_until_focus_leaves_and_its_row_is_named_to_bring_it_into_view()
    {
        await using var local = Host();
        var main = Show(local, "a", "b", "c");
        var work = main.CreateGroup("Work");
        main.SetGroupCollapsed(work, true);
        var a = Card(main, "a");
        a.WantsRowFocus = true;
        a.Row!.MoveToGroup(work);
        Assert.Same(main.Sessions.Single(c => c.GroupHeaders.Any(h => h.Id == work)), main.HeaderFocusRow);  // drawn, if far off
        Header(main, work).Actions!.TookFocus();
        local.Sessions.Upsert(Make.Session("c", response: "news"));  // drawn again: focus stays, not said again
        Assert.Equal("", Header(main, work).Focus);
        Header(main, work).Actions!.LostFocus();
        local.Sessions.Upsert(Make.Session("c", response: "more"));
        Assert.Null(Header(main, work).Focus);
        Assert.Null(main.HeaderFocusRow);
    }

    [Fact]
    public async Task A_stale_header_snapshot_cannot_request_focus_after_focus_leaves_without_a_redraw()
    {
        await using var local = Host();
        var main = Show(local, "a", "b");
        var work = main.CreateGroup("Work");
        main.SetGroupCollapsed(work, true);
        var a = Card(main, "a");
        a.WantsRowFocus = true;
        a.Row!.MoveToGroup(work);
        var snapshot = Header(main, work);
        var actions = snapshot.Actions!;
        Assert.True(actions.FocusRequested);
        Assert.Equal("Moved to Work", actions.TookFocus());
        Assert.Equal("", actions.TookFocus());  // queued again from the same snapshot: no repeated announcement
        actions.LostFocus();
        Assert.Same(snapshot, Header(main, work));  // a recycled view still holds this record
        Assert.NotNull(snapshot.Focus);
        Assert.False(actions.FocusRequested);
        Assert.Null(actions.TookFocus());
    }

    [Fact]
    public async Task Rename_from_the_header_uses_the_new_group_rules_and_allows_its_own_name()
    {
        await using var local = Host();
        var main = Show(local, "a");
        var work = main.CreateGroup("Work");
        main.CreateGroup("Home");
        var actions = Header(main, work).Actions!;
        Assert.NotNull(actions.RenameProblem("home"));
        Assert.NotNull(actions.RenameProblem("  "));
        Assert.Null(actions.RenameProblem("WORK"));
        actions.Rename(" Team ");
        Assert.Equal(("Team · 0", ""), (Header(main, work).Text, Header(main, work).Focus));  // it keeps focus as it is drawn again
    }

    [Fact]
    public async Task Delete_from_the_header_moves_its_rows_to_Sessions_keeps_pins_and_gives_focus_to_the_first_moved_row()
    {
        await using var local = Host();
        var main = Show(local, "a", "b", "c", "d");
        var work = main.CreateGroup("Work");
        foreach (var id in new[] { "c", "b", "a" }) { main.MoveToGroup(Card(main, id), work); }
        main.SetPinned(Card(main, "c"), true);
        Assert.Equal("Work deleted. 2 sessions moved to Sessions", Header(main, work).Actions!.Delete());
        Assert.Empty(main.Groups);
        Assert.Equal(["c", "a", "b", "d"], main.Sessions.Select(c => c.Id));
        Assert.True(Card(main, "c").Pinned);
        Assert.True(Card(main, "a").WantsRowFocus);
        Assert.Equal(4, main.AllCards.Count());  // no session ends
    }

    [Fact]
    public async Task Delete_group_asks_first_only_when_rows_would_move_and_names_how_many()
    {
        await using var local = Host();
        var main = Show(local, "a", "b", "c");
        var work = main.CreateGroup("Work");
        var empty = main.CreateGroup("Empty");
        Assert.Null(Header(main, empty).Actions!.DeleteQuestion());  // an empty group goes at once
        main.MoveToGroup(Card(main, "a"), work);
        Assert.Equal("Delete Work? Its 1 session moves to Sessions; none end.", Header(main, work).Actions!.DeleteQuestion());
        main.MoveToGroup(Card(main, "b"), work);
        main.MoveToGroup(Card(main, "c"), work);
        main.NeedsYouFilter = true;  // the filter hides the group, not what a delete moves
        Assert.Equal("Delete Work? Its 3 sessions move to Sessions; none end.", main.DeleteGroupQuestion(work));
        main.NeedsYouFilter = false;
        foreach (var id in new[] { "a", "b", "c" }) { main.SetPinned(Card(main, id), true); }
        Assert.Null(Header(main, work).Actions!.DeleteQuestion());  // pinned rows stay where they are
        Assert.Equal(3, main.AllCards.Count());  // asking changes nothing
        Assert.Equal(2, main.Groups.Count);
    }

    [Fact]
    public async Task Deleting_a_collapsed_group_publishes_its_moved_row_for_scrolling_and_consumes_focus_once_taken()
    {
        await using var local = Host();
        var main = Show(local, "a", "b", "c");
        var work = main.CreateGroup("Work");
        var other = main.CreateGroup("Other");
        var a = Card(main, "a");
        main.MoveToGroup(a, work);
        main.MoveToGroup(Card(main, "b"), other);
        main.SetGroupCollapsed(work, true);
        Assert.DoesNotContain(a, main.Sessions);
        SessionCardViewModel? requested = null;
        main.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(main.RowFocusRow)) { requested = main.RowFocusRow; } };
        Header(main, work).Actions!.Delete();
        Assert.Equal(["b", "a", "c"], main.Sessions.Select(c => c.Id));
        Assert.Same(a, requested);
        Assert.Same(a, main.RowFocusRow);
        a.WantsRowFocus = false;  // the realized row took focus
        Assert.Null(main.RowFocusRow);
        local.Sessions.Upsert(Make.Session("c", response: "news"));
        Assert.Null(main.RowFocusRow);
        Assert.False(a.WantsRowFocus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_post_delete_focus_request_is_dropped_when_its_row_leaves_the_list(bool filtered)
    {
        await using var local = Host();
        var main = Show(local, "a", "b");
        var work = main.CreateGroup("Work");
        var a = Card(main, "a");
        main.MoveToGroup(a, work);
        Header(main, work).Actions!.Delete();
        Assert.True(a.WantsRowFocus);
        if (filtered) { main.NeedsYouFilter = true; }
        else
        {
            local.Sessions.BeginSnapshot();
            local.Sessions.Upsert(Make.Session("b"));
            local.Sessions.EndSnapshot();
        }
        Assert.Null(main.RowFocusRow);
        Assert.False(a.WantsRowFocus);
        main.NeedsYouFilter = false;
        Assert.False(a.WantsRowFocus);
    }

    [Fact]
    public async Task Deleting_the_last_empty_group_requests_New_and_a_new_group_invalidates_that_request()
    {
        await using var local = Host();
        var main = Show(local);
        var empty = main.CreateGroup("Empty");
        var last = main.CreateGroup("Last");
        Assert.Equal("Empty deleted", Header(main, empty).Actions!.Delete());
        Assert.False(main.WantsNewFocus);
        var requested = false;
        main.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(main.WantsNewFocus)) { requested = main.WantsNewFocus; } };
        Assert.Equal("Last deleted", Header(main, last).Actions!.Delete());
        Assert.True(requested);
        Assert.True(main.WantsNewFocus);
        Assert.Null(main.RowFocusRow);
        Assert.Null(main.HeaderFocusRow);
        var replacement = main.CreateGroup("Replacement");
        Assert.False(main.WantsNewFocus);
        Header(main, replacement).Actions!.Delete();
        Assert.True(main.WantsNewFocus);
        main.NewTookFocus();
        Assert.False(main.WantsNewFocus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleting_the_last_empty_group_without_launch_focuses_Sort_and_consumes_only_successful_requests(bool sortTakesFocus)
    {
        await using var local = Host();
        var main = Show(local);
        Header(main, main.CreateGroup("Last")).Actions!.Delete();
        List<string> attempts = [];
        // New hidden: no Launch to reach.
        main.FocusNewOrSort(false,
            () => { attempts.Add("New"); return false; },
            () => { attempts.Add("Sort"); return sortTakesFocus; });
        Assert.Equal(["Sort"], attempts);
        Assert.Equal(!sortTakesFocus, main.WantsNewFocus);
        main.FocusNewOrSort(false, () => throw new InvalidOperationException("New is hidden"), () => true);
        Assert.False(main.WantsNewFocus);
        main.FocusNewOrSort(false, () => throw new InvalidOperationException("Consumed"), () => throw new InvalidOperationException("Consumed"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleting_the_last_empty_group_prefers_visible_New_and_tries_Sort_only_if_New_cannot_focus(bool newTakesFocus)
    {
        await using var local = Host();
        var main = Show(local);
        Header(main, main.CreateGroup("Last")).Actions!.Delete();
        List<string> attempts = [];
        main.FocusNewOrSort(true,
            () => { attempts.Add("New"); return newTakesFocus; },
            () => { attempts.Add("Sort"); return true; });
        Assert.Equal(newTakesFocus ? ["New"] : new[] { "New", "Sort" }, attempts);
        Assert.False(main.WantsNewFocus);
    }

    [Fact]
    public async Task Deleting_the_last_empty_group_focuses_the_adjacent_row_or_header_not_an_earlier_pin()
    {
        await using var local = Host();
        var main = Show(local, "p", "a", "b", "u");
        var first = main.CreateGroup("First");
        var last = main.CreateGroup("Last");
        main.SetPinned(Card(main, "p"), true);
        main.MoveToGroup(Card(main, "a"), first);
        main.MoveToGroup(Card(main, "b"), first);
        Header(main, last).Actions!.Delete();
        Assert.Same(Card(main, "u"), main.RowFocusRow);
        last = main.CreateGroup("Last");
        main.MoveToGroup(Card(main, "u"), first);
        Header(main, last).Actions!.Delete();
        Assert.Same(Card(main, "a"), main.RowFocusRow);
        last = main.CreateGroup("Last");
        main.SetGroupCollapsed(first, true);
        Header(main, last).Actions!.Delete();
        Assert.NotNull(Header(main, first).Focus);
        Assert.Null(main.RowFocusRow);
        Assert.True(Card(main, "p").Pinned);
    }

    [Fact]
    public async Task Deleting_an_empty_group_gives_focus_to_the_next_header()
    {
        await using var local = Host();
        var main = Show(local, "a");
        var empty = main.CreateGroup("Empty");
        var next = main.CreateGroup("Next");
        Assert.Equal("Empty deleted", Header(main, empty).Actions!.Delete());
        Assert.NotNull(Header(main, next).Focus);
    }

    [Fact]
    public async Task Move_to_group_lists_every_group_with_its_count_and_the_current_one_marked_and_moves_the_row()
    {
        await using var local = Host();
        var main = Show(local, "a", "b", "c");
        var work = main.CreateGroup("Work");
        var home = main.CreateGroup("Home");
        main.MoveToGroup(Card(main, "a"), work);
        main.MoveToGroup(Card(main, "b"), work);
        Assert.Equal([("Work", 2, true), ("Home", 0, false)], Card(main, "a").Row!.GroupChoices.Select(g => (g.Name, g.Count, g.Current)));
        Card(main, "a").Row!.MoveToGroup(home);
        Assert.Equal((1, 1), (main.GroupCounts[work], main.GroupCounts[home]));
        Assert.Equal([("Work", 1, false), ("Home", 1, true)], Card(main, "a").Row!.GroupChoices.Select(g => (g.Name, g.Count, g.Current)));
        Assert.Equal(home, main.Order.Groups.GroupOf(main.KeyOf(Card(main, "a"))));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Moving_into_a_collapsed_group_keeps_a_focus_request_only_if_the_row_stays_visible(bool asks, bool open)
    {
        await using var local = Host();
        var main = Show(local, "a", "b");
        var work = main.CreateGroup("Work");
        main.SetGroupCollapsed(work, true);
        if (asks) { local.Sessions.Upsert(Make.Session("a", question: Make.Choice())); }
        if (open) { main.Open(null, "a"); }
        var card = Card(main, "a");
        card.WantsRowFocus = true;
        card.Row!.MoveToGroup(work);
        Assert.Equal(asks || open, main.Sessions.Contains(card));
        Assert.Equal(asks || open, card.WantsRowFocus);
        main.SetGroupCollapsed(work, false);
        Assert.Contains(card, main.Sessions);
        Assert.Equal(asks || open, card.WantsRowFocus);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("work")]
    [InlineData("Pinned")]
    [InlineData("12345678901234567890123456789012345678901")]
    public async Task A_new_group_with_an_empty_or_duplicate_name_is_refused_with_a_message_and_changes_nothing(string name)
    {
        await using var local = Host();
        var main = Show(local, "a");
        main.CreateGroup("Work");
        var row = Card(main, "a").Row!;
        Assert.False(string.IsNullOrEmpty(row.NewGroupProblem(name, row.OrderAccount)));
        Assert.Throws<ArgumentException>(() => row.NewGroup(name, row.OrderAccount));
        Assert.Equal("Work", Assert.Single(main.Groups).Name);
        Assert.False(row.InGroup);
    }

    [Fact]
    public async Task The_first_group_made_from_the_menu_takes_the_session_with_it()
    {
        await using var local = Host();
        var main = Show(local, "a", "b");
        var row = Card(main, "b").Row!;
        Assert.Empty(row.GroupChoices);
        Assert.Null(row.NewGroupProblem(" Ideas ", row.OrderAccount));
        var id = row.NewGroup(" Ideas ", row.OrderAccount);
        Assert.Equal("Ideas", Assert.Single(main.Groups).Name);
        Assert.Equal(id, main.Order.Groups.GroupOf(main.KeyOf(Card(main, "b"))));
        Assert.Equal(1, main.GroupCounts[id]);
        Assert.True(row.InGroup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removing_a_remote_card_while_new_group_is_pending_writes_no_group_or_membership_and_leaves_local_rows_alone(bool removeMachine)
    {
        await using var local = Host();
        await using var remote = Host();
        var main = Show(local, "a", "b");
        main.Add(new Machine("remote", remote, new CardContext { Host = remote, Deliveries = new Deliveries(remote, ui), Folds = new FoldStore(null), Capabilities = () => remote.Capabilities }));
        remote.Sessions.BeginSnapshot();
        remote.Sessions.Upsert(Make.Session("a"));
        remote.Sessions.EndSnapshot();
        var localCard = main.AllCards.Single(c => main.KeyOf(c) == SessionOrder.KeyOf(Machine.LocalKey, "a"));
        var remoteCard = main.AllCards.Single(c => main.KeyOf(c) == SessionOrder.KeyOf("remote", "a"));
        var row = remoteCard.Row!;
        Assert.Null(row.NewGroupProblem("Ideas", row.OrderAccount));
        var dialog = new TaskCompletionSource<string>();
        async Task CreateFromDialog()
        {
            var name = await dialog.Task;
            if (row.NewGroupProblem(name, row.OrderAccount) is null) { row.NewGroup(name, row.OrderAccount); }
        }
        var creation = CreateFromDialog();
        Assert.False(creation.IsCompleted);
        if (removeMachine) { main.Remove("remote"); }
        else { remote.Sessions.Remove("a"); }
        Assert.DoesNotContain(remoteCard, main.AllCards);
        var localRows = main.Sessions.ToArray();
        dialog.SetResult("Ideas");
        await creation;
        Assert.Null(main.Order.Groups.GroupOf(main.KeyOf(localCard)));
        Assert.Null(main.Order.Groups.GroupOf(SessionOrder.KeyOf("remote", "a")));
        Assert.Empty(main.Groups);
        Assert.Equal(localRows, main.Sessions);
        Assert.False(string.IsNullOrEmpty(row.NewGroupProblem("Ideas", row.OrderAccount)));
        Assert.Throws<ArgumentException>(() => row.NewGroup("Ideas", row.OrderAccount));
        Assert.Empty(main.Groups);
    }

    // #8242 review: a New group dialog opened under one account and still open across a switch makes nothing in the next
    // account's order, so it cannot roam there.
    [Fact]
    public async Task A_new_group_dialog_an_account_switch_overtook_makes_no_group()
    {
        await using var local = Host();
        var main = Show(local, "a", "b");
        main.Order.UseAccount("A");
        var row = Card(main, "b").Row!;
        var opened = row.OrderAccount;
        Assert.Null(row.NewGroupProblem("Ideas", opened));
        main.Order.UseAccount("B");
        Assert.False(string.IsNullOrEmpty(row.NewGroupProblem("Ideas", opened)));
        Assert.Throws<ArgumentException>(() => row.NewGroup("Ideas", opened));
        Assert.Empty(main.Order.Groups.Items);
        main.Order.UseAccount("A");
        Assert.Empty(main.Order.Groups.Items);
    }

    // #8242 review: a switch while the list is held leaves the old account's headers drawn. Pressing one is a no-op, not a throw
    // (four throws in ten seconds would end the App).
    [Fact]
    public async Task A_header_an_account_switch_left_drawn_while_held_does_nothing_when_pressed()
    {
        await using var local = Host();
        var main = Show(local, "a", "b");
        main.Order.UseAccount("A");
        var row = Card(main, "b").Row!;
        row.NewGroup("Work", row.OrderAccount);
        var id = Assert.Single(main.Groups).Id;
        var header = Assert.Single(main.Sessions.SelectMany(c => c.GroupHeaders).Concat(main.TrailingGroupHeaders), h => h.Id == id);
        main.Hold(ListHold.Focus, true);
        main.Order.UseAccount("B");
        Assert.Empty(main.Order.Groups.Items);
        for (var i = 0; i < 4; i++) { header.Toggle(); }
        main.SetGroupCollapsed(header.Id, true);
        main.Hold(ListHold.Focus, false);
        Assert.Empty(main.Groups);
        main.Order.UseAccount("A");
        Assert.False(main.Order.IsGroupCollapsed(header.Id));
    }

    // #10337: renaming from a header a held account switch left drawn names a problem and does not throw.
    [Fact]
    public async Task Renaming_a_header_an_account_switch_left_drawn_is_refused_not_thrown()
    {
        await using var local = Host();
        var main = Show(local, "a", "b");
        main.Order.UseAccount("A");
        var row = Card(main, "b").Row!;
        row.NewGroup("Work", row.OrderAccount);
        var id = Assert.Single(main.Groups).Id;
        var header = Assert.Single(main.Sessions.SelectMany(c => c.GroupHeaders).Concat(main.TrailingGroupHeaders), h => h.Id == id);
        main.Hold(ListHold.Focus, true);
        main.Order.UseAccount("B");
        Assert.False(string.IsNullOrEmpty(header.Actions!.RenameProblem("New")));
        header.Actions!.Rename("New");
        main.Hold(ListHold.Focus, false);
        main.Order.UseAccount("A");
        Assert.Equal("Work", Assert.Single(main.Order.Groups.Items).Name);
    }

    [Fact]
    public async Task Remove_from_group_is_offered_only_for_a_grouped_row_and_pin_keeps_the_group()
    {
        await using var local = Host();
        var main = Show(local, "a", "b");
        var work = main.CreateGroup("Work");
        Assert.False(Card(main, "a").Row!.CanRemoveFromGroup);
        Card(main, "a").Row!.MoveToGroup(work);
        Assert.True(Card(main, "a").Row!.CanRemoveFromGroup);
        Card(main, "a").Row!.TogglePin();
        Assert.True(Card(main, "a").Row!.CanRemoveFromGroup);
        Assert.Equal(work, main.Order.Groups.GroupOf(main.KeyOf(Card(main, "a"))));
        Card(main, "a").Row!.RemoveFromGroup();
        Assert.False(Card(main, "a").Row!.CanRemoveFromGroup);
        Assert.Equal(0, main.GroupCounts[work]);
    }

    [Fact]
    public async Task The_32_group_limit_is_said_before_a_name_is_taken()
    {
        await using var local = Host();
        var main = Show(local, "a");
        for (var i = 0; i < 32; i++) { main.CreateGroup($"G{i}"); }
        var row = Card(main, "a").Row!;
        Assert.Contains("32", row.NewGroupProblem("One more", row.OrderAccount));
        Assert.Throws<ArgumentException>(() => row.NewGroup("One more", row.OrderAccount));
        Assert.Equal(32, main.Groups.Count);
        Assert.False(row.InGroup);
    }
}
