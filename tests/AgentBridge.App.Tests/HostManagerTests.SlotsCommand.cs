using AgentBridge.App.Core;
using AgentBridge.HostLauncher;
using Xunit;

// `agent-bridge-hostw slots on|off|status` (C6): the person's command-line form of the slot-install switch.
public sealed partial class HostManagerTests
{
    [Theory]
    [InlineData("slots")]
    [InlineData("slots maybe")]
    [InlineData("slots on now")]
    public async Task The_slots_command_takes_only_on_off_or_status(string line)
    {
        var args = line.Split(' ');
        var root = Path.Combine(app, "install");
        var m = RootInstall(root, rootLauncher: false, activated: false, []);
        var error = new StringWriter();

        Assert.True(SlotsMode.Requested(args));
        Assert.Equal(2, await SlotsMode.RunAsync(args, m, new StringWriter(), error, () => null));
        Assert.Contains("usage: agent-bridge-hostw slots on|off|status", error.ToString());
        Assert.False(File.Exists(Path.Combine(root, SlotActivation.FileName)));
    }

    [Fact]
    public void Only_the_slots_verb_is_the_slots_command()
    {
        Assert.False(SlotsMode.Requested(["serve", "--profile", "default"]));
        Assert.False(SlotsMode.Requested([]));
    }

    // On and off are the switch's own methods: on turns slot installs on, off turns them back off, and status says so.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Slots_on_and_off_turn_slot_installs_on_and_off_and_status_says_which()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var logs = new List<string>();
        var m = RootInstall(root, rootLauncher: false, activated: false, logs);

        var on = new StringWriter();
        Assert.Equal(0, await SlotsMode.RunAsync(["slots", "on"], m, on, new StringWriter(), () => null));
        Assert.True(SlotActivation.IsOn(root));
        Assert.StartsWith("slots: on.", on.ToString());
        var status = new StringWriter();
        Assert.Equal(0, await SlotsMode.RunAsync(["slots", "status"], m, status, new StringWriter(), () => null));
        Assert.Equal($"slots: on{Environment.NewLine}install root: {root}{Environment.NewLine}active slot: none (legacy current){Environment.NewLine}", status.ToString());

        var off = new StringWriter();
        Assert.Equal(0, await SlotsMode.RunAsync(["slots", "off"], m, off, new StringWriter(), () => null));
        Assert.False(SlotActivation.IsOn(root));
        Assert.StartsWith("slots: off.", off.ToString());
        Assert.Contains(logs, l => l.StartsWith("slots turned on", StringComparison.Ordinal));
        Assert.Contains(logs, l => l.StartsWith("slots turned off", StringComparison.Ordinal));
        status = new StringWriter();
        await SlotsMode.RunAsync(["slots", "status"], m, status, new StringWriter(), () => null);
        Assert.StartsWith("slots: off" + Environment.NewLine, status.ToString());
    }

    // An agent is refused either way, with exit 4 and nothing written.
    [Theory]
    [InlineData("on")]
    [InlineData("off")]
    [Trait("Category", "Network")]
    public async Task Slots_on_or_off_from_an_agent_is_refused_and_writes_nothing(string verb)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var m = RootInstall(root, rootLauncher: false, activated: false, []);
        var output = new StringWriter();
        var error = new StringWriter();

        Assert.Equal(4, await SlotsMode.RunAsync(["slots", verb], m, output, error, () => "agent session"));

        Assert.Empty(output.ToString());
        Assert.Contains("refused", error.ToString());
        Assert.Contains("agent session", error.ToString());
        Assert.False(File.Exists(Path.Combine(root, SlotActivation.FileName)));
    }
}
