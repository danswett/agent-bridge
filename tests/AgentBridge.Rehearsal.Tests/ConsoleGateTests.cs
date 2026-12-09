using System.IO.Pipes;
using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Rehearsal.Tests;

// The console gate's harness (#6095), with fakes for the machine, the consoles and the screens:
// no real console is started here, and none may be off a marked disposable test VM.
public class ConsoleGateTests
{
    const string Name = "gate-vm-01";
    const string Id = "6f1c0d2e-0000-4000-8000-000000000001";
    const string Resource = "/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/gate/providers/Microsoft.Compute/virtualMachines/gate-vm-01";
    static readonly Dictionary<AgentKind, string> Commands = new() { [AgentKind.Copilot] = "copilot", [AgentKind.Claude] = "claude", [AgentKind.Codex] = "codex" };

    static string Marker(string kind = "azure-vm", string machine = Name, string id = Id, string? budget = "gate-vm-budget", string? parent = null, bool disposable = true,
        string? resourceId = Resource, DateTimeOffset? expiresAt = null) =>
        JsonSerializer.Serialize(new { disposable, kind, machine, machineId = id, budget, parent, resourceId, expiresAt = expiresAt ?? DateTimeOffset.UtcNow.AddHours(1) });

    static MachineFacts Azure(string? marker) => new(marker, Name, Id, Virtual: true, VirtualHost: "azure-node-17", FleetMachine: false, AzureResourceId: Resource);

    static ConsoleGateHarness Harness(MachineFacts machine, FakeStarter starter, FakeConsole console) =>
        new(machine, starter, console, "work", TimeSpan.FromMilliseconds(1));

    static string[] Copilot(string above, string box) =>
        [above, "", "╻" + new string('▄', 40), .. box.Split('\n').Select(line => "┃" + (line.Length > 0 ? " " + line : "")), "╹" + new string('▀', 40), " Interactive · Allow All · / commands · ? help"];

    static string[] Claude(string above, string box = "") => [above, "", new string('─', 40), .. box.Split('\n').Select((line, i) => (i == 0 ? "> " : "") + line), new string('─', 40), "  ⏵⏵ auto mode on"];

    static string[] Codex(string above) => [above, "", "› Ask Codex to do anything", "", "  GPT-6.1-Sol default · ~\\gate", "  ? for shortcuts"];

    static string[] Screen(AgentKind agent, string draft = "", bool dialog = false) => dialog ? ["private question", " > 1. Yes", "Esc to cancel"] : agent switch
    {
        AgentKind.Copilot => Copilot("", draft),
        AgentKind.Claude => Claude("", draft),
        _ => draft.Length == 0 ? Codex("") : ["", .. draft.Split('\n').Select((line, i) => (i == 0 ? "› " : "") + line), "", "  GPT-6.1-Sol default · ~\\gate", "  1 warning · f2 to view"],
    };

    static string Prompt(AgentKind agent) => agent switch { AgentKind.Copilot => "❯ ", AgentKind.Claude => "> ", _ => "› " };

    static async Task<GateSession> SentSession(AgentKind agent, FakeConsole console, string text, string previous = "")
    {
        console.Render = (_, draft) => [previous, .. Screen(agent, draft ?? "")];
        var session = new GateSession(agent, 42, console);
        Assert.Equal(InjectionStatus.Typed, (await session.SendAsync(text)).Status);
        return session;
    }

