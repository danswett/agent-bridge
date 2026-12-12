using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.AgentReplies;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Rehearsal;

// Real consoles spend quota; admission is restricted to SRE-marked disposable test VMs.
internal sealed record MachineFacts(string? MarkerJson, string MachineName, string? MachineId, bool Virtual, string? VirtualHost, bool FleetMachine, string? AzureResourceId = null)
{
    public static string MarkerPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AgentBridge", "console-gate", "disposable-vm.json");

    public static MachineFacts Read()
    {
        var marker = File.Exists(MarkerPath) ? File.ReadAllText(MarkerPath) : null;
        if (!OperatingSystem.IsWindows()) { return new(marker, Environment.MachineName, null, false, null, true); }
        static string? Value(string key, string name) => Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + key, name, null) as string;
        var bios = @"HARDWARE\DESCRIPTION\System\BIOS";
        var virtualMachine = Value(bios, "SystemManufacturer") == "Microsoft Corporation" && Value(bios, "SystemProductName") == "Virtual Machine";
        var fleet = new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine }.Any(t => Environment.GetEnvironmentVariable("FLEET_TOOLS", t) is not null);
        return new(marker, Environment.MachineName, Value(@"SOFTWARE\Microsoft\Cryptography", "MachineGuid"),
            virtualMachine,
            Value(@"SOFTWARE\Microsoft\Virtual Machine\Guest\Parameters", "HostName"),
            fleet, marker is not null && virtualMachine && !fleet ? ReadAzureResourceId() : null);
    }

    internal static string? ReadAzureResourceId(HttpMessageHandler? handler = null)
    {
        using var client = new HttpClient(handler ?? new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(2), MaxResponseContentBufferSize = 4096 };
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://169.254.169.254/metadata/instance/compute/resourceId?api-version=2021-02-01&format=text");
        request.Headers.Add("Metadata", "true");
        try
        {
            using var response = client.SendAsync(request).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            return response.Content.ReadAsStringAsync().GetAwaiter().GetResult().Trim();
        }
        // Missing metadata is an explicit azure-unverified refusal, never marker-only admission.
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) { return null; }
    }
}

internal sealed record GateRefusal(string Cause, string Detail);

internal sealed record VmMarker(bool Disposable, string? Kind, string? Machine, string? MachineId, string? Budget, string? Parent, string? ResourceId, DateTimeOffset? ExpiresAt);

internal static class DisposableVmGate
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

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
            : m.ExpiresAt is null || m.ExpiresAt <= DateTimeOffset.UtcNow ? new("marker-expired", "SRE's disposable VM attestation needs a future expiresAt")
            : m.Kind == "azure-vm" && string.IsNullOrWhiteSpace(m.Budget) ? new("no-cost-control", "an Azure test VM's marker must name its SRE-verified budget")
            : m.Kind == "azure-vm" && !Same(m.ResourceId, machine.AzureResourceId) ? new("azure-unverified", "Azure instance metadata must match the marker's resourceId")
            : m.Kind == "hyperv-guest" && (!Same(m.Parent, machine.VirtualHost) || Same(m.Parent, machine.MachineName))
                ? new("not-a-guest", "the marker's parent must match this guest's Hyper-V host and must not be itself")
            : null;
    }

    static bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

// Screen contents and provider error text can contain account details or pasted secrets.
internal sealed record ConsoleCheck(bool Pass, string Detail, int? RowCount = null);

internal sealed class GateSession(AgentKind agent, int processId, IConsoleInjector console)
{
    (string Text, string[] Rows)? submission;
    public AgentKind Agent => agent;
    public int ProcessId => processId;

