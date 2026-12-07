using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Rehearsal.Tests;

// The console gate's harness (#6095), with fakes for the machine, the consoles and the screens:
// no real console is started here, and none may be off a marked disposable test VM.
public class ConsoleGateTests
{
    const string Name = "gate-vm-01";
    const string Id = "6f1c0d2e-0000-4000-8000-000000000001";
    static readonly Dictionary<AgentKind, string> Commands = new() { [AgentKind.Copilot] = "copilot", [AgentKind.Claude] = "claude", [AgentKind.Codex] = "codex" };

    static string Marker(string kind = "azure-vm", string machine = Name, string id = Id, string? budget = "gate-vm-budget", string? parent = null, bool disposable = true) =>
        JsonSerializer.Serialize(new { disposable, kind, machine, machineId = id, budget, parent });

    static MachineFacts Azure(string? marker) => new(marker, Name, Id, Virtual: true, VirtualHost: "azure-node-17", FleetMachine: false);

    static ConsoleGateHarness Harness(MachineFacts machine, FakeStarter starter, FakeConsole console) =>
        new(machine, starter, console, "work", TimeSpan.FromMilliseconds(1));

    static string[] Copilot(string above, string box) =>
        [above, "", "╻" + new string('▄', 40), "┃" + (box.Length > 0 ? " " + box : ""), "╹" + new string('▀', 40), " Interactive · Allow All · / commands · ? help"];

    static string[] Claude(string above, string box = "") => [above, "", new string('─', 40), "> " + box, new string('─', 40), "  ⏵⏵ auto mode on"];

    static string[] Codex(string above) => [above, "", "› Ask Codex to do anything", "", "  GPT-6.1-Sol default · ~\\gate", "  ? for shortcuts"];