    [Theory]
    [InlineData(AgentKind.Copilot, 0)]
    [InlineData(AgentKind.Copilot, 1)]
    [InlineData(AgentKind.Copilot, 2)]
    [InlineData(AgentKind.Claude, 0)]
    [InlineData(AgentKind.Claude, 1)]
    [InlineData(AgentKind.Claude, 2)]
    [InlineData(AgentKind.Claude, 3)]
    [InlineData(AgentKind.Codex, 0)]
    [InlineData(AgentKind.Codex, 1)]
    [InlineData(AgentKind.Codex, 2)]
    public async Task Unexpected_drafts_or_dialogs_block_readiness_to_paste_and_each_worker_write(AgentKind agent, int changedWrite)
    {
        foreach (var change in new[] { "draft", "dialog", "below" })
        {
            var console = new FakeConsole { Render = (_, text) => Screen(agent, text ?? "") };
            var (session, ready) = await Harness(Azure(Marker()), new FakeStarter(), console)
                .StartAsync(agent, "agent", TimeSpan.Zero, CancellationToken.None);
            Assert.True(ready.Pass);
            void Change() => console.Render = (_, text) => change == "below"
                ? [.. Screen(agent, text ?? ""), "Esc to cancel"] : Screen(agent, "private draft", change == "dialog");
            var writes = 0;
            if (changedWrite == 0) { Change(); }
            console.BeforeInject = () => { if (++writes == changedWrite) { Change(); } };
            var result = await session!.SendAsync(agent == AgentKind.Claude ? new string('x', 221) : "hello gate");
            Assert.Equal(changedWrite < 2 ? InjectionStatus.NothingTyped : InjectionStatus.Interrupted, result.Status);
            Assert.Equal(Math.Max(0, changedWrite - 1), console.Sent.Count);
            Assert.All(console.Sent, s => Assert.Equal(SubmitKey.None, Assert.Single(s.Plan.Sends).Submit));
            Assert.Empty(console.Submitted);
        }
    }

    [Theory, Trait("Category", "Network")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_launcher_handoff_keeps_the_job_bootstrap_as_the_console_target(bool launcherExited)
    {
        var name = "gate-test-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var connecting = WindowsConsoleStarter.ConnectAsync(pipe, "copilot", () => 42, deadline.Token);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(deadline.Token);
        using var reader = new StreamReader(client, leaveOpen: true);
        using var writer = new StreamWriter(client, leaveOpen: true) { AutoFlush = true };
        using var request = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!);
        await writer.WriteLineAsync(JsonSerializer.Serialize(new Started(7, DateTimeOffset.UtcNow)));
        Assert.Equal("registered", await reader.ReadLineAsync(deadline.Token));
        var target = await connecting;
        var console = new FakeConsole { Render = (pid, text) => !launcherExited || pid == 42 ? Screen(AgentKind.Copilot, text ?? "") : [] };
        Assert.Equal(InjectionStatus.Typed, (await new GateSession(AgentKind.Copilot, target, console).SendAsync("after handoff")).Status);
        Assert.Equal(JsonValueKind.Object, request.RootElement.GetProperty("Caps").ValueKind);
    }

    [Theory]
    [InlineData(AgentKind.Copilot)]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    [InlineData(AgentKind.Claude, true)]
    public async Task A_paste_that_is_truncated_or_edited_before_readback_is_never_submitted(AgentKind agent, bool chunked = false)
    {
        var expected = chunked ? new string('x', 221) : "hello gate";
        foreach (var draft in new[] { expected[..^1], expected + " private draft" })
        {
            var console = new FakeConsole();
            console.Render = (_, text) => Screen(agent, text is null ? "" : draft);
            Assert.Equal(InjectionStatus.Interrupted, (await new GateSession(agent, 42, console).SendAsync(expected)).Status);
            Assert.Single(console.Sent);
            Assert.Empty(console.Submitted);
        }
    }

