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

    // Fleet F6b (#7657): the page lists only the roster's cards, never machine rows from this machine's host.
    [Fact]
    public void The_fleet_page_lists_only_the_rosters_cards()
    {
        var machines = MainWindow().Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "MachinesPane");
        var list = machines.Descendants().Single(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "MachineList");
        Assert.Equal("{x:Bind ViewModel.FleetCards}", (string?)list.Attribute("ItemsSource"));
        Assert.DoesNotContain(machines.DescendantsAndSelf().SelectMany(e => e.Attributes()), a => a.Value.Contains("MachineRows", StringComparison.Ordinal));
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

    [Theory]
    [InlineData(1, 1, "1 machine · 1 online")]
    [InlineData(3, 2, "3 machines · 2 online")]
    [InlineData(2, 0, "2 machines · 0 online")]
    public void Fleet_summary_counts_machines_and_online_only(int total, int online, string want) =>
        Assert.Equal(want, MachineTile.Fleet(total, online));

    [Theory]
    [InlineData(899, false)]
    [InlineData(900, true)]
    public void The_list_and_tile_sit_side_by_side_from_900_wide(double width, bool wide) => Assert.Equal(wide, MachineTile.IsWide(width));

    static XElement Card()
    {
        var page = MainWindow();
        return page.Descendants().Single(e => e.Name.LocalName == "DataTemplate" && (string?)e.Attribute(XName.Get("DataType", "http://schemas.microsoft.com/winfx/2006/xaml")) == "fleet:FleetCardViewModel");
    }

    // ui.md §6.6.1 rule 15: a tile is a region named by its machine, and its sections are named in tab order.
    [Fact]
    public void A_card_is_a_region_named_by_the_machine_with_its_sections_named_in_tab_order()
    {
        var card = Card();
        var tile = card.Descendants().Single(e => e.Name.LocalName == "MachineCardGroup");
        Assert.Equal("{x:Bind Name, Mode=OneWay}", (string?)tile.Attribute("AutomationProperties.Name"));
        Assert.Equal("region", (string?)tile.Attribute("AutomationProperties.LocalizedLandmarkType"));
        var sections = tile.Descendants().Where(e => e.Name.LocalName == "FleetSection").Select(e => (string?)e.Attribute("AutomationProperties.Name"));
        Assert.Equal(["Header", "Health", "Can run", "Running", "Actions"], sections);
    }

    // Copilot review (#8160): a group peer is not a Tab stop, so a section with only words in it takes the focus itself, with the system
    // focus rectangle, and Tab and Shift+Tab meet every section in order.
    [Fact]
    public void Every_card_section_is_reached_by_tab()
    {
        string[] focusable = ["Button", "DisclosureButton", "CheckBox", "TextBox", "ComboBox", "ToggleSwitch", "HyperlinkButton"];
        foreach (var section in Card().Descendants().Where(e => e.Name.LocalName == "FleetSection"))
        {
            var name = (string?)section.Attribute("AutomationProperties.Name");
            if (section.Descendants().Any(e => focusable.Contains(e.Name.LocalName))) { continue; }
            Assert.True((string?)section.Attribute("IsTabStop") == "True", $"{name} is not a Tab stop");
            Assert.True((string?)section.Attribute("UseSystemFocusVisuals") == "True", $"{name} shows no focus");
        }
    }

    // Text at 200% wraps rather than losing words; icons are left out of the tree (their words say it);
    // and every colour is a theme brush, which high contrast maps to system colours.
    [Fact]
    public void A_card_wraps_its_words_hides_its_icons_and_takes_only_theme_colours()
    {
        var card = Card();
        Assert.DoesNotContain(card.Descendants(), e => e.Attribute("TextTrimming") is not null);
        foreach (var icon in card.Descendants().Where(e => e.Name.LocalName == "FontIcon" || ((string?)e.Attribute("Style"))?.StartsWith("{StaticResource AbIcon", StringComparison.Ordinal) == true))
        {
            Assert.Equal("Raw", (string?)icon.Attribute("AutomationProperties.AccessibilityView"));
        }
        foreach (var colour in card.Descendants().SelectMany(e => e.Attributes()).Where(a => a.Name.LocalName is "Foreground" or "Background" or "BorderBrush"))
        {
            Assert.StartsWith("{ThemeResource ", colour.Value, StringComparison.Ordinal);
        }
    }
}
