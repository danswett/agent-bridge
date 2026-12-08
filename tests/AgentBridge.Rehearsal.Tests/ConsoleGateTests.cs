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
    [InlineData(AgentKind.Copilot, false)]
    [InlineData(AgentKind.Copilot, true)]
    [InlineData(AgentKind.Claude, false)]
    [InlineData(AgentKind.Claude, true)]
    [InlineData(AgentKind.Codex, false)]
    [InlineData(AgentKind.Codex, true)]
    public async Task A_draft_or_question_after_readiness_is_never_typed_into(AgentKind agent, bool dialog)
    {
        var console = new FakeConsole { Render = (_, _) => Screen(agent) };
        var harness = Harness(Azure(Marker()), new FakeStarter(), console);
        var (session, ready) = await harness.StartAsync(agent, "agent", TimeSpan.Zero, CancellationToken.None);
        Assert.True(ready.Pass);
        console.Render = (_, _) => Screen(agent, "private draft", dialog);
        Assert.Equal(InjectionStatus.NothingTyped, (await session!.SendAsync("hello gate")).Status);
        Assert.Empty(console.Sent);
    }

    [Theory]
    [InlineData(AgentKind.Copilot, 1)]
    [InlineData(AgentKind.Copilot, 2)]
    [InlineData(AgentKind.Claude, 1)]
    [InlineData(AgentKind.Claude, 2)]
    [InlineData(AgentKind.Codex, 1)]
    [InlineData(AgentKind.Codex, 2)]
    public async Task Each_worker_write_holds_the_fresh_composer_and_never_submits_a_changed_draft_or_dialog(AgentKind agent, int changedWrite)
    {
        foreach (var dialog in new[] { false, true })
        {
            var console = new FakeConsole { Render = (_, text) => Screen(agent, text ?? "") };
            var writes = 0;
            console.BeforeInject = () => { if (++writes == changedWrite) { console.Render = (_, _) => Screen(agent, "private draft", dialog); } };
            var result = await new GateSession(agent, 42, console).SendAsync("hello gate");
            Assert.Equal(changedWrite == 1 ? InjectionStatus.NothingTyped : InjectionStatus.Interrupted, result.Status);
            Assert.Equal(changedWrite - 1, console.Sent.Count);
            Assert.All(console.Sent, s => Assert.Equal(SubmitKey.None, Assert.Single(s.Plan.Sends).Submit));
            Assert.Empty(console.Submitted);
        }
    }

    [Theory]
    [InlineData(AgentKind.Copilot, 1)]
    [InlineData(AgentKind.Copilot, 2)]
    [InlineData(AgentKind.Claude, 1)]
    [InlineData(AgentKind.Claude, 2)]
    [InlineData(AgentKind.Codex, 1)]
    [InlineData(AgentKind.Codex, 2)]
    public async Task A_dialog_below_the_unchanged_composer_also_blocks_the_worker(AgentKind agent, int changedWrite)
    {
        var console = new FakeConsole { Render = (_, text) => Screen(agent, text ?? "") };
        var writes = 0;
        console.BeforeInject = () =>
        {
            if (++writes == changedWrite) { console.Render = (_, text) => [.. Screen(agent, text ?? ""), "Esc to cancel"]; }
        };
        var result = await new GateSession(agent, 42, console).SendAsync("hello gate");
        Assert.Equal(changedWrite == 1 ? InjectionStatus.NothingTyped : InjectionStatus.Interrupted, result.Status);
        Assert.Empty(console.Submitted);
    }

    [Theory]
    [InlineData(AgentKind.Copilot)]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    public async Task A_paste_that_is_truncated_or_edited_before_readback_is_never_submitted(AgentKind agent)
    {
        foreach (var draft in new[] { "hello gat", "hello gate private draft" })
        {
            var console = new FakeConsole();
            console.Render = (_, text) => Screen(agent, text is null ? "" : draft);
            Assert.Equal(InjectionStatus.Interrupted, (await new GateSession(agent, 42, console).SendAsync("hello gate")).Status);
            Assert.Single(console.Sent);
            Assert.Empty(console.Submitted);
        }
    }

    [Theory]
    [InlineData(AgentKind.Copilot)]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    [InlineData(AgentKind.Codex, false)]
    public async Task Complete_wrapped_pastes_preserve_supported_composer_layouts(AgentKind agent, bool fullFooter = true)
    {
        var text = fullFooter ? "Would you like to Esc to cancel" : "hello gate wrapped";
        var console = new FakeConsole { Render = (_, draft) => !fullFooter && draft is not null
            ? Screen(agent, draft.Insert(12, "\n"))[..^1] : Screen(agent, draft?.Insert(12, "\n") ?? "") };
        var result = await new GateSession(agent, 42, console).SendAsync(text);
        Assert.Equal(InjectionStatus.Typed, result.Status);
        Assert.Equal(2, console.Sent.Count);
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

    [Fact]
    public async Task Words_still_in_the_box_are_not_submitted_and_words_drawn_above_an_empty_box_are()
    {
        var console = new FakeConsole { Render = (_, _) => Copilot("❯ hello gate", "") };
        Assert.False((await new GateSession(AgentKind.Copilot, 42, console).SubmittedAsync("hello gate")).Pass);
        var copilot = await SentSession(AgentKind.Copilot, console, "hello gate");
        console.Render = (_, _) => Copilot("● Done.", "hello gate");
        Assert.False((await copilot.SubmittedAsync("hello gate")).Pass);
        Assert.False((await copilot.InputBoxEmptyAsync()).Pass);
        console.Render = (_, _) => Copilot("❯ hello gate", "");
        Assert.True((await copilot.SubmittedAsync("hello gate")).Pass);
        Assert.True((await copilot.InputBoxEmptyAsync()).Pass);
        // An empty box with the words drawn nowhere is words lost, not submitted.
        console.Render = (_, _) => Copilot("● Done.", "");
        Assert.False((await copilot.SubmittedAsync("hello gate")).Pass);

        foreach (var agent in new[] { AgentKind.Claude, AgentKind.Codex })
        {
            console = new();
            var session = await SentSession(agent, console, "hello gate");
            console.Render = (_, _) => [Prompt(agent) + "hello gate", .. Screen(agent)];
            Assert.True((await session.SubmittedAsync("hello gate")).Pass);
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
    [InlineData(AgentKind.Copilot)]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    public async Task Submission_compares_the_sanitized_payload_and_requires_a_send(AgentKind agent)
    {
        const string text = "hello\u001b\u0007gate\ud800";
        var console = new FakeConsole { Render = (_, _) => [Prompt(agent) + InjectableText.Collapse(text), .. Screen(agent)] };
        Assert.False((await new GateSession(agent, 42, console).SubmittedAsync(text)).Pass);
        var session = await SentSession(agent, console, text);
        console.Render = (_, _) => [Prompt(agent) + InjectableText.Collapse(text), .. Screen(agent)];
        Assert.True((await session.SubmittedAsync(text)).Pass);
    }

    [Theory]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    [InlineData(AgentKind.Codex, false)]
    public async Task A_complete_visible_twenty_row_paste_can_be_submitted(AgentKind agent, bool fullFooter = true)
    {
        var console = new FakeConsole { Render = (_, text) =>
        {
            var rows = Screen(agent, text is null ? "" : string.Join('\n', Enumerable.Repeat("hello", 20)));
            return text is null || fullFooter ? rows : rows[..^1];
        } };
        Assert.Equal(InjectionStatus.Typed, (await new GateSession(agent, 42, console).SendAsync(string.Concat(Enumerable.Repeat("hello", 20)))).Status);
        Assert.Contains(42, console.Submitted);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task Spinner_only_redraws_do_not_stop_either_write_but_unsafe_modes_do(int changedWrite, bool unsafeMode = false)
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
        Assert.Equal(!unsafeMode ? InjectionStatus.Typed : changedWrite == 1 ? InjectionStatus.NothingTyped : InjectionStatus.Interrupted,
            (await new GateSession(AgentKind.Copilot, 42, console).SendAsync("hello gate")).Status);
        Assert.Equal(!unsafeMode, console.Submitted.Contains(42));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t\r\n\u00a0")]
    public async Task An_empty_expectation_cannot_be_submitted(string text)
    {
        var console = new FakeConsole { Render = (_, _) => Copilot("unchanged", "") };
        Assert.False((await new GateSession(AgentKind.Copilot, 42, console).SubmittedAsync(text)).Pass);
    }

    [Fact]
    public async Task Submission_requires_an_empty_box_even_when_the_complete_text_is_above_it()
    {
        var console = new FakeConsole { Render = (_, _) => Claude("> hello gate", "another draft") };
        var session = new GateSession(AgentKind.Claude, 42, console);
        var result = await session.SubmittedAsync("hello gate");
        Assert.False(result.Pass);
        var empty = await session.InputBoxEmptyAsync();
        Assert.DoesNotContain("another draft", JsonSerializer.Serialize(new[] { result, empty }));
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

    [Fact]
    public async Task The_self_test_sends_once_to_each_agent_and_passes_when_each_is_submitted_with_an_empty_box()
    {
        var starter = new FakeStarter();
        var console = new FakeConsole();
        console.Render = (pid, sent) => ["● Ready.", .. (sent is not null && !console.Submitted.Contains(pid)
            ? Screen(ConsoleGateHarness.Agents[pid - 1], sent) : pid switch
            {
                1 => Copilot(sent is null ? "" : "❯ " + sent, ""),
                2 => Claude(sent is null ? "" : "> " + sent),
                _ => Codex(sent is null ? "" : "› " + sent),
            })];

        var outcome = await Harness(Azure(Marker()), starter, console).SelfTestAsync(Commands, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(Verdict.Pass, outcome.Verdict);
        Assert.Equal(["copilot", "claude", "codex"], starter.Started);
        Assert.Equal([1, 2, 3], console.Sent.Where(s => s.Plan.Sends[0].Text.Length > 0).Select(s => s.Pid));
        Assert.Equal([1, 2, 3], console.Submitted.Order());
        Assert.All(console.Sent, s => Assert.False(s.Plan.Sends[0].Text.Length > 0 && s.Plan.Sends[0].Submit != SubmitKey.None));
        Assert.Equal([1, 2, 3], starter.Stopped);
    }

    [Fact]
    public async Task The_self_test_fails_naming_the_agent_whose_words_stayed_in_its_box_and_still_stops_every_console()
    {
        var starter = new FakeStarter();
        var console = new FakeConsole();
        console.Render = (pid, sent) => ["● Ready.", .. (sent is not null && !console.Submitted.Contains(pid)
            ? Screen(ConsoleGateHarness.Agents[pid - 1], sent) : pid switch
            {
                1 => Copilot(sent is null ? "" : "❯ " + sent, ""),
                2 => Claude("", sent ?? ""),
                _ => Codex(sent is null ? "" : "› " + sent),
            })];

        var outcome = await Harness(Azure(Marker()), starter, console).SelfTestAsync(Commands, TimeSpan.FromMilliseconds(50), CancellationToken.None);

        Assert.Equal(Verdict.Fail, outcome.Verdict);
        Assert.Equal("1 of 3 agents failed: Claude", outcome.Detail);
        Assert.DoesNotContain("console gate self-test", JsonSerializer.Serialize(outcome));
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
            Render = (pid, _) => failure == "exception" ? throw new IOException(privateText) : pid switch
            {
                1 => Copilot("", ""),
                2 => Claude(""),
                _ => Codex(""),
            },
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
                if (send.Text.Length > 0) { sent[processId] = send.Text; }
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