    [Theory]
    [InlineData(AgentKind.Copilot)]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    [InlineData(AgentKind.Codex, false)]
    [InlineData(AgentKind.Claude, true, true)]
    [InlineData(AgentKind.Codex, false, false, true)]
    [InlineData(AgentKind.Claude, true, false, false, true)]
    [InlineData(AgentKind.Codex, true, false, false, true)]
    [InlineData(AgentKind.Codex, false, false, false, true)]
    public async Task Complete_wrapped_pastes_preserve_supported_composer_layouts(AgentKind agent, bool fullFooter = true,
        bool longPayload = false, bool unsafeFooter = false, bool tall = false)
    {
        var text = tall ? string.Concat(Enumerable.Repeat("hello", 20)) : longPayload
            ? new string('x', 99) + "\ud83d\ude00" + new string('y', 120) : "Would you like to Esc to cancel";
        var console = new FakeConsole { Render = (_, draft) =>
        {
            var rows = Screen(agent, draft is null ? "" : tall ? string.Join('\n', Enumerable.Repeat("hello", 20)) : draft.Insert(12, "\n"));
            if (!fullFooter && draft is not null) { rows = rows[..^1]; }
            if (unsafeFooter && draft is not null) { rows[^1] += " Esc to cancel"; }
            return rows;
        } };
        var result = await new GateSession(agent, 42, console).SendAsync(text);
        Assert.Equal(unsafeFooter ? InjectionStatus.Interrupted : InjectionStatus.Typed, result.Status);
        if (unsafeFooter) { Assert.Single(console.Sent); Assert.Empty(console.Submitted); return; }
        Assert.Equal(longPayload ? 4 : 2, console.Sent.Count);
        var pastes = console.Sent.Select(s => Assert.Single(s.Plan.Sends)).Where(s => s.Text.Length > 0).ToArray();
        Assert.Equal(text, string.Concat(pastes.Select(s => s.Text)));
        Assert.All(pastes, s => { Assert.Equal(SubmitKey.None, s.Submit); Assert.False(char.IsHighSurrogate(s.Text[^1])); });
        if (longPayload) { Assert.All(pastes, s => Assert.InRange(s.Text.Length, 1, 100)); Assert.All(pastes[..^1], s => Assert.Equal(40, s.PauseAfterMs)); }
        Assert.Contains(42, console.Submitted);
    }

    [Theory]
    [InlineData(" Interactive · Allow All · @ files · # issues")]
    [InlineData(" -- NORMAL -- · Interactive · / commands")]
    [InlineData(" Shell · Allow All · / commands")]
    [InlineData(" ● Working · esc interrupt")]
    public async Task Copilot_requires_its_readers_empty_box_certificate_not_empty_observed_content(string footer)
    {
        var rows = Copilot("hello gate", "   ");
        rows[^1] = footer;
        var session = new GateSession(AgentKind.Copilot, 42, new FakeConsole { Render = (_, _) => rows });
        Assert.False((await session.InputBoxEmptyAsync()).Pass);
        Assert.False((await session.SubmittedAsync("hello gate")).Pass);
    }

