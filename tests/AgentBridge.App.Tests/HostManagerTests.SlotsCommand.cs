using AgentBridge.App.Core;
using AgentBridge.HostLauncher;
using AgentBridge.Local;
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
        // #8860: an app still running from a slot is refused by an older host in current\, so the person is told to restart it.
        Assert.Contains("quit Slipgates and start it from the Start menu", off.ToString(), StringComparison.Ordinal);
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

    // hostw is not the app, so a running host refuses its restart: off still turns slots off, but says the host was not
    // moved and exits 3, never "done".
    [Fact]
    [Trait("Category", "Network")]
    public async Task Slots_off_says_a_host_that_refused_its_restart_was_not_moved_and_exits_3()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var m = ActivatedInstall(root);
        host.Start();
        host.On(HostOps.Stop, _ => throw new InvalidOperationException("refused: stopping and restarting are for the person, from the Agent Bridge app"));
        var output = new StringWriter();
        var error = new StringWriter();

        Assert.Equal(3, await SlotsMode.RunAsync(["slots", "off"], m, output, error, () => null));

        Assert.False(SlotActivation.IsOn(root));
        Assert.Contains("0 host(s) restarted", output.ToString());
        Assert.Contains("1 running host(s) were NOT restarted", error.ToString());
        Assert.Contains("for the person", error.ToString());
        Assert.Empty(processes.Started);
    }
}