    [Fact]
    public async Task An_unmarked_machine_is_refused_by_name_before_any_console_starts()
    {
        Assert.Equal("no-marker", DisposableVmGate.Check(Azure(null))?.Cause);
        var starter = new FakeStarter();
        var harness = Harness(Azure(null), starter, new FakeConsole());

        var outcome = await harness.SelfTestAsync(Commands, TimeSpan.FromSeconds(5), CancellationToken.None);
        var (session, ready) = await harness.StartAsync(AgentKind.Copilot, "copilot", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(Verdict.Fail, outcome.Verdict);
        Assert.Contains("refused (no-marker)", outcome.Detail);
        Assert.Null(session);
        Assert.Contains("refused (no-marker)", ready.Detail);
        Assert.Empty(starter.Started);
    }

    [Fact]
    public void A_marker_that_does_not_prove_a_disposable_test_vm_off_the_fleet_is_refused_with_its_cause()
    {
        var cases = new (MachineFacts Machine, string Cause)[]
        {
            (Azure("{not json"), "marker-unreadable"),
            (Azure(Marker(disposable: false)), "marker-unreadable"),
            (Azure(Marker(kind: "laptop")), "marker-unreadable"),
            (Azure(Marker(machine: "other-vm")), "marker-other-machine"),
            (Azure(Marker(id: "another-id")), "marker-other-machine"),
            (Azure(Marker()) with { MachineId = null }, "marker-other-machine"),
            (Azure(Marker()) with { FleetMachine = true }, "fleet-machine"),
            (Azure(Marker()) with { Virtual = false }, "not-virtual"),
            (Azure(Marker(budget: " ")), "no-cost-control"),
            (Azure(Marker(kind: "hyperv-guest", parent: "fleet-vm-7")), "not-a-guest"),
            (Azure(Marker(kind: "hyperv-guest", parent: Name)) with { VirtualHost = Name }, "not-a-guest"),
            (Azure(Marker(kind: "hyperv-guest")) with { VirtualHost = null }, "not-a-guest"),
        };
        foreach (var (machine, cause) in cases) { Assert.Equal(cause, DisposableVmGate.Check(machine)?.Cause); }
    }

    [Fact]
    public void A_marked_azure_vm_with_a_cost_control_or_a_hyperv_guest_of_its_named_fleet_vm_may_run()
    {
        Assert.Null(DisposableVmGate.Check(Azure(Marker())));
        Assert.Null(DisposableVmGate.Check(Azure(Marker(kind: "hyperv-guest", budget: null, parent: "fleet-vm-7")) with { VirtualHost = "FLEET-VM-7" }));
    }

    [Fact]
    public async Task Words_still_in_the_box_are_not_submitted_and_words_drawn_above_an_empty_box_are()
    {
        var console = new FakeConsole();
        var copilot = new GateSession(AgentKind.Copilot, 42, console);
        console.Render = (_, _) => Copilot("● Done.", "hello gate");
        Assert.False((await copilot.SubmittedAsync("hello gate")).Pass);
        Assert.False((await copilot.InputBoxEmptyAsync()).Pass);
        console.Render = (_, _) => Copilot("❯ hello gate", "");
        Assert.True((await copilot.SubmittedAsync("hello gate")).Pass);
        Assert.True((await copilot.InputBoxEmptyAsync()).Pass);
        // An empty box with the words drawn nowhere is words lost, not submitted.
        console.Render = (_, _) => Copilot("● Done.", "");
        Assert.False((await copilot.SubmittedAsync("hello gate")).Pass);

        console.Render = (_, _) => Claude("> hello gate");
        Assert.True((await new GateSession(AgentKind.Claude, 42, console).SubmittedAsync("hello gate")).Pass);
        console.Render = (_, _) => Codex("› hello gate");
        Assert.True((await new GateSession(AgentKind.Codex, 42, console).SubmittedAsync("hello gate")).Pass);
    }

    [Fact]
    public async Task A_screen_without_the_agents_input_box_fails_both_checks_and_keeps_the_rows_it_read()
    {
        var console = new FakeConsole { Render = (_, _) => ["Do you want to proceed?", " > 1. Yes", "Esc to cancel"] };
        var claude = new GateSession(AgentKind.Claude, 42, console);

        var empty = await claude.InputBoxEmptyAsync();
        var submitted = await claude.SubmittedAsync("hello gate");

        Assert.False(empty.Pass);
        Assert.False(submitted.Pass);
        Assert.Contains("Claude's input box is not on screen", empty.Detail);
        Assert.Equal("Esc to cancel", empty.Rows![^1]);
    }

    [Fact]
    public async Task The_self_test_sends_once_to_each_agent_and_passes_when_each_is_submitted_with_an_empty_box()
    {
        var starter = new FakeStarter();
        var console = new FakeConsole
        {
            Render = (pid, sent) => pid switch
            {
                1 => Copilot(sent is null ? "● Ready." : "❯ " + sent, ""),
                2 => Claude(sent is null ? "● Ready." : "> " + sent),
                _ => Codex(sent is null ? "● Ready." : "› " + sent),
            },
        };

        var outcome = await Harness(Azure(Marker()), starter, console).SelfTestAsync(Commands, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(Verdict.Pass, outcome.Verdict);
        Assert.Equal(["copilot", "claude", "codex"], starter.Started);
        Assert.Equal([1, 2, 3], console.Sent.Select(s => s.Pid));
        Assert.All(console.Sent, s => Assert.Equal(SubmitKey.Enter, Assert.Single(s.Plan.Sends).Submit));
        Assert.Equal([1, 2, 3], starter.Stopped);
    }

    [Fact]
    public async Task The_self_test_fails_naming_the_agent_whose_words_stayed_in_its_box_and_still_stops_every_console()
    {
        var starter = new FakeStarter();
        var console = new FakeConsole
        {
            Render = (pid, sent) => pid switch
            {
                1 => Copilot(sent is null ? "● Ready." : "❯ " + sent, ""),
                2 => Claude("● Ready.", sent ?? ""),
                _ => Codex(sent is null ? "● Ready." : "› " + sent),
            },
        };

        var outcome = await Harness(Azure(Marker()), starter, console).SelfTestAsync(Commands, TimeSpan.FromMilliseconds(50), CancellationToken.None);

        Assert.Equal(Verdict.Fail, outcome.Verdict);
        Assert.Equal("1 of 3 agents failed: Claude", outcome.Detail);
        Assert.Equal([1, 2, 3], starter.Stopped);
    }

    sealed class FakeStarter : IConsoleStarter
    {
        public List<string> Started { get; } = [];
        public List<int> Stopped { get; } = [];
        public int Start(string command, string workDir) { Started.Add(command); return Started.Count; }
        public void Stop(int processId) => Stopped.Add(processId);
    }

    sealed class FakeConsole : IConsoleInjector
    {
        readonly Dictionary<int, string> sent = [];
        public Func<int, string?, string[]> Render { get; set; } = (_, _) => [];
        public List<(int Pid, KeyPlan Plan)> Sent { get; } = [];

        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            Sent.Add((processId, plan));
            sent[processId] = plan.Sends[0].Text;
            return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed"));
        }

        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConsoleScreen(Render(processId, sent.GetValueOrDefault(processId)), null));
    }
}