    [Fact]
    public async Task Cancellation_before_start_never_launches_a_console()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var starter = new FakeStarter();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Harness(Azure(Marker()), starter, new FakeConsole())
            .StartAsync(AgentKind.Copilot, "copilot", TimeSpan.Zero, stop.Token));
        Assert.Empty(starter.Started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_during_injection_stops_the_current_console_without_starting_the_next(bool workerException)
    {
        using var stop = new CancellationTokenSource();
        var starter = new FakeStarter();
        var console = new FakeConsole { Render = (_, _) => Copilot("", "") };
        console.BeforeInject = () =>
        {
            stop.Cancel();
            if (workerException) { throw new InjectorWorkerException(new OperationCanceledException(stop.Token), Task.CompletedTask); }
        };
        console.Result = new(InjectionStatus.Interrupted, "interrupted");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Harness(Azure(Marker()), starter, console)
            .SelfTestAsync(Commands, TimeSpan.Zero, stop.Token));
        Assert.Equal(["copilot"], starter.Started);
        Assert.Equal([1], starter.Stopped);
    }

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
            (Azure(Marker()) with { AzureResourceId = null }, "azure-unverified"),
            (Azure(Marker(resourceId: null)), "azure-unverified"),
            (Azure(Marker(resourceId: Resource + "-other")), "azure-unverified"),
            (Azure(Marker(expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1))), "marker-expired"),
            (Azure(Marker().Replace("expiresAt", "missingExpiry", StringComparison.Ordinal)), "marker-expired"),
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

    [Theory]
    [InlineData(System.Net.HttpStatusCode.OK)]
    [InlineData(System.Net.HttpStatusCode.Forbidden)]
    [InlineData(System.Net.HttpStatusCode.TemporaryRedirect)]
    public void Azure_identity_comes_from_metadata_and_failed_reads_do_not_attest_a_vm(System.Net.HttpStatusCode status)
    {
        var id = MachineFacts.ReadAzureResourceId(new MetadataHandler(status));
        Assert.Equal(status == System.Net.HttpStatusCode.OK ? Resource : null, id);
    }

    [Theory]
    [InlineData(AgentKind.Copilot)]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    public async Task Submission_requires_a_matching_send_complete_sanitized_echo_and_an_empty_box(AgentKind agent)
    {
        foreach (var text in new[] { "hello gate", "hello\u001b\u0007gate\ud800" })
        {
            var expected = InjectableText.Collapse(text);
            var console = new FakeConsole { Render = (_, _) => [Prompt(agent) + expected, .. Screen(agent)] };
            Assert.False((await new GateSession(agent, 42, console).SubmittedAsync(text)).Pass);
            var session = await SentSession(agent, console, text);
            foreach (var draft in new[] { expected, "private draft" })
            {
                console.Render = (_, _) => Screen(agent, draft);
                Assert.False((await session.SubmittedAsync(text)).Pass);
                console.Render = (_, _) => [Prompt(agent) + expected, .. Screen(agent, draft)];
                var checks = new[] { await session.SubmittedAsync(text), await session.InputBoxEmptyAsync() };
                Assert.All(checks, c => Assert.False(c.Pass));
                Assert.DoesNotContain("private draft", JsonSerializer.Serialize(checks));
            }
            console.Render = (_, _) => [Prompt(agent) + expected, .. Screen(agent)];
            Assert.True((await session.SubmittedAsync(text)).Pass);
            Assert.True((await session.InputBoxEmptyAsync()).Pass);
            foreach (var empty in new[] { "", " \t\r\n\u00a0" }) { Assert.False((await session.SubmittedAsync(empty)).Pass); }
            console.Render = (_, _) => Screen(agent);
            Assert.False((await session.SubmittedAsync(text)).Pass);
        }
    }

    [Fact]
    public async Task A_screen_without_the_agents_input_box_fails_both_checks_without_disclosing_screen_text()
    {
        var console = new FakeConsole { Render = (_, _) => ["private-screen-content", " > 1. Yes", "Esc to cancel"] };
        var claude = new GateSession(AgentKind.Claude, 42, console);

        var empty = await claude.InputBoxEmptyAsync();
        var submitted = await claude.SubmittedAsync("hello gate");

        Assert.False(empty.Pass);
        Assert.False(submitted.Pass);
        Assert.Contains("Claude's input box is not on screen", empty.Detail);
        Assert.DoesNotContain("private-screen-content", JsonSerializer.Serialize(new[] { empty, submitted }));
    }

    [Theory]
    [InlineData(AgentKind.Copilot)]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    [InlineData(AgentKind.Copilot, true)]
    [InlineData(AgentKind.Claude, true)]
    [InlineData(AgentKind.Codex, true)]
    [InlineData(AgentKind.Copilot, false, true)]
    [InlineData(AgentKind.Claude, false, true)]
    [InlineData(AgentKind.Codex, false, true)]
    [InlineData(AgentKind.Copilot, false, true, "\u23bf")]
    [InlineData(AgentKind.Claude, false, true, "\u23bf")]
    [InlineData(AgentKind.Codex, false, true, "\u23bf")]
    public async Task Submission_requires_the_complete_expected_text_even_when_it_wraps(AgentKind agent, bool oldEcho = false, bool indentedAssistant = false, string glyph = "●")
    {
        var expected = "0123456789ab console gate self-test, reply only " + glyph + " OK";
        var console = new FakeConsole();
        var session = await SentSession(agent, console, expected, oldEcho ? Prompt(agent) + expected : "");
        if (oldEcho)
        {
            console.Render = (_, _) => [Prompt(agent) + expected, .. Screen(agent)];
            Assert.False((await session.SubmittedAsync(expected)).Pass);
            console.Render = (_, _) => [Prompt(agent) + expected, "", Prompt(agent) + expected, .. Screen(agent)];
            Assert.True((await session.SubmittedAsync(expected)).Pass);
            console.Render = (_, _) => ["changed prefix", Prompt(agent) + expected, .. Screen(agent)];
            Assert.False((await session.SubmittedAsync(expected)).Pass);
            return;
        }
        console.Render = (_, _) => [Prompt(agent) + expected[..^1], .. Screen(agent)];
        Assert.False((await session.SubmittedAsync(expected)).Pass);
        console.Render = (_, _) => [Prompt(agent) + expected[..27], .. Screen(agent)];
        Assert.False((await session.SubmittedAsync(expected)).Pass);
        console.Render = (_, _) => [Prompt(agent) + expected[..^4], (indentedAssistant ? "  " : "") + glyph + " OK", .. Screen(agent)];
        Assert.False((await session.SubmittedAsync(expected)).Pass);
        console.Render = (_, _) => [Prompt(agent) + expected[..27], "  " + expected[27..], .. Screen(agent)];
        Assert.True((await session.SubmittedAsync(expected)).Pass);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(2, false, "! hello gate", false)]
    [InlineData(2, false, "!", false)]
    [InlineData(2, false, "hello ! gate")]
    public async Task Spinner_redraws_are_safe_but_unsafe_modes_and_pending_shell_prefixes_block_writes(int changedWrite,
        bool unsafeMode = false, string text = "hello gate", bool submitAllowed = true)
    {
        var tick = false;
        var console = new FakeConsole { Render = (_, text) =>
        {
            var rows = Copilot("", text ?? "").Select(r => r.Replace(new string('▄', 40), new string('▄', 100), StringComparison.Ordinal)
                .Replace(new string('▀', 40), new string('▀', 100), StringComparison.Ordinal)).ToArray();
            rows[^1] = $" {(tick && unsafeMode ? "Shell" : "Interactive")} · {(tick ? "◐" : "●")} Working · esc interrupt";
            return rows;
        } };
        var writes = 0;
        console.BeforeInject = () => { if (++writes == changedWrite) { tick = true; } };
        Assert.Equal(!unsafeMode && submitAllowed ? InjectionStatus.Typed : changedWrite == 1 ? InjectionStatus.NothingTyped : InjectionStatus.Interrupted,
            (await new GateSession(AgentKind.Copilot, 42, console).SendAsync(text)).Status);
        Assert.Equal(!unsafeMode && submitAllowed, console.Submitted.Contains(42));
    }
    [Theory]
    [InlineData("")]
    [InlineData("\u00a0")]
    public async Task Codex_is_not_empty_without_its_readers_empty_footer(string draft)
    {
        var console = new FakeConsole { Render = (_, _) => ["› hello gate", "", "› " + draft, "", "  GPT-6.1-Sol default · ~\\gate"] };
        var session = new GateSession(AgentKind.Codex, 42, console);
        Assert.False((await session.InputBoxEmptyAsync()).Pass);
        Assert.False((await session.SubmittedAsync("hello gate")).Pass);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_self_test_checks_each_agent_and_stops_every_owned_console_even_after_failure(bool stuck)
    {
        var starter = new FakeStarter();
        var console = new FakeConsole();
        console.Render = (pid, sent) => ["● Ready.", .. (sent is not null && !console.Submitted.Contains(pid)
            ? Screen(ConsoleGateHarness.Agents[pid - 1], sent) : pid switch
            {
                1 => Copilot(sent is null ? "" : "❯ " + sent, ""),
                2 => Claude(sent is null || stuck ? "" : "> " + sent, stuck ? sent ?? "" : ""),
                _ => Codex(sent is null ? "" : "› " + sent),
            })];
        var outcome = await Harness(Azure(Marker()), starter, console).SelfTestAsync(Commands, TimeSpan.FromMilliseconds(stuck ? 50 : 5000), CancellationToken.None);
        Assert.Equal(stuck ? Verdict.Fail : Verdict.Pass, outcome.Verdict);
        if (stuck) { Assert.Equal("1 of 3 agents failed: Claude", outcome.Detail); }
        Assert.DoesNotContain("console gate self-test", JsonSerializer.Serialize(outcome));
        Assert.Equal(["copilot", "claude", "codex"], starter.Started);
        Assert.Equal([1, 2, 3], console.Sent.Where(s => s.Plan.Sends[0].Text.Length > 0).Select(s => s.Pid));
        Assert.Equal([1, 2, 3], console.Submitted.Order());
        Assert.All(console.Sent, s => Assert.False(s.Plan.Sends[0].Text.Length > 0 && s.Plan.Sends[0].Submit != SubmitKey.None));
        Assert.Equal([1, 2, 3], starter.Stopped);
    }
    [Theory]
    [InlineData("screen")]
    [InlineData("send")]
    [InlineData("exception")]
    public async Task Provider_failure_details_are_not_disclosed_in_the_report(string failure)
    {
        const string privateText = "private-provider-content";
        var console = new FakeConsole
        {
            Render = (pid, _) => failure == "exception" ? throw new IOException(privateText) : Screen(ConsoleGateHarness.Agents[pid - 1]),
            ScreenProblem = failure == "screen" ? privateText : null,
            Result = new InjectionResult(InjectionStatus.NothingTyped, privateText),
        };
        var outcome = await Harness(Azure(Marker()), new FakeStarter(), console).SelfTestAsync(Commands, TimeSpan.Zero, CancellationToken.None);
        Assert.Equal(Verdict.Fail, outcome.Verdict);
        Assert.DoesNotContain(privateText, JsonSerializer.Serialize(outcome));
    }

    sealed class MetadataHandler(System.Net.HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("169.254.169.254", request.RequestUri!.Host);
            Assert.Contains("/metadata/instance/compute/resourceId", request.RequestUri.AbsolutePath);
            Assert.Equal("true", Assert.Single(request.Headers.GetValues("Metadata")));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(Resource) });
        }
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
        public HashSet<int> Submitted { get; } = [];
        public Action? BeforeInject { get; set; }
        public string? ScreenProblem { get; set; }
        public InjectionResult Result { get; set; } = new(InjectionStatus.Typed, "typed");

        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            BeforeInject?.Invoke();
            var rows = Render(processId, sent.GetValueOrDefault(processId));
            if (plan.Proceed?.Invoke() is not null || plan.Final?.Invoke() is not null ||
                plan.Sends.Any(s => s.Expect?.Any(e => e.Row >= rows.Length || rows[e.Row].TrimEnd(' ') != e.Text.TrimEnd(' ')) == true ||
                    s.Checks?.Any(c => !c.Passes(rows)) == true))
            { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, "screen changed")); }
            Sent.Add((processId, plan));
            foreach (var send in plan.Sends)
            {
                if (send.Text.Length > 0) { sent[processId] = sent.GetValueOrDefault(processId) + send.Text; }
                if (send.Submit != SubmitKey.None) { Submitted.Add(processId); }
            }
            return Task.FromResult(Result);
        }

        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(ScreenProblem is { } problem ? new ConsoleScreen(null, problem) : new ConsoleScreen(Render(processId, sent.GetValueOrDefault(processId)), null));
        }
    }
}
