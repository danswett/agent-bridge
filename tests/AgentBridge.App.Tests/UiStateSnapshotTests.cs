using AgentBridge.App.Core;
using Xunit;

namespace AgentBridge.App.Tests;

// What the UI looked like at its last answered ping, for the log when it freezes: open popups, the focused element and who holds the pointer.
// NAMES ONLY: a type and an x:Name, never text, content, titles or values.
public sealed class UiStateSnapshotTests
{
    static UiElementInfo El(string type, string? name = null) => new(type, name);
    static readonly CaptureHolders NoHolders = CaptureHolders.None;

    [Fact]
    public void Nothing_open_nothing_focused_nothing_captured_says_so()
    {
        Assert.Equal("popups: none; focus: none; pointer capture: none", UiStateSnapshot.Describe([], null, NoHolders));
    }

    [Fact]
    public void Popups_the_focused_element_and_the_pointer_holder_are_named_by_type_and_name()
    {
        var text = UiStateSnapshot.Describe([El("Flyout", "MenuFlyout"), El("ContentDialog")], El("TextBox", "SearchBox"), NoHolders);

        Assert.Equal("popups: 2 (Flyout 'MenuFlyout', ContentDialog); focus: TextBox 'SearchBox'; pointer capture: none", text);
    }

    // A stand-in for a XAML element: the walk only needs its children and whether it holds the pointer.
    sealed class Node(string type, string? name = null, bool captures = false, params Node[] children)
    {
        public Node[] Children { get; } = children;
        public UiElementInfo? Holder => captures ? new UiElementInfo(type, name) : null;
    }

    static CaptureHolders Find(IEnumerable<Node> roots, int mostVisited = 4096) => CaptureHolders.Find(roots, n => n.Children, n => n.Holder, mostVisited);

    [Fact]
    public void A_pointer_holder_that_is_neither_focused_nor_a_popup_root_is_named()
    {
        // A pane divider captures the pointer without taking focus (PaneDividerView.xaml.cs), deep in the window's tree.
        var window = new Node("Grid", "Root", false, new Node("ListView", "Sessions"), new Node("Grid", null, false, new Node("PaneDividerView", "Divider", true)));
        var flyout = new Node("MenuFlyoutPresenter", "Menu", false, new Node("MenuFlyoutItem"));

        var text = UiStateSnapshot.Describe([El("MenuFlyoutPresenter", "Menu")], El("TextBox", "SearchBox"), Find([window, flyout]));

        Assert.EndsWith("pointer capture: PaneDividerView 'Divider'", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Holders_inside_a_popup_are_found_and_an_element_reached_twice_counts_once()
    {
        var button = new Node("Button", "SendButton", true);
        var popup = new Node("Border", null, false, button);

        var holders = Find([popup, popup, button]);

        Assert.Equal([new UiElementInfo("Button", "SendButton")], holders.Found);
        Assert.Null(holders.StoppedAfter);
    }

    [Fact]
    public void A_tree_too_large_to_search_says_the_answer_may_be_incomplete()
    {
        var deep = new Node("Button", "Late", true);
        for (var i = 0; i < 10; i++) { deep = new Node("Grid", null, false, deep); }

        var text = UiStateSnapshot.Describe([], null, Find([deep], mostVisited: 5));

        Assert.EndsWith("pointer capture: none (searched only the first 5 elements)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_wide_element_has_its_children_fetched_only_up_to_the_budget()
    {
        var wide = new Node("ItemsStackPanel", null, false, [.. Enumerable.Range(0, 1000).Select(_ => new Node("ListViewItem"))]);
        var fetched = 0;
        IEnumerable<Node> Counted(Node n) { foreach (var c in n.Children) { fetched++; yield return c; } }

        var holders = CaptureHolders.Find([wide], Counted, n => n.Holder, mostVisited: 5);

        Assert.Equal(5, holders.StoppedAfter);
        Assert.True(fetched <= 5, $"fetched {fetched} children for a budget of 5");
    }

    [Theory]
    [InlineData("alice@example.com's draft", "")]            // not an identifier: dropped, never echoed
    [InlineData("Send Button\nwith a secret", "")]
    [InlineData("SearchBox\n", "")]
    [InlineData("SearchBox\r\n", "")]
    [InlineData("Search_1", " 'Search_1'")]
    public void Only_a_plain_identifier_is_ever_shown_as_a_name(string name, string shown)
    {
        var text = UiStateSnapshot.Describe([], El("TextBox", name), NoHolders);

        Assert.Equal($"popups: none; focus: TextBox{shown}; pointer capture: none", text);
        Assert.DoesNotContain("alice", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_type_that_is_not_a_plain_type_name_is_replaced_and_long_names_are_cut()
    {
        var text = UiStateSnapshot.Describe([], El("Text: my password is hunter2", new string('N', 100)), NoHolders);

        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.Contains("focus: Unknown '" + new string('N', 40) + "'", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("TextBox\n")]
    [InlineData("TextBox\r\n")]
    public void A_type_with_a_trailing_newline_is_never_written_to_the_log(string type)
    {
        Assert.Equal("popups: none; focus: Unknown; pointer capture: none", UiStateSnapshot.Describe([], El(type), NoHolders));
    }

    [Fact]
    public void A_long_popup_list_is_cut_and_counted()
    {
        var popups = Enumerable.Range(1, 12).Select(i => El("Flyout", "F" + i)).ToArray();

        var text = UiStateSnapshot.Describe(popups, null, NoHolders);

        Assert.StartsWith("popups: 12 (", text, StringComparison.Ordinal);
        Assert.Contains("Flyout 'F8', +4 more)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("F9", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_long_pointer_capture_list_is_cut_and_counted()
    {
        var roots = Enumerable.Range(1, 13).Select(i => new Node("Popup", "P" + i, true)).ToArray();

        var text = UiStateSnapshot.Describe([], null, Find(roots));

        Assert.EndsWith("pointer capture: Popup 'P1', Popup 'P2', Popup 'P3', Popup 'P4', Popup 'P5', Popup 'P6', Popup 'P7', Popup 'P8', +5 more",
            text, StringComparison.Ordinal);
    }

    [Fact]
    public void Sixty_five_pointer_holders_stop_at_sixty_four_and_say_the_search_is_incomplete()
    {
        var roots = Enumerable.Range(1, 65).Select(i => new Node("Popup", "P" + i, true)).ToArray();

        var holders = Find(roots);
        var text = UiStateSnapshot.Describe([], null, holders);

        Assert.Equal(64, holders.Found.Count);
        Assert.Equal(64, holders.StoppedAfter);
        Assert.EndsWith("Popup 'P8', +56 more (searched only the first 64 elements)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Exactly_sixty_four_pointer_holders_finish_the_search_without_an_incomplete_warning()
    {
        var roots = Enumerable.Range(1, 64).Select(i => new Node("Popup", "P" + i, true)).ToArray();

        var holders = Find(roots);

        Assert.Equal(64, holders.Found.Count);
        Assert.Null(holders.StoppedAfter);
        Assert.EndsWith("Popup 'P8', +56 more", UiStateSnapshot.Describe([], null, holders), StringComparison.Ordinal);
    }
}
