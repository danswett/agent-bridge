using System.Xml.Linq;
using Xunit;

namespace AgentBridge.App.Tests;

// The Launch page's keyboard and screen-reader rules (ui.md 6.15 rule 9, 9.1 A4 and A6, #7714). Source
// guards: the WinUI view cannot be built here, so these read its XAML and code.
public class LaunchAccessibilityTests
{
    static readonly string Root = FindRoot();

    static string FindRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) { root = Path.GetDirectoryName(root)!; }
        return root;
    }

    static XDocument View() => XDocument.Load(Path.Combine(Root, "src", "AgentBridge.App", "LaunchView.xaml"));

    static string? Attr(XElement e, string name) =>
        e.Attributes().FirstOrDefault(a => a.Name.LocalName == name || a.Name.LocalName.EndsWith("." + name, StringComparison.Ordinal))?.Value;

    static XElement ById(XDocument view, string automationId) =>
        Assert.Single(view.Descendants(), e => Attr(e, "AutomationProperties.AutomationId") == automationId || Attr(e, "AutomationId") == automationId);

    // A press while the launch is on its way does nothing, so a disabled button would only drop focus
    // to the top of the page (#369).
    [Fact]
    public void Launch_is_never_disabled_and_says_it_is_busy_while_its_request_is_on_its_way()
    {
        var launch = ById(View(), "LaunchButton");
        Assert.Null(launch.Attribute("IsEnabled"));
        Assert.Equal("{x:Bind local:LaunchView.LaunchStyle(ViewModel.CanLaunch), Mode=OneWay}", (string?)launch.Attribute("Style"));
        Assert.Equal("{x:Bind local:LaunchView.LaunchStatus(ViewModel.CanLaunch), Mode=OneWay}", Attr(launch, "ItemStatus"));
    }

    // What is said at a control (a remembered choice gone, the message's size, the fleet name's problem)
    // is heard with it, not only by reading on past it.
    [Theory]
    [InlineData("LaunchAgent", "AgentNote")]
    [InlineData("LaunchWorkspace", "WorkspaceNote")]
    [InlineData("LaunchModel", "ModelNote")]
    [InlineData("LaunchEffort", "EffortNote")]
    [InlineData("LaunchContext", "ContextNote")]
    [InlineData("LaunchPrompt", "CountText")]
    [InlineData("LaunchFleetName", "FleetNameError")]
    public void A_note_at_a_control_is_its_help_text(string control, string note) =>
        Assert.Equal($"{{x:Bind ViewModel.{note}, Mode=OneWay}}", Attr(ById(View(), control), "HelpText"));

    [Fact]
    public void A_launch_that_failed_is_said_assertively_and_progress_politely()
    {
        var code = File.ReadAllText(Path.Combine(Root, "src", "AgentBridge.App", "LaunchView.xaml.cs"));
        Assert.Matches(@"SetLiveSetting\(StatusLine, viewModel\.StatusTone == Tone\.Bad\s+\? Microsoft\.UI\.Xaml\.Automation\.Peers\.AutomationLiveSetting\.Assertive : Microsoft\.UI\.Xaml\.Automation\.Peers\.AutomationLiveSetting\.Polite\);\s+Announce\(StatusLine\);", code);
    }
}
