using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #1618 G6: Needs you's filter opens a collapsed group holding a waiting row and never changes its kept collapse (ui.md §6.1, Groups).
public sealed class GroupFilterTests
{
    readonly FakeTimeProvider clock = new(Make.T0);
    readonly LockedDispatcher ui = new();

    HostConnection Host() => new(_ => Task.FromException<AgentBridge.Local.LocalChannel>(new InvalidOperationException("Offline test")), ui);

    MainViewModel Show(HostConnection local, params (string Id, bool Asks)[] sessions)
    {
        var machine = new Machine(Machine.LocalKey, local, new CardContext { Host = local, Deliveries = new Deliveries(local, ui), Folds = new FoldStore(null), Capabilities = () => local.Capabilities });
        var main = new MainViewModel(machine, new UsageViewModel(clock), order: new SessionOrder(null, clock));
        local.Sessions.BeginSnapshot();
        foreach (var (id, asks) in sessions) { local.Sessions.Upsert(Make.Session(id, question: asks ? Make.Choice() : null)); }
        local.Sessions.EndSnapshot();
        return main;
    }

    static SessionCardViewModel Card(MainViewModel main, string id) => main.AllCards.Single(c => c.Id == id);
    static string[] Ids(MainViewModel main) => [.. main.Sessions.Select(c => c.Id)];
    static GroupHeader[] Headers(MainViewModel main) => [.. main.Sessions.SelectMany(c => c.GroupHeaders), .. main.TrailingGroupHeaders];

    [Fact]
    public async Task The_filter_shows_a_collapsed_group_with_a_waiting_row_open_and_it_is_collapsed_again_when_the_filter_is_off()
    {
        await using var local = Host();
        var main = Show(local, ("a", true), ("b", false), ("c", false));
        var work = main.CreateGroup("Work");
        main.MoveToGroup(Card(main, "a"), work);
        main.MoveToGroup(Card(main, "b"), work);
        main.SetGroupCollapsed(work, true);
        main.NeedsYouFilter = true;
        Assert.Equal(["a"], Ids(main));
        var open = Assert.Single(Headers(main));
        Assert.Equal((true, 1, "Work · 1"), (open.Expanded, open.Count, open.Text));
        open.Toggle();  // it can't be collapsed while the filter is on
        Assert.True(Assert.Single(Headers(main)).Expanded);
        Assert.True(main.Order.IsGroupCollapsed(work));
        main.NeedsYouFilter = false;
        Assert.Equal(["a", "c"], Ids(main));
        Assert.False(Assert.Single(Headers(main)).Expanded);
        Assert.True(main.Order.IsGroupCollapsed(work));
    }

    [Fact]
    public async Task The_filter_hides_groups_with_nothing_waiting_and_a_row_answered_under_it_stays_until_it_is_off()
    {
        await using var local = Host();
        var main = Show(local, ("a", true), ("b", false), ("c", false));
        var work = main.CreateGroup("Work");
        var home = main.CreateGroup("Home");
        main.MoveToGroup(Card(main, "a"), work);
        main.MoveToGroup(Card(main, "b"), home);
        main.SetGroupCollapsed(work, true);
        main.NeedsYouFilter = true;
        Assert.Equal(["Work"], Headers(main).Select(h => h.Name));
        local.Sessions.Upsert(Make.Session("a"));  // answered: nothing moves while the filter is on
        Assert.Equal(["a"], Ids(main));
        main.Hold(ListHold.Focus, true, Card(main, "a"));
        main.NeedsYouFilter = false;
        Assert.Equal(["b", "c"], Ids(main));  // a folds away with its group, so its group's header takes focus
        Assert.NotNull(Headers(main).Single(h => h.Id == work).Focus);
        main.NeedsYouFilter = true;
        Assert.Empty(Ids(main));
        Assert.Empty(Headers(main));
    }
}
