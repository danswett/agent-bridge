using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.AgentReplies;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;
using Microsoft.Win32;

namespace AgentBridge.Rehearsal;

// The real-console messaging gate's harness (#6095, under #6094): real Copilot, Claude and Codex
// sessions in their own consoles, sent to with the host's injector worker and judged only by what
// their screens show. Real keys spend real quota, so it runs only on a marked disposable test VM.

// What the refusal gate reads of this machine: SRE's marker, the machine's name and id, whether its
// firmware is a VM's, the Hyper-V host it reports (Data Exchange's HostName), and the fleet's tools.
internal sealed record MachineFacts(string? MarkerJson, string MachineName, string? MachineId, bool Virtual, string? VirtualHost, bool FleetMachine)
{
    public static string MarkerPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AgentBridge", "console-gate", "disposable-vm.json");

    public static MachineFacts Read()
    {
        var marker = File.Exists(MarkerPath) ? File.ReadAllText(MarkerPath) : null;
        if (!OperatingSystem.IsWindows()) { return new(marker, Environment.MachineName, null, false, null, true); }
        static string? Value(string key, string name) => Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + key, name, null) as string;
        var bios = @"HARDWARE\DESCRIPTION\System\BIOS";
        return new(marker, Environment.MachineName, Value(@"SOFTWARE\Microsoft\Cryptography", "MachineGuid"),
            Value(bios, "SystemManufacturer") == "Microsoft Corporation" && Value(bios, "SystemProductName") == "Virtual Machine",
            Value(@"SOFTWARE\Microsoft\Virtual Machine\Guest\Parameters", "HostName"),
            new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine }.Any(t => Environment.GetEnvironmentVariable("FLEET_TOOLS", t) is not null));
    }
}

internal sealed record GateRefusal(string Cause, string Detail);

internal sealed record VmMarker(bool Disposable, string? Kind, string? Machine, string? MachineId, string? Budget, string? Parent);

internal static class DisposableVmGate
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Why real consoles must not run here, or null when this is a marked disposable test VM: SRE's
    // marker naming this very machine, firmware that is a virtual machine's, none of the fleet's
    // tools, and either an Azure VM with a cost control or a Hyper-V guest of the fleet VM it names
    // (never that fleet VM itself, which runs the live bridge).
    public static GateRefusal? Check(MachineFacts machine)
    {
        if (machine.MarkerJson is null) { return new("no-marker", $"{MachineFacts.MarkerPath} is missing; real consoles run only on a disposable test VM that SRE marked"); }
        VmMarker? m;
        try { m = JsonSerializer.Deserialize<VmMarker>(machine.MarkerJson, Json); }
        catch (JsonException) { m = null; }
        return m is not { Disposable: true, Kind: "azure-vm" or "hyperv-guest" } ? new("marker-unreadable", "the marker must say disposable true and kind azure-vm or hyperv-guest")
            : !Same(m.Machine, machine.MachineName) || !Same(m.MachineId, machine.MachineId) ? new("marker-other-machine", $"the marker names another machine than {machine.MachineName}: copied, or the VM was cloned after marking")
            : machine.FleetMachine ? new("fleet-machine", "FLEET_TOOLS is set: this is a fleet or owner machine, never a test VM")
            : !machine.Virtual ? new("not-virtual", "this machine's firmware is not a virtual machine's")
            : m.Kind == "azure-vm" && string.IsNullOrWhiteSpace(m.Budget) ? new("no-cost-control", "an Azure test VM's marker must name the budget that caps its cost")
            : m.Kind == "hyperv-guest" && (!Same(m.Parent, machine.VirtualHost) || Same(m.Parent, machine.MachineName))
                ? new("not-a-guest", $"the marker's parent ({m.Parent}) is not the Hyper-V host this guest reports ({machine.VirtualHost})")
            : null;
    }

    static bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

// What a check read back from the console: pass or not, why, and the rows it judged.
internal sealed record ConsoleCheck(bool Pass, string Detail, IReadOnlyList<string>? Rows = null);