    public async Task<InjectionResult> SendAsync(string text, SubmitKey submit = SubmitKey.Enter, CancellationToken ct = default)
    {
        submission = null;
        ct.ThrowIfCancellationRequested();
        var words = InjectableText.Collapse(text);
        if (string.IsNullOrWhiteSpace(words)) { return new(InjectionStatus.NothingTyped, "expected text must not be empty or whitespace"); }
        var (box, rows, _) = await BoxAsync(ct);
        if (box is not { Empty: true } || rows is null) { return new(InjectionStatus.NothingTyped, "no reader-certified empty input box; nothing typed"); }
        var before = rows.Take(box.Rows[0].Row).Select(r => r.TrimEnd(' ')).ToArray();
        var end = before.Length;
        while (end > 0 && string.IsNullOrWhiteSpace(before[end - 1])) { end--; }
        before = before[..end];
        // Each chunk and the separate submit pin the real composer so a changed draft cannot inherit later keys.
        var chunks = agent == AgentKind.Claude ? AgentReply.Claude(words, [])!.Sends : [new AgentSend(words, false, null)];
        var prefix = "";
        InjectionResult pasted = new(InjectionStatus.NothingTyped, "nothing typed");
        foreach (var chunk in chunks)
        {
            if (prefix.Length > 0)
            {
                (box, rows, _) = await BoxAsync(ct, reserved: prefix);
                if (box is null || rows is null || box.Empty || !box.Holds(prefix))
                { return new(InjectionStatus.Interrupted, "the partial paste changed; no further keys will be sent"); }
            }
            pasted = await InjectAsync(Held(chunk.Text, SubmitKey.None, chunk.PauseMs == 0 ? 400 : chunk.PauseMs, box, rows));
            ct.ThrowIfCancellationRequested();
            if (pasted.Status != InjectionStatus.Typed) { return prefix.Length == 0 ? pasted : pasted with
                { Status = InjectionStatus.Interrupted, Detail = "the paste stopped after an earlier chunk; no further keys will be sent" }; }
            prefix += chunk.Text;
        }
        if (submit == SubmitKey.None) { return pasted; }
        (box, rows, _) = await BoxAsync(ct, reserved: words);
        if (box is null || rows is null || box.Empty || !box.Holds(words))
        { return pasted with { Status = InjectionStatus.Interrupted, Detail = "the complete pasted text is not in a safe input box; no submit attempted" }; }
        var sent = await InjectAsync(Held("", submit, 200, box, rows));
        ct.ThrowIfCancellationRequested();
        if (sent.Status == InjectionStatus.Typed) { submission = (words, before); }
        return sent.Status == InjectionStatus.Typed ? sent : sent with
        { Status = InjectionStatus.Interrupted, Detail = "the submit was stopped or is uncertain after pasting; no further keys will be sent" };

        Task<InjectionResult> InjectAsync(KeySend send) => console.InjectAsync(processId,
            new KeyPlan([send]) { Proceed = Fence, Final = Fence }, ct);
        string? Fence() => ct.IsCancellationRequested ? "console gate cancelled" : null;
        KeySend Held(string text, SubmitKey key, int pause, Composer box, IReadOnlyList<string> rows)
        {
            if (agent != AgentKind.Copilot) { return new(text, key, 0, pause,
                [.. rows.Select((t, r) => new ScreenRow(r, t.TrimEnd(' '))).Skip(box.Rows[0].Row)], [new(rows.Count, ScreenCheck.BlankFrom, [])]); }
            var footer = box.Rows[^1].Row + 1;
            return new(text, key, 0, pause, box.Rows,
            [
                new(footer, ScreenCheck.WithAny, CopilotInputBoxReader.FooterSigns),
                new(footer, ScreenCheck.WithoutParts, CopilotInputBoxReader.UnsafeFooter),
                new(box.Rows[1].Row, ScreenCheck.NotStartingWith, CopilotInputBoxReader.Bang),
                .. CopilotInputBoxReader.Narrow(new(box.Rows, box.Content)) ? [new ScreenRowCheck(footer, ScreenCheck.WithNone, CopilotInputBoxReader.TurnSigns)] : Array.Empty<ScreenRowCheck>(),
                new(footer + 1, ScreenCheck.BlankFrom, []),
            ]);
        }
    }

    public async Task<ConsoleCheck> InputBoxEmptyAsync(CancellationToken ct = default)
    {
        var (box, rows, problem) = await BoxAsync(ct);
        if (box is null) { return new(false, problem, rows?.Count); }
        return new(box.Empty, $"{agent}'s input box is {(box.Empty ? "empty" : "not empty")}", rows?.Count);
    }

