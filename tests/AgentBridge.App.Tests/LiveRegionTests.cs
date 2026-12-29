using System.Xml.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace AgentBridge.App.Tests;

// A live region set from code says nothing until its change is raised: WinUI does not raise
// LiveRegionChanged when a TextBlock's text changes, so a screen reader never heard the escaped
// approval's "Approve once is available" (#836 review). Each file that makes one raises it.
public class LiveRegionTests
{
    static readonly string Root = FindRoot();

    static string FindRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) { root = Path.GetDirectoryName(root)!; }
        return root;
    }

    [Fact]
    public void Every_live_region_the_app_makes_in_code_is_announced_by_raising_its_change()
    {
        var silent = Directory.EnumerateFiles(Path.Combine(Root, "src", "AgentBridge.App"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f) is var code && code.Contains("SetLiveSetting(", StringComparison.Ordinal) && !code.Contains("AutomationEvents.LiveRegionChanged", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(Root, f));

        Assert.Empty(silent);
    }

    // The grant list's status line is announced once, through ReceiptMarkView.SetAnnouncement, whose
    // announcer gates the first draw, hushed and stale changes. A second path (a direct live setting
    // or a raised LiveRegionChanged) would say it twice and skip that gating. A source guard: the
    // WinUI view cannot be built here, so this is not a UIA event count.
    [Fact]
    public void Grant_list_status_is_announced_once_through_the_announcer()
    {
        var code = File.ReadAllText(Path.Combine(Root, "src", "AgentBridge.App", "GrantListView.cs"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(code, @"ReceiptMarkView\.SetAnnouncement\(status,"));
        Assert.DoesNotContain("SetLiveSetting(", code, StringComparison.Ordinal);
        Assert.DoesNotContain("RaiseAutomationEvent(", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Show_window_status_binds_the_announcement_and_its_urgency_to_the_live_region()
    {
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace local = "using:AgentBridge.App";
        var details = XDocument.Load(Path.Combine(Root, "src", "AgentBridge.App", "SessionDetails.xaml"));
        var status = Assert.Single(details.Descendants(ui + "TextBlock"), e => (string?)e.Attribute("Text") == "{x:Bind Card.Window.StatusText, Mode=OneWay}");
        Assert.Equal("{x:Bind Card.Window.Announcement, Mode=OneWay}", (string?)status.Attribute(local + "ReceiptMarkView.Announcement"));
        Assert.Equal("{x:Bind Card.Window.AnnouncementUrgent, Mode=OneWay}", (string?)status.Attribute(local + "ReceiptMarkView.Urgent"));
        var clear = Assert.Single(details.Descendants(ui + "TextBlock"), e => (string?)e.Attribute("Text") == "{x:Bind Card.ClearInput.StatusText, Mode=OneWay}");
        Assert.Equal("{x:Bind Card.ClearInput.Announcement, Mode=OneWay}", (string?)clear.Attribute(local + "ReceiptMarkView.Announcement"));
        Assert.Equal("{x:Bind Card.ClearInput.AnnouncementUrgent, Mode=OneWay}", (string?)clear.Attribute(local + "ReceiptMarkView.Urgent"));
    }

    [Fact]
    public void Fleet_label_save_results_are_announced_through_the_live_region()
    {
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace local = "using:AgentBridge.App";
        var details = XDocument.Load(Path.Combine(Root, "src", "AgentBridge.App", "SessionDetails.xaml"));
        var status = Assert.Single(details.Descendants(ui + "TextBlock"), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "FleetNameStatus");
        Assert.Equal("{x:Bind Card.FleetName.StatusText, Mode=OneWay}", (string?)status.Attribute("Text"));
        Assert.Equal("{x:Bind Card.FleetName.StatusText, Mode=OneWay}", (string?)status.Attribute(local + "ReceiptMarkView.Announcement"));
    }

    // The Launch box's fleet name error appears as the person types or the roster changes (#9688 review): a polite live setting alone raises
    // nothing, so the announcer says it.
    [Fact]
    public void Launch_fleet_name_error_is_announced_through_the_live_region()
    {
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace local = "using:AgentBridge.App";
        var launch = XDocument.Load(Path.Combine(Root, "src", "AgentBridge.App", "LaunchView.xaml"));
        var error = Assert.Single(launch.Descendants(ui + "TextBlock"), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "LaunchFleetNameError");
        Assert.Equal("{x:Bind ViewModel.FleetNameError, Mode=OneWay}", (string?)error.Attribute("Text"));
        Assert.Equal("{x:Bind ViewModel.FleetNameError, Mode=OneWay}", (string?)error.Attribute(local + "ReceiptMarkView.Announcement"));
    }

    // #10469: the Updating screen's line changes as turns finish; a polite live setting alone raises nothing, so the announcer says it.
    [Fact]
    public void Updating_screen_turn_waits_are_announced_through_the_live_region()
    {
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace local = "using:AgentBridge.App";
        var window = XDocument.Load(Path.Combine(Root, "src", "AgentBridge.App", "MainWindow.xaml"));
        var body = Assert.Single(window.Descendants(ui + "TextBlock"), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "UpdatingBody");
        Assert.Equal("{x:Bind ViewModel.AppUpdate.UpdatingBody, Mode=OneWay}", (string?)body.Attribute("Text"));
        Assert.Equal("{x:Bind ViewModel.AppUpdate.UpdatingAnnouncement, Mode=OneWay}", (string?)body.Attribute(local + "ReceiptMarkView.Announcement"));
    }

    [Fact]
    public void Rebinding_session_details_does_not_repeat_a_stored_window_announcement()
    {
        var source = File.ReadAllText(Path.Combine(Root, "src", "AgentBridge.App", "SessionDetails.xaml.cs"));
        var updates = CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<MemberAccessExpressionSyntax>()
            .Where(e => e.Expression.ToString() == "Bindings" && e.Name.Identifier.ValueText == "Update").ToArray();
        Assert.NotEmpty(updates);
        Assert.All(updates, update =>
        {
            var argument = Assert.IsType<ArgumentSyntax>(update.Parent);
            var arguments = Assert.IsType<ArgumentListSyntax>(argument.Parent);
            var call = Assert.IsType<InvocationExpressionSyntax>(arguments.Parent);
            Assert.Equal("ReceiptMarkView.Hushed", call.Expression.ToString());
        });
    }
}
