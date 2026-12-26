using AgentBridge.App.Core;
using System.Xml.Linq;
using Xunit;

// The machine tile's words and states (#1147, ui.md §6.6.1), from existing fields only. The same
// vectors as the PWA's: a figure not reported yet is never 0 and never colour alone.
public sealed class MachineTileTests
{
    static XDocument MainWindow()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "AgentBridge.App", "MainWindow.xaml"))) { dir = dir.Parent; }
        return XDocument.Load(Path.Combine(dir!.FullName, "src", "AgentBridge.App", "MainWindow.xaml"));
    }

    [Fact]
    public void Fleet_names_the_page_heading_and_navigation_without_renaming_the_route()
    {
        var page = MainWindow();
        var nav = page.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "NavMachines");
        Assert.Equal("Fleet", (string?)nav.Attribute("AutomationProperties.Name"));
        Assert.Equal("Fleet", (string?)nav.Attribute("ToolTipService.ToolTip"));
        Assert.Equal("machines", (string?)nav.Attribute("Tag"));
        var machines = page.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "MachinesPane");
        var heading = machines.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.HeadingLevel") == "Level1");
        Assert.Equal("Fleet", (string?)heading.Attribute("Text"));
        Assert.DoesNotContain(page.Descendants(), e =>
            (string?)e.Attribute("Text") == "Machines" &&
            e.Attribute("AutomationProperties.HeadingLevel") is not null);
    }

    [Fact]
    public void Machines_buttons_share_one_44_pixel_target()
    {
        var page = MainWindow();
        var machines = page.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "MachinesPane");
        var ns = machines.Name.Namespace;
        var style = machines.Element(ns + "ScrollViewer.Resources")?.Elements(ns + "Style")
            .SingleOrDefault(e => (string?)e.Attribute("TargetType") == "Button" && e.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml")) is null);
        Assert.NotNull(style);
        Assert.Equal("{StaticResource DefaultButtonStyle}", (string?)style.Attribute("BasedOn"));
        Assert.Equal("44", (string?)style.Elements(ns + "Setter").Single(e => (string?)e.Attribute("Property") == "MinHeight").Attribute("Value"));
        var buttons = machines.Descendants().Where(e => e.Name.LocalName == "Button").ToList();

        Assert.Contains(buttons, e => (string?)e.Attribute("AutomationProperties.AutomationId") == "LaunchHere");
        foreach (var button in buttons)
        {
            foreach (var property in new[] { "Style", "Height", "MinHeight", "MaxHeight", "Padding" })
            {
                Assert.Null(button.Attribute(property));
            }
        }
    }

    // F4 (#7653, ui.md §6.6.1): Check all sits under the card grid, the last thing on the page, and
    // the Fleet title stands alone as the heading.
    [Fact]
    public void Check_all_sits_under_the_card_grid_and_the_title_stands_alone()
    {
        var machines = MainWindow().Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "MachinesPane");
        var heading = machines.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.HeadingLevel") == "Level1");
        Assert.Equal("StackPanel", heading.Parent!.Name.LocalName);
        var list = machines.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "MachineList");
        var check = machines.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "CheckAllUpdates");
        Assert.Same(list.Parent, check.Parent);
        Assert.Same(check, list.Parent!.Elements().Last());
        Assert.Null(check.Attribute("Grid.Column"));
    }

    // #7771 review: each card's action rows close its open diagnosis on Escape, and a card's reason is keyed by its machine (§9.1 A2).
    [Fact]
    public void Each_cards_actions_take_Escape_and_its_launch_reason_is_keyed_by_machine()
    {
        var all = MainWindow().Descendants().ToList();
        foreach (var id in new[] { "MachineActions", "MachineButtons" })
        {
            var row = Assert.Single(all, e => (string?)e.Attribute("AutomationProperties.AutomationId") == id);
            Assert.Equal("OnMachineDiagnosisKeyDown", (string?)row.Attribute("KeyDown"));
            Assert.Equal("{x:Bind Actions, Mode=OneWay}", (string?)row.Attribute("Tag"));
        }
        Assert.Single(all, e => (string?)e.Attribute("AutomationProperties.AutomationId") == "{x:Bind local:Ui.LaunchWhyId(Id)}");
        Assert.DoesNotContain(all, e => (string?)e.Attribute("AutomationProperties.AutomationId") == "LaunchWhy");
    }

    [Fact]
    public void Health_not_reported_says_so_in_words_and_never_shows_zero()
    {
        var health = MachineTile.Health(offline: false, lastSeen: null);

        Assert.Equal("Not measured yet", health.Text);
        Assert.NotEqual("", health.Icon);
        Assert.DoesNotContain("0", health.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Health_of_an_offline_machine_says_when_it_was_last_seen()
    {
        Assert.Equal("Offline · last seen 5m ago", MachineTile.Health(offline: true, lastSeen: "5m ago").Text);
    }

    [Fact]
    public void Health_icons_differ_by_shape_not_only_colour()
    {
        Assert.NotEqual(MachineTile.Health(false, null).Icon, MachineTile.Health(true, "5m ago").Icon);
    }

    [Theory]
    [InlineData(0, "No sessions running")]
    [InlineData(1, "1 session")]
    [InlineData(3, "3 sessions")]
    public void Running_says_none_or_just_the_count(int count, string want) => Assert.Equal(want, MachineTile.Running(count));

    [Fact]
    public void Running_without_a_confirmed_snapshot_is_not_zero()
    {
        Assert.Equal("Not confirmed yet", new MachineRowViewModel(Machine.LocalKey).RunningText);
    }

    [Theory]
    [InlineData("Online", false, false, true)]
    [InlineData("This machine", false, false, true)]
    [InlineData("Online", true, false, false)]
    [InlineData("Online", false, true, false)]
    [InlineData("Offline", false, false, false)]
    [InlineData("Connecting", false, false, false)]
    public void Launch_here_shows_only_for_an_online_machine_that_takes_it(string status, bool viewOnly, bool held, bool want) =>
        Assert.Equal(want, MachineTile.CanLaunchHere(status, viewOnly, held));

    [Theory]
    [InlineData("Offline", false, false, "Offline: it can't start sessions now.")]
    [InlineData("Online", true, false, "View only: it takes nothing from other devices.")]
    [InlineData("Online", false, true, "Discovery held: it can't start sessions now.")]
    [InlineData("Online", false, false, null)]
    public void Launch_here_hidden_says_why_in_a_line(string status, bool viewOnly, bool held, string? want) =>
        Assert.Equal(want, MachineTile.LaunchWhy(status, viewOnly, held));

    // #8867: the Fleet page draws only the roster's cards; the pre-roster machine rows are gone.
    [Fact]
    public void The_fleet_page_lists_only_the_roster_cards()
    {
        var page = MainWindow();
        var list = Assert.Single(page.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "MachineList");
        Assert.Equal("{x:Bind ViewModel.FleetCards}", (string?)list.Attribute("ItemsSource"));
        Assert.Null(list.Attribute("Visibility"));
        Assert.DoesNotContain(page.Descendants(), e => e.Attributes().Any(a => a.Name.LocalName == "DataType" && a.Value == "core:MachineRowViewModel"));
    }

    [Theory]
    [InlineData(899, false)]
    [InlineData(900, true)]
    public void The_list_and_tile_sit_side_by_side_from_900_wide(double width, bool wide) => Assert.Equal(wide, MachineTile.IsWide(width));
}
