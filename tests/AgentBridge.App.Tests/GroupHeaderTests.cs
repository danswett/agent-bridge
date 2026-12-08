using System.Text.Json;
using System.Xml.Linq;
using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #1618 G5a: the group headers the Sessions list draws between Pinned and Sessions, and the per-device collapse (ui.md Groups).
public sealed class GroupHeaderTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "abgh-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider clock = new(Make.T0);
    readonly LockedDispatcher ui = new();
    string FilePath => Path.Combine(folder, "order.json");
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); } }

    HostConnection Host() => new(_ => Task.FromException<AgentBridge.Local.LocalChannel>(new InvalidOperationException("Offline test")), ui);

    MainViewModel Show(HostConnection local, string? file, params (string Id, bool Asks)[] sessions)
    {
        var machine = new Machine(Machine.LocalKey, local, new CardContext { Host = local, Deliveries = new Deliveries(local, ui), Folds = new FoldStore(null), Capabilities = () => local.Capabilities });
        var main = new MainViewModel(machine, new UsageViewModel(clock), order: new SessionOrder(file, clock));
        local.Sessions.BeginSnapshot();
        foreach (var (id, asks) in sessions) { local.Sessions.Upsert(Make.Session(id, question: asks ? Make.Choice() : null)); }
        local.Sessions.EndSnapshot();
        return main;
    }

    static SessionCardViewModel Card(MainViewModel main, string id) => main.AllCards.Single(c => c.Id == id);
    static string[] Ids(MainViewModel main) => [.. main.Sessions.Select(c => c.Id)];

    [Fact]
    public async Task A_group_draws_its_header_on_its_first_member_between_Pinned_and_Sessions()
    {
        await using var local = Host();
        var main = Show(local, null, ("a", false), ("b", false), ("c", false), ("d", false));
        var work = main.CreateGroup("Work");
        main.MoveToGroup(Card(main, "c"), work);
        main.MoveToGroup(Card(main, "b"), work);
        main.SetPinned(Card(main, "d"), true);
        Assert.Equal(["d", "b", "c", "a"], Ids(main));
        var header = Assert.Single(Card(main, "b").GroupHeaders);
        Assert.Equal((work, "Work", 2, 0, true, "Work · 2"), (header.Id, header.Name, header.Count, header.Needs, header.Expanded, header.Text));
        Assert.Empty(Card(main, "c").GroupHeaders);
        Assert.Equal(("Pinned", "Sessions"), (Card(main, "d").GroupHeader, Card(main, "a").GroupHeader));
    }

    [Fact]
    public async Task Collapsing_hides_the_members_but_keeps_the_ones_that_need_you_and_says_how_many()
    {
        await using var local = Host();
        var main = Show(local, null, ("a", false), ("b", false), ("c", true));
        var work = main.CreateGroup("Work");
        main.MoveToGroup(Card(main, "b"), work);
        main.MoveToGroup(Card(main, "c"), work);
        main.SetGroupCollapsed(work, true);
        Assert.Equal(["c", "a"], Ids(main));  // b is folded away; c asks, so it stays
        var header = Assert.Single(Card(main, "c").GroupHeaders);
        Assert.Equal((false, 2, 1, "Work · 2 · 1 needs you"), (header.Expanded, header.Count, header.Needs, header.Text));
        Assert.False(main.CanMove(Card(main, "c"), 1));  // its neighbour in the group is folded away: a move would step over a row nobody sees
        Assert.False(main.Move(Card(main, "c"), 1));
        main.SetGroupCollapsed(work, false);
        Assert.Equal(["c", "b", "a"], Ids(main));
        Assert.True(main.CanMove(Card(main, "c"), 1));
    }

    [Fact]
    public async Task A_header_with_no_row_to_sit_on_goes_to_the_next_row_or_to_the_end_of_the_list_and_the_open_session_stays_listed()
    {
        await using var local = Host();
        var main = Show(local, null, ("a", false), ("b", false));
        var work = main.CreateGroup("Work");
        main.CreateGroup("Empty");
        main.MoveToGroup(Card(main, "b"), work);
        main.SetGroupCollapsed(work, true);
        Assert.Equal(["a"], Ids(main));
        Assert.Equal(["Work", "Empty"], Card(main, "a").GroupHeaders.Select(h => h.Name));  // nothing of Work shows: both wait for a
        Assert.True(Card(main, "a").GroupHeaders[1].Empty);
        main.SetPinned(Card(main, "a"), true);
        Assert.Empty(Card(main, "a").GroupHeaders);
        Assert.Equal(["Work", "Empty"], main.TrailingGroupHeaders.Select(h => h.Name));  // no row follows: the list's end carries them
        main.Open(null, "b");
        Assert.Equal(["a", "b"], Ids(main));  // the session open is never folded away
        Assert.DoesNotContain(main.TrailingGroupHeaders, h => h.Name == "Work");
        main.Open(null, "a");
        Assert.Equal(["a"], Ids(main));  // and folded away again once another is
        main.Open(null, "b");
        main.Selected = null;
        Assert.Equal(["a"], Ids(main));  // or none
    }

    [Fact]
    public async Task Pressing_the_header_on_the_list_folds_the_group_and_pressing_it_again_unfolds_it()
    {
        await using var local = Host();
        var main = Show(local, null, ("a", false), ("b", false));
        var work = main.CreateGroup("Work");
        main.MoveToGroup(Card(main, "b"), work);
        Assert.Single(Card(main, "b").GroupHeaders).Toggle();
        Assert.Equal(["a"], Ids(main));
        Assert.Single(Card(main, "a").GroupHeaders).Toggle();
        Assert.Equal(["b", "a"], Ids(main));
        Assert.True(Assert.Single(Card(main, "b").GroupHeaders).Expanded);
    }

    // followed: a row in no group comes after the folded group (it takes the header); otherwise the list's end does.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Each_header_shows_exactly_once_while_an_update_is_held_for_someone_typing(bool followed)
    {
        await using var local = Host();
        var main = Show(local, null, ("a", true), ("c", false));
        var work = main.CreateGroup("Work");
        main.MoveToGroup(Card(main, "a"), work);
        if (!followed) { main.SetPinned(Card(main, "c"), true); }
        main.SetGroupCollapsed(work, true);
        Card(main, "c").Editing = true;
        string[] Shown() => [.. main.Sessions.SelectMany(c => c.GroupHeaders.Select(h => c.Id)), .. main.TrailingGroupHeaders.Select(_ => "end")];
        local.Sessions.Upsert(Make.Session("a"));  // answered: a folds away
        Assert.Equal([followed ? "c" : "end"], Shown());
        local.Sessions.Upsert(Make.Session("a", question: Make.Choice()));  // asks again: a is back
        Assert.Equal(["a"], Shown());
    }

    [Fact]
    public async Task A_pinned_row_still_moves_when_its_group_is_folded_and_a_folded_groups_rows_are_not_dragged()
    {
        await using var local = Host();
        var main = Show(local, null, ("a", true), ("b", true), ("c", false), ("d", false));
        var work = main.CreateGroup("Work");
        foreach (var id in new[] { "a", "b", "c", "d" }) { main.MoveToGroup(Card(main, id), work); }
        main.SetPinned(Card(main, "c"), true);
        main.SetPinned(Card(main, "d"), true);
        main.SetGroupCollapsed(work, true);
        var shown = Ids(main);
        Assert.False(main.Place(main.KeyOf(Card(main, shown[3])), Card(main, shown[2]), after: false));
        Assert.Equal(shown, Ids(main));
        Assert.True(main.Move(Card(main, shown[1]), -1));
    }

    [Fact]
    public async Task Collapse_is_kept_on_this_device_outside_the_group_registers_and_goes_with_the_group()
    {
        await using var local = Host();
        var main = Show(local, FilePath, ("a", false));
        var work = main.CreateGroup("Work");
        main.SetGroupCollapsed(work, true);
        Assert.True(new SessionOrder(FilePath, clock).IsGroupCollapsed(work));
        using (var json = JsonDocument.Parse(File.ReadAllText(FilePath)))
        {
            Assert.Equal(work, Assert.Single(json.RootElement.GetProperty("collapsedGroups").EnumerateArray()).GetString());
            Assert.DoesNotContain("collapsed", json.RootElement.GetProperty("groupRecords").GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
        main.DeleteGroup(work);
        Assert.False(new SessionOrder(FilePath, clock).IsGroupCollapsed(work));
        Assert.True(new SessionOrder(FilePath, clock).Groups.Items.Count == 0);
    }

    [Fact]
    public void Pressing_a_header_asks_for_the_opposite_state_and_an_empty_group_reads_zero()
    {
        (string Id, bool Open)? asked = null;
        new GroupHeader("g", "Work", 2, 0, true, (id, open) => asked = (id, open)).Toggle();
        Assert.Equal(("g", false), asked);
        Assert.Equal("Work · 3", new GroupHeader("g", "Work", 3, 2, true).Text);  // open: the rows say who needs you
        Assert.Equal("Work · 3 · 2 need you", new GroupHeader("g", "Work", 3, 2, false).Text);
        var empty = new GroupHeader("g", "Work", 0, 0, false);
        Assert.Equal(("Work · 0", true, 0f), (empty.Text, empty.Empty, empty.Angle));
    }

    [Fact]
    public void A_collapsed_header_marks_waiting_rows_first_then_unread_ones_and_an_expanded_one_marks_nothing()
    {
        var waiting = new GroupHeader("g", "Work", 3, 2, false, Unread: true);
        Assert.Equal(("Work · 3", "2 need you", false), (waiting.Title, waiting.Mark, waiting.Dot));
        var unread = new GroupHeader("g", "Work", 3, 0, false, Unread: true);
        Assert.Equal(("", true, "Work · 3 · unread"), (unread.Mark, unread.Dot, unread.Text));
        var open = new GroupHeader("g", "Work", 3, 2, true, Unread: true);
        Assert.Equal(("", false, "Work · 3"), (open.Mark, open.Dot, open.Text));
    }

    [Fact]
    public async Task A_collapsed_group_with_news_in_a_folded_row_shows_the_dot()
    {
        await using var local = Host();
        var main = Show(local, null, ("a", false), ("b", false));
        var work = main.CreateGroup("Work");
        main.MoveToGroup(Card(main, "b"), work);
        main.SetGroupCollapsed(work, true);
        Assert.False(Assert.Single(Card(main, "a").GroupHeaders).Unread);
        local.Sessions.Upsert(Make.Session("b") with { Activity = new() { Response = "Later.", ResponseTurn = "reply-1" } });
        Assert.True(Assert.Single(Card(main, "a").GroupHeaders).Dot);
    }

    // The markup the headers are drawn from: a Disclosure button heard by name and state, on the row, and at the list's end.
    [Fact]
    public void The_header_is_a_named_disclosure_button_used_on_rows_and_at_the_list_end()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "src", "AgentBridge.App", "SessionsPage.xaml"))) { root = root.Parent; }
        XDocument Load(string file) => XDocument.Load(Path.Combine(root!.FullName, "src", "AgentBridge.App", file));
        var button = Load("GroupHeaderView.xaml").Descendants().Single(e => e.Name.LocalName == "DisclosureButton");
        Assert.Equal("{x:Bind Header.AutomationId, Mode=OneWay}", (string?)button.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("GroupHeader-g", new GroupHeader("g", "Work", 0, 0, true).AutomationId);
        Assert.Equal("OnToggle", (string?)button.Attribute("Click"));
        Assert.Equal("{x:Bind Header.Text, Mode=OneWay}", (string?)button.Attribute("AutomationProperties.Name"));
        Assert.Equal("{x:Bind Header.Expanded, Mode=OneWay}", (string?)button.Attribute("IsExpanded"));
        var view = Load("GroupHeaderView.xaml").Descendants().ToList();
        var mark = view.Single(e => (string?)e.Attribute("Text") == "{x:Bind Header.Mark, Mode=OneWay}");
        Assert.Equal("{ThemeResource AbNeedsText}", (string?)mark.Attribute("Foreground"));
        Assert.Contains(view, e => e.Name.LocalName == "StatusGlyphView" && (string?)e.Attribute("Visibility") == "{x:Bind local:Ui.Show(Header.Marked), Mode=OneWay}");
        Assert.Contains(view, e => e.Name.LocalName == "Ellipse" && (string?)e.Attribute("Visibility") == "{x:Bind local:Ui.Show(Header.Dot), Mode=OneWay}");
        Assert.Contains(view, e => e.Name.LocalName == "MenuFlyoutItem" && (string?)e.Attribute("Click") == "OnRename");
        Assert.Contains(view, e => e.Name.LocalName == "MenuFlyoutItem" && (string?)e.Attribute("Click") == "OnDelete");
        Assert.Contains(Load("SessionRow.xaml").Descendants(), e => (string?)e.Attribute("ItemsSource") == "{x:Bind Card.GroupHeaders, Mode=OneWay}");
        Assert.Contains(Load("SessionsPage.xaml").Descendants(), e => (string?)e.Attribute("ItemsSource") == "{x:Bind ViewModel.TrailingGroupHeaders, Mode=OneWay}");
    }
}