// One started agent console: what scenarios send through and check against.
internal sealed class GateSession(AgentKind agent, int processId, IConsoleInjector console)
{
    // Enough of the words to find them where the agent echoes them, short enough to sit on one row.
    const int Echoed = 24;

    public AgentKind Agent => agent;
    public int ProcessId => processId;

    public Task<InjectionResult> SendAsync(string text, SubmitKey submit = SubmitKey.Enter, CancellationToken ct = default) =>
        console.InjectAsync(processId, new KeyPlan([new KeySend(text, submit, EnterDelayMs: 400, PauseAfterMs: 200)]), ct);

    public async Task<ConsoleCheck> InputBoxEmptyAsync(CancellationToken ct = default)
    {
        var (box, rows, problem) = await BoxAsync(ct);
        if (box is null) { return new(false, problem, rows); }
        // The readers' own emptiness: a draft of only non-breaking spaces is still a draft.
        return box.Value.Content.Length == 0 ? new(true, $"{agent}'s input box is empty", rows) : new(false, $"{agent}'s input box holds \"{box.Value.Content}\"", rows);
    }

    // Submitted: the words have left the input box and the agent drew them above it. An empty box
    // alone is not enough: words dropped on the floor leave it empty too.
    public async Task<ConsoleCheck> SubmittedAsync(string text, CancellationToken ct = default)
    {
        var (box, rows, problem) = await BoxAsync(ct);
        if (box is null) { return new(false, problem, rows); }
        var head = Dense(text)[..Math.Min(Echoed, Dense(text).Length)];
        if (head.Length > 0 && Dense(box.Value.Content).Contains(head, StringComparison.Ordinal)) { return new(false, $"the words are still in {agent}'s input box", rows); }
        return Dense(string.Concat(rows!.Take(box.Value.Top))).Contains(head, StringComparison.Ordinal)
            ? new(true, $"{agent} drew the words above its input box", rows)
            : new(false, $"{agent} did not draw the words above its input box", rows);
    }

    async Task<((int Top, string Content)? Box, IReadOnlyList<string>? Rows, string Problem)> BoxAsync(CancellationToken ct)
    {
        var screen = await console.ReadScreenAsync(processId, ct);
        if (screen.Rows is not { } rows) { return (null, null, $"{agent}'s screen could not be read: {screen.Problem}"); }
        // The host's own readers, so the gate sees the box as delivery does; Copilot's state is read
        // whatever the box holds, while its refusals depend on it.
        (int, string)? box = agent switch
        {
            AgentKind.Copilot => CopilotInputBoxReader.Read(rows).State is { Main: true, Complete: true } s ? (s.Rows[0].Row, s.Content) : null,
            AgentKind.Claude => ClaudeComposer.Find(rows) is { } c ? (c.Rows[0].Row, c.Empty ? "" : c.Content) : null,
            AgentKind.Codex => CodexComposer.Find(rows) is { } c ? (c.Rows[0].Row, c.Empty ? "" : c.Content) : null,
            _ => null,
        };
        return (box, rows, box is null ? $"{agent}'s input box is not on screen" : "");
    }

    static string Dense(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
}

// Starts an agent's command in its own new console and ends only what it started.
internal interface IConsoleStarter
{
    int Start(string command, string workDir);
    void Stop(int processId);
}

internal sealed class WindowsConsoleStarter : IConsoleStarter
{
    // Kept by object, so Stop never ends a later process that was given the same id.
    readonly Dictionary<int, Process> started = [];

    public int Start(string command, string workDir)
    {
        Directory.CreateDirectory(workDir);
        var shell = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        var process = Process.Start(new ProcessStartInfo(shell, $"/d /c \"mode con: cols=120 lines=40 >nul && {command}\"") { UseShellExecute = true, WorkingDirectory = workDir })
            ?? throw new IOException($"could not start {command}");
        started[process.Id] = process;
        return process.Id;
    }