    // Submitted: the words have left the input box and the agent drew them above it. An empty box
    // alone is not enough: words dropped on the floor leave it empty too.
    public async Task<ConsoleCheck> SubmittedAsync(string text, CancellationToken ct = default)
    {
        var expected = Dense(InjectableText.Collapse(text));
        if (expected.Length == 0) { return new(false, "expected text must not be empty or whitespace"); }
        var (box, rows, problem) = await BoxAsync(ct);
        if (box is null || rows is null) { return new(false, problem, rows?.Count); }
        if (!box.Empty) { return new(false, $"{agent}'s input box is not empty", rows?.Count); }
        if (submission is not { } sent || Dense(sent.Text) != expected)
        { return new(false, "a matching successful send is required before checking submission", rows.Count); }
        var transcript = rows.Take(box.Rows[0].Row).Select(r => r.TrimEnd(' ')).ToArray();
        // A redraw or scroll that loses the pre-send prefix cannot prove a new echo.
        if (!transcript.Take(sent.Rows.Length).SequenceEqual(sent.Rows, StringComparer.Ordinal))
        { return new(false, "the pre-send transcript boundary is no longer visible", rows.Count); }
        var added = transcript.Skip(sent.Rows.Length).ToArray();
        var start = Array.FindLastIndex(added, r => r.Length >= 2 && r[1] is ' ' or '\u00a0' && (agent switch
        { AgentKind.Copilot => r[0] == '❯', AgentKind.Claude => r[0] is '>' or '❯', _ => r[0] == '›' }));
        var block = start < 0 ? "" : added[start][2..] + string.Concat(added.Skip(start + 1)
            .TakeWhile(r => r.StartsWith("  ", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(r)
                && !"●•❯>›\u23fa\u23bf\u273b·".Contains(r.TrimStart()[0])));
        return Dense(block) == expected
            ? new(true, $"{agent} drew the complete expected text above its empty input box", rows.Count)
            : new(false, $"{agent} did not draw the complete expected text above its empty input box", rows.Count);
    }

    async Task<(Composer? Box, IReadOnlyList<string>? Rows, string Problem)> BoxAsync(CancellationToken ct, string? reserved = null)
    {
        var screen = await console.ReadScreenAsync(processId, ct);
        if (screen.Rows is not { } rows) { return (null, null, $"{agent}'s screen could not be read"); }
        Composer? box = agent switch
        {
            AgentKind.Copilot => CopilotBox(),
            AgentKind.Claude => ClaudeComposer.Find(rows, maxInputRows: reserved is null ? null : rows.Count, reserved: reserved),
            AgentKind.Codex => CodexBox(),
            _ => null,
        };
        return (box, rows, box is null ? $"{agent}'s input box is not on screen" : "");

        Composer? CodexBox()
        {
            var found = CodexComposer.Find(rows, maxRowsBelow: reserved is null ? null : rows.Count)
                ?? (reserved is null ? null : CodexComposer.Find(rows, maxRowsBelow: rows.Count, reserved: reserved));
            if (found is not null || reserved is null) { return found; }
            var last = rows.Count - 1;
            while (last >= 0 && string.IsNullOrWhiteSpace(rows[last])) { last--; }
            if (last < 2 || !rows[last].Contains(" · ", StringComparison.Ordinal) || !string.IsNullOrWhiteSpace(rows[last - 1])) { return null; }
            var top = last - 2;
            while (top > 0 && !rows[top].StartsWith('›') && !string.IsNullOrWhiteSpace(rows[top])) { top--; }
            if (!rows[top].StartsWith('›')) { return null; }
            var held = new Composer([.. Enumerable.Range(top, last - top - 1).Select(r => new ScreenRow(r, rows[r].TrimEnd(' ')))],
                string.Join(' ', rows.Skip(top).Take(last - top - 1).Select((r, i) => i == 0 ? r[1..] : r)).Trim(), false);
            if (!held.Holds(reserved)) { return null; }
            // Only the proven owned paste may contain dialog words; the reader still checks the real status and padding.
            var proof = rows.Select((r, i) => i >= top && i < last - 1 ? (i == top ? "› " : "  ") + "owned paste" : r).ToArray();
            return CodexComposer.Find(proof, maxRowsBelow: rows.Count) is { Empty: false } ? held : null;
        }

        Composer? CopilotBox()
        {
            var read = CopilotInputBoxReader.Read(rows);
            if (read.Box is { } certified) { return new(certified.Rows, certified.Content, true); }
            // Observation can verify our occupied paste, but never certify an empty box.
            return reserved is not null && read.State is { Main: true, Complete: true, Shell: false, Vim: not CopilotVimMode.Normal, Content.Length: > 0 } s
                && !(s.Working && CopilotInputBoxReader.Narrow(new(s.Rows, s.Content))) ? new(s.Rows, s.Content, false) : null;
        }
    }

    static string Dense(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
}

internal interface IConsoleStarter
{
    int Start(string command, string workDir);
    void Stop(int processId);
}

internal sealed class WindowsConsoleStarter(string host) : IConsoleStarter
{
    readonly Dictionary<int, Process> started = [];

    public int Start(string command, string workDir)
    {
        if (!OperatingSystem.IsWindows()) { throw new PlatformNotSupportedException(); }
        if (!File.Exists(host)) { throw new IOException("the injector folder must also contain agent-bridge-host.exe"); }
        Directory.CreateDirectory(workDir);
        var name = "AgentBridge.ConsoleGate." + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "conhost.exe"))
        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workDir };
        foreach (var arg in new[] { "-ForceNoHandoff", "--", host, "--session-console", name }) { info.ArgumentList.Add(arg); }
        using var launcher = Process.Start(info) ?? throw new IOException("could not start the console bootstrap");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Process? owner = null;
        try
        {
            var id = ConnectAsync(pipe, command, () =>
            {
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid)) { throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()); }
                owner = Process.GetProcessById(checked((int)pid));
                _ = owner.Handle;
                return owner.Id;
            }, deadline.Token).GetAwaiter().GetResult();
            started[id] = owner ?? throw new IOException("console bootstrap has no retained process");
            return id;
        }
        catch { if (owner is not null) { End(owner); } throw; }
    }

    internal static async Task<int> ConnectAsync(NamedPipeServerStream pipe, string command, Func<int> owner, CancellationToken ct)
    {
        await pipe.WaitForConnectionAsync(ct);
        var id = owner();
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        var shell = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        { Application = shell, CommandLine = $"\"{shell}\" /d /c \"mode con: cols=120 lines=40 >nul && {command}\"", Hidden = false, Caps = new SessionJobCaps() }).AsMemory(), ct);
        var child = JsonSerializer.Deserialize<Started>(await reader.ReadLineAsync(ct) ?? throw new IOException("console bootstrap ended"));
        if (child is not { ProcessId: > 0 } || child.StartedAt == default) { throw new IOException("console bootstrap returned no client identity"); }
        await writer.WriteLineAsync("registered".AsMemory(), ct);
        // The job bootstrap stays attached after the client hands off and exits.
        return id;
    }

    public void Stop(int processId)
    {
        if (started.Remove(processId, out var process)) { End(process); }
    }

    static void End(Process process) { using (process) { if (!process.HasExited) { process.Kill(); process.WaitForExit(); } } }
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
}

internal sealed class ConsoleGateHarness(MachineFacts machine, IConsoleStarter starter, IConsoleInjector console, string workDir, TimeSpan? poll = null)
{
    public static readonly AgentKind[] Agents = [AgentKind.Copilot, AgentKind.Claude, AgentKind.Codex];

    readonly TimeSpan every = poll ?? TimeSpan.FromSeconds(1);

    public async Task<(GateSession? Session, ConsoleCheck Ready)> StartAsync(AgentKind agent, string command, TimeSpan timeout, CancellationToken ct)
    {
        if (DisposableVmGate.Check(machine) is { } no) { return (null, new(false, $"refused ({no.Cause}): {no.Detail}")); }
        ct.ThrowIfCancellationRequested();
        var session = new GateSession(agent, starter.Start(command, workDir), console);
        ConsoleCheck ready;
        try { ready = await UntilAsync(() => session.InputBoxEmptyAsync(ct), timeout, ct); }
        catch { Stop(session); throw; }
        if (ready.Pass) { return (session, ready); }
        Stop(session);
        return (null, ready with { Detail = $"{agent} never showed an empty input box: {ready.Detail}" });
    }

    public void Stop(GateSession session) => starter.Stop(session.ProcessId);

    public async Task<Outcome> SelfTestAsync(IReadOnlyDictionary<AgentKind, string> commands, TimeSpan timeout, CancellationToken ct)
    {
        if (DisposableVmGate.Check(machine) is { } no) { return Outcome.Fail($"refused ({no.Cause}): {no.Detail}", new { cause = no.Cause }); }
        var results = new List<(AgentKind Agent, ConsoleCheck Check)>();
        foreach (var agent in Agents)
        {
            ct.ThrowIfCancellationRequested();
            results.Add((agent, await OneAsync(agent, commands[agent], timeout, ct)));
        }
        ct.ThrowIfCancellationRequested();
        var data = results.Select(r => new { agent = r.Agent.ToString(), pass = r.Check.Pass, detail = r.Check.Detail, rowCount = r.Check.RowCount }).ToList();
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
            // Bind the complete expected echo to this run, not an earlier transcript.
            var text = $"{Guid.NewGuid():N}"[..12] + " console gate self-test, reply only OK";
            var typed = await session.SendAsync(text, ct: ct);
            if (typed.Status != InjectionStatus.Typed) { return new(false, $"send {typed.Status}"); }
            var submitted = await UntilAsync(() => session.SubmittedAsync(text, ct), timeout, ct);
            return submitted.Pass ? await session.InputBoxEmptyAsync(ct) : submitted;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        { ct.ThrowIfCancellationRequested(); return new(false, $"harness error: {e.GetType().Name}"); }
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