    public void Stop(int processId)
    {
        // Kill is a no-op once the process has exited.
        if (started.Remove(processId, out var process)) { using (process) { process.Kill(entireProcessTree: true); } }
    }
}

internal sealed class ConsoleGateHarness(MachineFacts machine, IConsoleStarter starter, IConsoleInjector console, string workDir, TimeSpan? poll = null)
{
    public static readonly AgentKind[] Agents = [AgentKind.Copilot, AgentKind.Claude, AgentKind.Codex];

    readonly TimeSpan every = poll ?? TimeSpan.FromSeconds(1);

    // A session of the agent in its own new console, once its input box is on screen and empty.
    // Refused before anything starts unless this machine is a marked disposable test VM.
    public async Task<(GateSession? Session, ConsoleCheck Ready)> StartAsync(AgentKind agent, string command, TimeSpan timeout, CancellationToken ct)
    {
        if (DisposableVmGate.Check(machine) is { } no) { return (null, new(false, $"refused ({no.Cause}): {no.Detail}")); }
        var session = new GateSession(agent, starter.Start(command, workDir), console);
        ConsoleCheck ready;
        try { ready = await UntilAsync(() => session.InputBoxEmptyAsync(ct), timeout, ct); }
        catch { Stop(session); throw; }
        if (ready.Pass) { return (session, ready); }
        Stop(session);
        return (null, ready with { Detail = $"{agent} never showed an empty input box: {ready.Detail}" });
    }

    public void Stop(GateSession session) => starter.Stop(session.ProcessId);

    // The harness's self-test: each agent started, sent one line, and judged submitted with its box
    // left empty. It spends one short model turn per agent.
    public async Task<Outcome> SelfTestAsync(IReadOnlyDictionary<AgentKind, string> commands, TimeSpan timeout, CancellationToken ct)
    {
        if (DisposableVmGate.Check(machine) is { } no) { return Outcome.Fail($"refused ({no.Cause}): {no.Detail}", new { cause = no.Cause }); }
        var results = new List<(AgentKind Agent, ConsoleCheck Check)>();
        foreach (var agent in Agents) { results.Add((agent, await OneAsync(agent, commands[agent], timeout, ct))); }
        var data = results.Select(r => new { agent = r.Agent.ToString(), pass = r.Check.Pass, detail = r.Check.Detail, rows = r.Check.Pass ? null : r.Check.Rows }).ToList();
        var failed = results.Where(r => !r.Check.Pass).Select(r => r.Agent.ToString()).ToList();
        return failed.Count == 0
            ? Outcome.Pass($"{Agents.Length} agents submitted and left an empty input box", data)
            : Outcome.Fail($"{failed.Count} of {Agents.Length} agents failed: {string.Join(", ", failed)}", data);
    }

    async Task<ConsoleCheck> OneAsync(AgentKind agent, string command, TimeSpan timeout, CancellationToken ct)
    {
        GateSession? session = null;
        try
        {
            (session, var ready) = await StartAsync(agent, command, timeout, ct);
            if (session is null) { return ready; }
            // The id first, so the part the submitted check looks for is this run's own.
            var text = $"{Guid.NewGuid():N}"[..12] + " console gate self-test, reply only OK";
            var typed = await session.SendAsync(text, ct: ct);
            if (typed.Status != InjectionStatus.Typed) { return new(false, $"send {typed.Status}: {typed.Detail}"); }
            var submitted = await UntilAsync(() => session.SubmittedAsync(text, ct), timeout, ct);
            return submitted.Pass ? await session.InputBoxEmptyAsync(ct) : submitted;
        }
        catch (Exception e) when (e is not OperationCanceledException) { return new(false, $"harness error: {e.Message}"); }
        finally { if (session is not null) { Stop(session); } }
    }

    async Task<ConsoleCheck> UntilAsync(Func<Task<ConsoleCheck>> check, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var result = await check();
            if (result.Pass || DateTimeOffset.UtcNow >= deadline) { return result; }
            await Task.Delay(every, ct);
        }
    }
}
