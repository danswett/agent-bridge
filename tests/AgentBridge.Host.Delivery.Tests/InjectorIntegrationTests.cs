using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Delivery.Windows;
using Xunit;
using Xunit.Abstractions;

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) { Skip = "needs Windows consoles"; }
    }
}

public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows()) { Skip = "needs Windows consoles"; }
    }
}

// The real injector worker typing into a real console: a console program of the tests' own
// (agent-bridge-console-echo), started in a new hidden console, which writes down every key
// event it reads. Nothing here touches any console the tests did not create.
// AGENT_BRIDGE_INJECTOR points at a published (NativeAOT) worker; otherwise the build's own.
[Trait("Category", "Process")]
public sealed class InjectorIntegrationTests(ITestOutputHelper output) : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("abinj-").FullName;
    // Each echo by the handle CreateProcess gave, kept open until the end: some tests let an
    // echo exit, and only a handle, never its id, is sure to reach the process started here.
    readonly List<nint> started = [];

    static string Worker => Environment.GetEnvironmentVariable("AGENT_BRIDGE_INJECTOR") is { Length: > 0 } set
        ? set : Path.Combine(AppContext.BaseDirectory, WorkerInjector.FileName);

    // Whether the tests run as administrator, as on GitHub's Windows runners; the echoes they
    // start are then elevated too.
    static bool Elevated => OperatingSystem.IsWindows() && TargetGuard.IntegrityLevel(Environment.ProcessId) >= 0x3000;

    public void Dispose()
    {
        foreach (var handle in started)
        {
            TerminateProcess(handle, 1);
            WaitForSingleObject(handle, 5000);
            CloseHandle(handle);
        }
        try { Directory.Delete(root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // A terminated echo still in console startup can take well over 5 s to exit on a loaded
    // runner (#8321, #8322). The wait only bounds a hang; a stopped echo returns at once.
    const uint StopWaitMs = 60_000;

    sealed record Echo(int Pid, nint Window, string Log);

    // Starts the echo program in a console of its own (CREATE_NEW_CONSOLE), hidden, and waits
    // for it to say it is reading. With exitOn, it exits once that line is typed and entered.
    Echo StartEcho(string? exitOn = null, IReadOnlyList<string>? show = null, Func<string, nint, string?>? readiness = null, string? lineDone = null)
    {
        readiness ??= (log, handle) => EchoReady(log, handle);
        var failures = new List<string>();
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var log = Path.Combine(root, $"echo-{Guid.NewGuid():N}.log");
            var exe = Path.Combine(AppContext.BaseDirectory, "agent-bridge-console-echo.exe");
            var info = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Flags = 1 /* STARTF_USESHOWWINDOW */, ShowWindow = 0 /* SW_HIDE */ };
            var command = new StringBuilder($"\"{exe}\" \"{log}\"{(exitOn is null ? "" : $" --exit-on \"{exitOn}\"")}");
            if (show is not null)
            {
                var screen = Path.Combine(root, $"screen-{Guid.NewGuid():N}.txt");
                File.WriteAllText(screen, string.Join("\n", show), new UTF8Encoding(false));
                command.Append($" --show \"{screen}\"");
            }
            if (lineDone is not null) { command.Append($" --line-done \"{lineDone}\""); }
            Assert.True(CreateProcessW(null, command, 0, 0, false, 0x10 /* CREATE_NEW_CONSOLE */, 0, null, ref info, out var process), $"CreateProcess {Marshal.GetLastWin32Error()}");
            CloseHandle(process.Thread);
            started.Add(process.Process);
            if (readiness(log, process.Process) is { } ready)
            {
                var parts = ready.Split(' ');
                return new Echo(process.ProcessId, nint.Parse(parts[2], CultureInfo.InvariantCulture), log);
            }
            Assert.True(GetExitCodeProcess(process.Process, out var code), "could not read echo exit code");
            var state = WaitForSingleObject(process.Process, 0) == 0 ? $"exit code {code} (0x{code:X8})" : $"still running (exit code {code})";
            failures.Add($"attempt {attempt}: {state}");
            output.WriteLine(failures[^1]);
            // No test keys have been sent yet. Stop only this owned echo before starting afresh.
            TerminateProcess(process.Process, 1);
            Assert.Equal(0u, WaitForSingleObject(process.Process, StopWaitMs));
        }
        throw new Xunit.Sdk.XunitException($"echo did not become ready after two starts; {string.Join("; ", failures)}");
    }

    string? EchoReady(string log, nint handle, int seconds = 60)
    {
        try { return WaitFor(log, lines => lines.FirstOrDefault(l => l.StartsWith("ready ", StringComparison.Ordinal)), seconds, process: handle); }
        catch (Xunit.Sdk.TrueException e) { output.WriteLine(e.Message); return null; }
    }

    [WindowsFact]
    public void An_echo_that_misses_startup_readiness_is_stopped_before_one_fresh_start()
    {
        var attempts = 0;
        nint first = 0;
        string? firstLog = null;
        var echo = StartEcho(readiness: (log, handle) =>
        {
            if (++attempts == 1) { first = handle; firstLog = log; return null; }
            Assert.Equal(0u, WaitForSingleObject(first, 0));
            Assert.NotEqual(firstLog, log);
            return WaitFor(log, lines => lines.FirstOrDefault(l => l.StartsWith("ready ", StringComparison.Ordinal)));
        });

        Assert.Equal(2, attempts);
        Assert.Empty(Keys(WaitFor(echo.Log, lines => lines)));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Two_echo_startup_misses_fail_with_each_process_state_and_no_third_start(bool exits)
    {
        var attempts = 0;
        var failure = Assert.Throws<Xunit.Sdk.XunitException>(() => StartEcho(readiness: (_, handle) =>
        {
            attempts++;
            if (exits)
            {
                Assert.True(TerminateProcess(handle, 42));
                Assert.Equal(0u, WaitForSingleObject(handle, StopWaitMs));
            }
            return EchoReady(Path.Combine(root, "missing-ready.log"), handle, seconds: 0);
        }));

        Assert.Equal(2, attempts);
        Assert.Contains("attempt 1", failure.Message);
        Assert.Contains("attempt 2", failure.Message);
        Assert.Contains(exits ? "exit code 42" : "still running", failure.Message);
        Assert.All(started, handle => Assert.Equal(0u, WaitForSingleObject(handle, 0)));
    }

    // 60 s, not 15: a loaded windows-11-arm runner took 11 s for a lone Escape key (#1379).
    static T WaitFor<T>(string log, Func<string[], T?> found, int seconds = 60, nint process = 0)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            string[] lines = [];
            try
            {
                using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                lines = new StreamReader(stream).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            }
            catch (FileNotFoundException) { }
            if (found(lines) is { } result) { return result; }
            Assert.True(process == 0 || WaitForSingleObject(process, 0) != 0, $"echo exited before readiness; the echo log held: {string.Join(" / ", lines)}");
            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(seconds), $"timed out; the echo log held: {string.Join(" / ", lines)}");
            Thread.Sleep(50);
        }
    }

    // The worker gives a screen read 10 s, and a loaded windows-11-arm runner took longer to start
    // and attach it, so the read came back with a problem and no rows (#1379). A read types
    // nothing, so it is safe to ask again until it answers.
    static async Task<ConsoleScreen> ReadScreen(WorkerInjector injector, int pid)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            var screen = await injector.ReadScreenAsync(pid);
            if (screen.Rows is not null || deadline.Elapsed > TimeSpan.FromSeconds(90)) { return screen; }
            await Task.Delay(200);
        }
    }

    // The worker gives a widen 10 s, and a loaded runner took longer (#1203, #1199): the answer
    // was "stopped responding", whatever the console's width. A widen only ever grows the
    // console, so asking again is safe; every other answer, a refusal included, is final.
    static async Task<ConsoleWidth> Widen(WorkerInjector injector, int pid, DateTimeOffset createdAt, int columns)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            var width = await injector.WidenAsync(pid, createdAt, columns);
            if (width.Problem?.Contains("stopped responding", StringComparison.Ordinal) != true || deadline.Elapsed > TimeSpan.FromSeconds(90)) { return width; }
            await Task.Delay(200);
        }
    }

    static List<string> Keys(string[] lines) => [.. lines.Where(l => l.StartsWith("key ", StringComparison.Ordinal))];

    static string Ended(Task<AgentBridge.Protocol.ReplyResult> reply) =>
        reply.IsCompletedSuccessfully ? $"{reply.Result.Outcome}: {reply.Result.Reason}" : reply.Status.ToString();

    // A reply reads the screen first and refuses, typing nothing, when the worker's 10 s read
    // came back empty on a loaded runner, so the test then waited out its echo log for keys that
    // were never sent (#1492). A read types nothing, so it is safe to ask again until it answers.
    sealed class PatientScreens(IConsoleInjector inner, Action? beforeInject = null) : IConsoleInjector
    {
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            beforeInject?.Invoke();
            return inner.InjectAsync(processId, plan, cancellationToken);
        }

        public Task<ConsoleWidth> WidenAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default) =>
            inner.WidenAsync(processId, createdAt, columns, cancellationToken);

        public async Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        {
            var deadline = Stopwatch.StartNew();
            while (true)
            {
                var screen = await inner.ReadScreenAsync(processId, cancellationToken);
                if (screen.Rows is not null || deadline.Elapsed > TimeSpan.FromSeconds(90)) { return screen; }
                await Task.Delay(200, cancellationToken);
            }
        }
    }

    static bool Exited(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.WaitForExit(10_000); }
        catch (ArgumentException) { return true; }
    }

    [WindowsFact]
    public async Task The_launch_starters_hidden_console_receives_worker_delivery_without_becoming_visible()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var log = Path.Combine(root, "hidden-launch.log");
        var session = new WindowsAgentStarter(hidden: true).Start(new(
            Path.Combine(AppContext.BaseDirectory, "agent-bridge-console-echo.exe"), [log], root));
        using var process = Process.GetProcessById(session.ProcessId);
        var handle = process.Handle;
        var owned = process.StartTime.ToUniversalTime() == session.StartedAt.UtcDateTime;
        try
        {
            Assert.True(owned, "the returned process identity must still match before using it");
            var ready = EchoReady(log, handle);
            Assert.NotNull(ready);
            var window = nint.Parse(ready.Split(' ')[2], CultureInfo.InvariantCulture);
            Assert.NotEqual(0, window);
            Assert.False(IsWindowVisible(window));
            var result = await new WorkerInjector(Worker).InjectAsync(session.ProcessId, new KeyPlan([new KeySend("hidden", true, 100, 0)]));
            Assert.Equal(InjectionStatus.Typed, result.Status);
            var keys = WaitFor(log, lines => Keys(lines) is { Count: >= 14 } found ? found : null, process: handle);
            Assert.Equal("hidden\r", new string(keys.Where(k => k.StartsWith("key 1", StringComparison.Ordinal))
                .Select(k => (char)int.Parse(k.Split(' ')[3], CultureInfo.InvariantCulture)).ToArray()));
            Assert.False(IsWindowVisible(window));
        }
        finally { if (owned) { TerminateProcess(handle, 1); WaitForSingleObject(handle, 5000); } }
    }

    [WindowsFact]
    public async Task The_echo_finishes_a_line_only_after_consuming_Enter_and_logging_its_key_up()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var name = $"Local\\abinj-line-{Guid.NewGuid():N}";
        using var lineDone = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        var echo = StartEcho(lineDone: name);
        var injector = new WorkerInjector(Worker);

        var text = await injector.InjectAsync(echo.Pid, new KeyPlan([new KeySend("x", false, 0, 0)]));
        Assert.Equal(InjectionStatus.Typed, text.Status);
        Assert.Equal(["key 1 0 120", "key 0 0 120"],
            WaitFor(echo.Log, lines => Keys(lines) is { Count: >= 2 } keys ? keys : null));
        Assert.False(lineDone.WaitOne(0));

        var enter = await injector.InjectAsync(echo.Pid, new KeyPlan([new KeySend("", true, 0, 0)]));
        Assert.Equal(InjectionStatus.Typed, enter.Status);
        Assert.True(lineDone.WaitOne(TimeSpan.FromSeconds(60)), "the echo never completed its Enter");
        Assert.Equal(["key 1 0 120", "key 0 0 120", "key 1 13 13", "key 0 13 13"],
            Keys(WaitFor(echo.Log, lines => lines)));
    }

    [WindowsFact]
    public async Task The_worker_writes_every_character_as_an_exact_Unicode_key_down_and_up_and_Enter_as_a_key_of_its_own()
    {
        var echo = StartEcho();
        var text = "héllo – 世界 ✓ 🚀 \"q\" \\" + KeyPlan.Down;

        var result = await new WorkerInjector(Worker).InjectAsync(echo.Pid, new KeyPlan([new KeySend(text, true, 100, 0)]));

        Assert.Equal(InjectionStatus.Typed, result.Status);
        var expected = text.SelectMany(c => new[] { $"key 1 0 {(int)c}", $"key 0 0 {(int)c}" }).Concat(["key 1 13 13", "key 0 13 13"]).ToList();
        var got = WaitFor(echo.Log, lines => Keys(lines) is { } k && k.Count >= expected.Count ? k : null);
        Assert.Equal(expected, got);
        // The emoji is its surrogate pair, each unit its own key down and up.
        Assert.Contains($"key 1 0 {0xD83D}", got);
        Assert.Contains($"key 1 0 {0xDE80}", got);
    }

    [WindowsFact]
    public async Task Several_sends_reach_the_console_in_order_each_in_its_own_attach()
    {
        var echo = StartEcho();
        var plan = new KeyPlan([new KeySend(KeyPlan.Up, false, 0, 50), new KeySend("", true, 50, 50), new KeySend("ok", true, 50, 0)]);

        var result = await new WorkerInjector(Worker).InjectAsync(echo.Pid, plan);

        Assert.Equal(InjectionStatus.Typed, result.Status);
        var got = WaitFor(echo.Log, lines => Keys(lines) is { Count: >= 14 } k ? k : null);
        Assert.Equal(new[] { 27, 91, 65, 13, 111, 107, 13 }, got.Where(k => k.StartsWith("key 1", StringComparison.Ordinal)).Select(k => int.Parse(k.Split(' ')[3], CultureInfo.InvariantCulture)));
    }

    [WindowsFact]
    public async Task The_attached_worker_types_a_send_only_on_the_hosts_go_after_its_final_check()
    {
        // #5993: the final check runs once the worker is attached, before each send; a refusal stops that send and the rest.
        var echo = StartEcho();
        var injector = new WorkerInjector(Worker);
        var refused = await injector.InjectAsync(echo.Pid, new KeyPlan([new KeySend("x", false, 0, 0)]) { Final = () => "no longer current" });
        Assert.Equal((InjectionStatus.NothingTyped, "stopped before typing: no longer current"), (refused.Status, refused.Detail));
        var asked = 0;
        var partway = await injector.InjectAsync(echo.Pid, new KeyPlan([new KeySend("a", false, 0, 0), new KeySend("b", false, 0, 0)])
        { Final = () => ++asked == 1 ? null : "recorded meanwhile" });
        Assert.Equal((InjectionStatus.Interrupted, "stopped part way: recorded meanwhile", 2), (partway.Status, partway.Detail, asked));
        Assert.Equal(InjectionStatus.Typed, (await injector.InjectAsync(echo.Pid, new KeyPlan([new KeySend("z", false, 0, 0)]))).Status);
        var got = WaitFor(echo.Log, lines => Keys(lines) is { Count: >= 4 } k ? k : null);
        Assert.Equal(new[] { 'a', 'z' }, got.Where(k => k.StartsWith("key 1", StringComparison.Ordinal)).Select(k => (char)int.Parse(k.Split(' ')[3], CultureInfo.InvariantCulture)));
    }

    [WindowsFact]
    public async Task A_Claude_multi_select_and_a_Codex_approval_reach_the_console_as_their_digits_arrows_letters_and_Enters()
    {
        var echo = StartEcho();
        var claude = Claude.Ask(("Which ones?", true, ["a", "b", "c"]));
        using var input = System.Text.Json.JsonDocument.Parse(claude.ToJsonString());
        var (form, _) = AgentBridge.Host.Delivery.Claude.ClaudeForm.Read(input.RootElement);
        var (plan, _) = AgentBridge.Host.Delivery.Claude.ClaudePlanner.Plan(form!, CopilotPlannerTests.Answer(new Dictionary<string, object> { ["Which ones?"] = new[] { "a", "c" } }));
        var (approve, _, _) = AgentBridge.Host.Delivery.Codex.CodexApproval.Plan(CopilotPlannerTests.Answer(new { decision = "approve" }).Fields);
        var injector = new WorkerInjector(Worker);

        Assert.Equal(InjectionStatus.Typed, (await injector.InjectAsync(echo.Pid, plan!.Keys)).Status);
        Assert.Equal(InjectionStatus.Typed, (await injector.InjectAsync(echo.Pid, approve!)).Status);

        // 1, 3, Down x4, Enter; then y, Enter.
        var down = new[] { 27, 91, 66 };
        int[] expected = [49, 51, .. down, .. down, .. down, .. down, 13, 121, 13];
        var got = WaitFor(echo.Log, lines => Keys(lines) is { } k && k.Count >= expected.Length * 2 ? k : null);
        Assert.Equal(expected, got.Where(k => k.StartsWith("key 1", StringComparison.Ordinal)).Select(k => int.Parse(k.Split(' ')[3], CultureInfo.InvariantCulture)));
    }

    // Copilot CLI 1.0.105 ready for a prompt, as captured live (LaunchFlowTests.CopilotReady):
    // its rail input box, empty, and the prompt's footer. A Copilot reply is typed only into
    // that box, read off the screen first (#825).
    static readonly string[] CopilotIdle =
    [
        "\u25CF Done.",
        "",
        "\u257B\u2584\u2584\u2584\u2584\u2584\u2584\u2584\u2584",
        "\u2503",
        "\u2579\u2580\u2580\u2580\u2580\u2580\u2580\u2580\u2580",
        " \u2190 open sidebar \u00B7 Interactive \u00B7 Allow All \u00B7 / commands \u00B7 ? help \u00B7 tab next tab",
    ];

    // A Copilot permission prompt drawn on a real console: the worker reads the screen, the
    // host finds the plain Yes on it, and the digit goes only while that row still reads so.
    static readonly string[] PermissionPrompt =
    [
        "git push origin main --force-with-lease",
        "Do you want to run this command?",
        "",
        "\u276F 1. Yes",
        "  2. Yes, and don't ask again for `git push` in this directory",
        "  3. No, and tell Copilot what to do differently (Esc to stop)",
    ];

    // A Copilot input box holding only Unicode spaces, read off a real console by the real
    // worker: only the window's ASCII padding is trimmed, so the spaces are still there for the
    // reader to refuse as a draft (#843 review, Copilot 4477100469).
    [WindowsTheory]
    [InlineData("\u00A0")]
    [InlineData("\u2007")]
    [InlineData("\u202F")]
    [InlineData("\u3000")]
    public async Task Unicode_spaces_at_the_end_of_a_real_screens_row_are_read_and_its_padding_is_not(string space)
    {
        string[] draft = ["\u25CF Done.", "", "\u257B\u2584\u2584\u2584\u2584", $"\u2503 {space}", "\u2579\u2580\u2580\u2580\u2580", " Interactive \u00B7 @ files"];
        var echo = StartEcho(show: draft);

        var screen = await ReadScreen(new WorkerInjector(Worker), echo.Pid);

        Assert.Null(screen.Problem);
        Assert.Equal(draft, screen.Rows!.Take(draft.Length));
        Assert.StartsWith("something is already typed in Copilot's input box", AgentBridge.Host.Delivery.Copilot.CopilotInputBoxReader.Read(screen.Rows!).Problem);
    }

    static DateTimeOffset CreatedAt(int pid)
    {
        using var process = Process.GetProcessById(pid);
        Assert.True(GetProcessTimes(process.Handle, out var created, out _, out _, out _));
        return DateTimeOffset.FromFileTime(created).ToUniversalTime();
    }

    [WindowsFact]
    public async Task A_sessions_console_is_widened_by_the_worker_never_narrowed_and_its_screen_is_still_read()
    {
        var echo = StartEcho(show: PermissionPrompt);
        var injector = new WorkerInjector(Worker);

        var wide = await Widen(injector, echo.Pid, CreatedAt(echo.Pid), 250);
        Assert.Null(wide.Problem);
        Assert.Equal(250, wide.Columns);

        Assert.Equal(250, (await Widen(injector, echo.Pid, CreatedAt(echo.Pid), 120)).Columns);
        var screen = await ReadScreen(injector, echo.Pid);
        Assert.Null(screen.Problem);
        Assert.Equal(PermissionPrompt, screen.Rows!.Take(PermissionPrompt.Length));
        Assert.Empty(Keys(WaitFor(echo.Log, lines => lines)));
    }

    [WindowsFact]
    public async Task A_widen_for_a_process_created_at_another_time_leaves_the_console_with_that_id_alone()
    {
        var echo = StartEcho();
        var injector = new WorkerInjector(Worker);

        // As if the launched process had gone and another had been given its id.
        var other = await Widen(injector, echo.Pid, CreatedAt(echo.Pid).AddSeconds(-5), 250);
        Assert.Null(other.Columns);
        Assert.False(other.NotYet);
        Assert.Contains("no longer the one started", other.Problem);

        // Its width as it was (a widen to 1 changes nothing and reads it back).
        Assert.True((await Widen(injector, echo.Pid, CreatedAt(echo.Pid), 1)).Columns < 250);
    }

    [WindowsFact]
    public async Task A_widen_of_a_process_with_no_console_says_why_and_changes_nothing()
    {
        var width = await new WorkerInjector(Worker).WidenAsync(int.MaxValue - 1, DateTimeOffset.UtcNow, 250);
        Assert.Null(width.Columns);
        Assert.NotNull(width.Problem);
    }

    [WindowsFact]
    public async Task A_permission_prompt_is_read_off_a_real_screen_and_approved_by_its_digit_only_while_the_row_still_reads_so()
    {
        var echo = StartEcho(show: PermissionPrompt);
        var injector = new WorkerInjector(Worker);

        var screen = await ReadScreen(injector, echo.Pid);
        Assert.Null(screen.Problem);
        Assert.Equal(PermissionPrompt, screen.Rows!.Take(PermissionPrompt.Length));
        var (choice, problem) = AgentBridge.Host.Delivery.Copilot.CopilotPermissionScreen.Locate(screen.Rows!, approve: true, ["git push origin main --force-with-lease"]);
        Assert.Null(problem);
        Assert.Equal(("1", 3), (choice!.Key, choice.Row));

        // The Yes row as it was, but the No row now selected at the machine: nothing is typed.
        var held = choice.Hold.ToList();
        held[^1] = held[^1] with { Text = "\u276F" + held[^1].Text[1..] };
        var moved = await injector.InjectAsync(echo.Pid, new KeyPlan([new KeySend("1", false, 0, 0, held)]));
        Assert.Equal(InjectionStatus.NothingTyped, moved.Status);
        Assert.Contains("changed", moved.Detail);

        var typed = await injector.InjectAsync(echo.Pid, new KeyPlan([new KeySend(choice.Key, false, 0, 0, choice.Hold)]));
        Assert.Equal(InjectionStatus.Typed, typed.Status);
        var got = WaitFor(echo.Log, lines => Keys(lines) is { Count: >= 2 } k ? k : null);
        Assert.Equal(["key 1 0 49", "key 0 0 49"], got);
    }

    [WindowsFact]
    public async Task A_permission_prompt_is_denied_by_a_lone_Escape_key()
    {
        var echo = StartEcho(show: PermissionPrompt);
        var injector = new WorkerInjector(Worker);
        var screen = await ReadScreen(injector, echo.Pid);
        Assert.Null(screen.Problem);
        var (choice, _) = AgentBridge.Host.Delivery.Copilot.CopilotPermissionScreen.Locate(screen.Rows!, approve: false, ["git push origin main --force-with-lease"]);

        var typed = await injector.InjectAsync(echo.Pid, new KeyPlan([new KeySend(choice!.Key, false, 0, 0, choice.Hold)]));

        Assert.Equal(InjectionStatus.Typed, typed.Status);
        Assert.Equal(["key 1 0 27", "key 0 0 27"], WaitFor(echo.Log, lines => Keys(lines) is { Count: >= 2 } k ? k : null));
    }

    [WindowsFact]
    public async Task The_host_survives_the_session_console_closing_mid_answer_reports_it_unconfirmed_and_answers_the_next()
    {
        var echo = StartEcho();
        Assert.NotEqual(0, echo.Window);
        var injector = new WorkerInjector(Worker);
        // Long enough between the words and the Enter for the window to close while attached.
        var typing = injector.InjectAsync(echo.Pid, new KeyPlan([new KeySend("first", true, 10_000, 0)]));
        WaitFor(echo.Log, lines => Keys(lines).Count >= 10 ? "typed" : null);

        Assert.True(PostMessageW(echo.Window, 0x0010 /* WM_CLOSE */, 0, 0));
        var interrupted = await typing.WaitAsync(TimeSpan.FromSeconds(20));
        output.WriteLine($"after close: {interrupted.Status} {interrupted.Detail}");

        Assert.Equal(InjectionStatus.Interrupted, interrupted.Status);
        Assert.True(Exited(echo.Pid));

        var next = StartEcho();
        var again = await injector.InjectAsync(next.Pid, new KeyPlan([new KeySend("again", true, 50, 0)]));
        Assert.Equal(InjectionStatus.Typed, again.Status);
        WaitFor(next.Log, lines => Keys(lines).Count >= 12 ? "typed" : null);
    }

    [WindowsFact]
    public async Task A_process_that_cannot_be_attached_to_is_reported_as_nothing_typed()
    {
        using var gone = AgentBridge.Host.Core.Processes.ProcessLaunch.Start(new ProcessStartInfo("cmd.exe", "/c exit") { UseShellExecute = false, CreateNoWindow = true })!;
        gone.WaitForExit();

        var result = await new WorkerInjector(Worker).InjectAsync(gone.Id, new KeyPlan([new KeySend("x", true, 10, 0)]));

        Assert.Equal(InjectionStatus.NothingTyped, result.Status);
        output.WriteLine(result.Detail);
    }

    // #995, #802: a worker that cannot be started says only that it did not start, in fixed words
    // its callers turn into their own, and why goes to the host's log: the detail reaches a receipt.
    [WindowsFact]
    public async Task A_worker_that_cannot_start_types_nothing_and_its_exception_goes_to_the_log_only()
    {
        var notAProgram = Path.Combine(root, "not-a-program.exe");
        File.WriteAllText(notAProgram, "plain text, not a program");
        var logged = new List<string>();
        var injector = new WorkerInjector(notAProgram, logged.Add);

        var typed = await injector.InjectAsync(1, new KeyPlan([new KeySend("x", true, 10, 0)]));
        var screen = await injector.ReadScreenAsync(1);

        Assert.Equal((InjectionStatus.NothingTyped, WorkerInjector.NotStarted), (typed.Status, typed.Detail));
        Assert.Null(screen.Rows);
        Assert.Equal(WorkerInjector.NotStarted, screen.Problem);
        Assert.Equal(2, logged.Count(l => l.StartsWith("the injector could not start for pid 1: Win32Exception: ", StringComparison.Ordinal)));
    }

    [WindowsFact]
    public async Task A_missing_worker_types_nothing()
    {
        var result = await new WorkerInjector(Path.Combine(root, "absent.exe")).InjectAsync(1, new KeyPlan([new KeySend("x", true, 10, 0)]));

        Assert.Equal((InjectionStatus.NothingTyped, true), (result.Status, result.Detail.Contains(WorkerInjector.FileName)));
    }

    // A reply through the real ReplyService and the real worker into a real console. The
    // echo program plays Copilot: once Enter arrives, what was typed before it is written to
    // the transcript as the person's prompt, which is how the reply is confirmed.
    [WindowsTheory]
    [InlineData("Looks good.\r\nNow open the PR – 世界 🚀 \"q\" \\", "Looks good.  Now open the PR – 世界 🚀 \"q\" \\")]
    [InlineData(null, null)]
    public async Task A_reply_is_typed_into_the_console_as_one_line_then_Enter_and_is_delivered_once_recorded(string? text, string? typed)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        // The longest reply allowed: 16 KiB of UTF-8, every byte a key down and up.
        text ??= string.Concat(Enumerable.Repeat("abcdefgh", AgentBridge.Protocol.Limits.ReplyText / 8));
        typed ??= text;
        var lineDoneName = $"Local\\abinj-line-{Guid.NewGuid():N}";
        using var lineDone = new EventWaitHandle(false, EventResetMode.ManualReset, lineDoneName);
        var echo = StartEcho(show: CopilotIdle, lineDone: lineDoneName);
        using var f = new Fixture();
        const string Id = "33333333-3333-4333-8333-333333333333";
        // The lock is newer than the process, as a live CLI's is; an older one is a dead CLI's.
        var events = f.CopilotSession(Id, echo.Pid, lockWrite: DateTimeOffset.UtcNow);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        f.Processes.Run(AgentBridge.Protocol.AgentKind.Copilot, echo.Pid);
        await using var source = new AgentBridge.Host.Core.SessionSource(f.Options(), f.Processes, TimeProvider.System);
        await source.RefreshAsync();
        // Patient screens (#1552, as #1492): an empty screen read on a loaded runner refused the reply
        // with nothing typed.
        var replies = new ReplyService(source, f.Processes, new NoBridge(), new NoGuard(), new PatientScreens(new WorkerInjector(Worker)),
            new ReplyOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, ConfirmTimeout = TimeSpan.FromSeconds(60), PollInterval = TimeSpan.FromMilliseconds(50) });
        const string Enter = "key 1 13 13";
        string[] line = [.. typed.SelectMany(c => new[] { $"key 1 0 {(int)c}", $"key 0 0 {(int)c}" }), Enter, "key 0 13 13"];

        var reply = replies.ReplyAsync(new AgentBridge.Protocol.ReplyRequest { Id = Id, Request = Guid.NewGuid().ToString(), Text = text });
        // The echo signals only after flushing Enter's key-up. The reply's own completion
        // bounds a failed injection; no separate clock races a successful line (#5959).
        var cli = Task.Run(() =>
        {
            var completed = WaitHandle.WaitAny([lineDone, ((IAsyncResult)reply).AsyncWaitHandle]);
            Assert.True(completed == 0, $"the reply ended ({Ended(reply)}) before the echo finished its line");
            var keys = Keys(WaitFor(echo.Log, lines => lines));
            Assert.Equal(line, keys);
            var words = new string([.. keys.SkipLast(2).Where(k => k.StartsWith("key 1 ", StringComparison.Ordinal)).Select(k => (char)int.Parse(k.Split(' ')[3], CultureInfo.InvariantCulture))]);
            Fixture.Append(events, Copilot.Event("user.message", new { content = words, delivery = "idle" }, 5));
            return words;
        });

        var result = await reply;

        Assert.Equal(typed, await cli);
        Assert.Equal((AgentBridge.Protocol.AnswerOutcome.Delivered, (string?)null), (result.Outcome, result.Reason));
    }

    // A reply to Claude Code through the real ReplyService and the real worker into a real
    // console, its empty box drawn as Claude Code draws it: the pointer, then a no-break space
    // (`children:[pointer,"\xA0"]`). The host holds the box's rows as the worker reads them, so the
    // no-break space is in both; held as "❯" with it trimmed away, every Claude reply was refused
    // as a box that had changed (#843 review). A bash-mode box ("!" then a no-break space) is no
    // input box for a reply, which would run there as a command: nothing is typed into it.
    [WindowsTheory]
    [InlineData("\u276F", true)]
    [InlineData(">", true)]
    [InlineData("!", false)]
    public async Task A_Claude_reply_into_its_empty_box_drawn_with_a_no_break_space_is_typed_and_delivered(string pointer, bool typed)
    {
        var rule = new string('\u2500', 40);
        string[] screen = ["> plan it", "", "\u25CF Planned.", "", rule, pointer + "\u00A0", rule, "  \u23F5\u23F5 auto mode on"];
        var echo = StartEcho(show: screen);
        using var f = new Fixture();
        const string Id = "c1a0de00-0000-4000-8000-0000000000a1";
        var transcript = f.ClaudeTranscript(Id);
        f.ClaudeRegistration(Id, echo.Pid, transcript);
        Fixture.Append(transcript, Claude.User("plan it", 1));
        f.Processes.Run(AgentBridge.Protocol.AgentKind.Claude, echo.Pid);
        await using var source = new AgentBridge.Host.Core.SessionSource(f.Options(), f.Processes, TimeProvider.System);
        await source.RefreshAsync();
                var replies = new ReplyService(source, f.Processes, new NoBridge(), new NoGuard(), new PatientScreens(new WorkerInjector(Worker)),
            new ReplyOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, ConfirmTimeout = TimeSpan.FromSeconds(60), PollInterval = TimeSpan.FromMilliseconds(50) });
        const string Text = "Ship it";
        var cli = typed ? Task.Run(() =>
        {
            var downs = WaitFor(echo.Log, lines => Keys(lines).Where(k => k.StartsWith("key 1 ", StringComparison.Ordinal)).ToList() is { } d && d.Count >= Text.Length + 1 ? d : null, seconds: 60);
            var words = new string([.. downs.SkipLast(1).Select(k => (char)int.Parse(k.Split(' ')[3], CultureInfo.InvariantCulture))]);
            var prompt = System.Text.Json.Nodes.JsonNode.Parse(Claude.User(words, 5))!.AsObject();
            prompt["promptSource"] = "typed";
            Fixture.Append(transcript, prompt.ToJsonString());
            return words;
        }) : null;

        var result = await replies.ReplyAsync(new AgentBridge.Protocol.ReplyRequest { Id = Id, Request = Guid.NewGuid().ToString(), Text = Text });

        if (cli is not null)
        {
            Assert.Equal(Text, await cli);
            Assert.Equal((AgentBridge.Protocol.AnswerOutcome.Delivered, (string?)null), (result.Outcome, result.Reason));
            return;
        }
        Assert.Equal(AgentBridge.Protocol.AnswerOutcome.Refused, result.Outcome);
        Assert.Empty(Keys(WaitFor(echo.Log, lines => lines)));
    }

    // The real worker reading a footer's mode on a real console, the row's other parts free to
    // change: in vim's normal mode nothing is typed; in insert mode the key goes (#843 review).
    [WindowsTheory]
    [InlineData("NORMAL", false)]
    [InlineData("INSERT", true)]
    public async Task The_worker_types_nothing_while_a_row_shows_a_forbidden_part_and_types_while_it_does_not(string mode, bool types)
    {
        string[] screen = [.. CopilotIdle.Take(5), $" -- {mode} -- \u00B7" + CopilotIdle[5]];
        var echo = StartEcho(show: screen);
        var injector = new WorkerInjector(Worker);

        var result = await injector.InjectAsync(echo.Pid, new KeyPlan([new KeySend("x", false, 0, 0, null, [new ScreenRowCheck(5, ScreenCheck.WithoutParts, ["-- NORMAL --", "Shell"]), new ScreenRowCheck(5, ScreenCheck.WithAny, ["open sidebar"]), new ScreenRowCheck(5, ScreenCheck.WithNone, ["esc interrupt"]), new ScreenRowCheck(3, ScreenCheck.NotStartingWith, ["\u2503 !"])])]));

        if (types)
        {
            Assert.Equal(InjectionStatus.Typed, result.Status);
            Assert.NotEmpty(Keys(WaitFor(echo.Log, lines => Keys(lines).Count > 0 ? lines : null)));
        }
        else
        {
            Assert.Equal((InjectionStatus.NothingTyped, WorkerInjector.ScreenChanged), (result.Status, result.Detail));
            Assert.Empty(Keys(WaitFor(echo.Log, lines => lines)));
        }
    }

    // The real worker on a real console: the screen read says where the cursor is, in the rows' own coordinates, and a send
    // held to that cell is typed there and nowhere else. An input box's caret is the cursor, and its cell is the only thing that
    // tells an empty box showing a hint from the same words typed (#7947, and Claude's hint read as a draft; seen live Dec 16).
    [WindowsTheory]
    [InlineData(0, 0, true)]
    [InlineData(1, 0, false)]
    [InlineData(0, -1, false)]
    public async Task The_screen_read_says_where_the_cursor_is_and_a_send_held_to_that_cell_is_typed_only_there(int columnOff, int rowOff, bool types)
    {
        string[] shown = ["● Done.", "", "> Try \"refactor <filepath>\""];
        var echo = StartEcho(show: shown);
        var injector = new WorkerInjector(Worker);

        var screen = await ReadScreen(injector, echo.Pid);

        Assert.Null(screen.Problem);
        Assert.Equal(shown, screen.Rows!.Take(shown.Length));
        // The echo leaves the cursor after the last character it showed: column 27 of that row, where a caret stands after those
        // words typed, and not column 2, where it stands in an empty box that only shows them as a hint.
        Assert.Equal(new ScreenCell(shown[^1].Length, shown.Length - 1), screen.Cursor);
        // #8063: and the console's output code page, read while attached, for whether an answer's words may be drawn wider.
        Assert.True(screen.CodePage is { Page: > 0, MaxCharSize: > 0 }, $"{screen.CodePage}");

        var at = new ScreenCell(screen.Cursor!.Value.Column + columnOff, screen.Cursor.Value.Row + rowOff);
        var result = await injector.InjectAsync(echo.Pid, new KeyPlan([new KeySend("x", false, 0, 0, null, [ScreenRowCheck.Cursor(at)])]));

        if (types)
        {
            Assert.Equal(InjectionStatus.Typed, result.Status);
            Assert.NotEmpty(Keys(WaitFor(echo.Log, lines => Keys(lines).Count > 0 ? lines : null)));
        }
        else
        {
            Assert.Equal((InjectionStatus.NothingTyped, WorkerInjector.ScreenChanged), (result.Status, result.Detail));
            Assert.Empty(Keys(WaitFor(echo.Log, lines => lines)));
        }
    }

    // A person's draft in Copilot's input box on a real console, read by the real worker: the
    // reply is refused with the draft shown, and not one key reaches the console (#825).
    [WindowsFact]
    public async Task A_reply_to_a_real_console_whose_Copilot_input_box_holds_a_draft_types_nothing()
    {
        // With words in it the box's footer drops the commands for "@ files" (1.0.128, seen live).
        string[] draft = [.. CopilotIdle.Take(3), "\u2503 half a thought", CopilotIdle[4], " Interactive \u00B7 Allow All \u00B7 @ files \u00B7 # issues"];
        var echo = StartEcho(show: draft);
        using var f = new Fixture();
        const string Id = "55555555-5555-4555-8555-555555555555";
        var events = f.CopilotSession(Id, echo.Pid, lockWrite: DateTimeOffset.UtcNow);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        f.Processes.Run(AgentBridge.Protocol.AgentKind.Copilot, echo.Pid);
        await using var source = new AgentBridge.Host.Core.SessionSource(f.Options(), f.Processes, TimeProvider.System);
        await source.RefreshAsync();
        var replies = new ReplyService(source, f.Processes, new NoBridge(), new NoGuard(), new WorkerInjector(Worker),
            new ReplyOptions { CopilotHome = f.CopilotHome, PlatformSupported = true });

        var result = await replies.ReplyAsync(new AgentBridge.Protocol.ReplyRequest { Id = Id, Request = Guid.NewGuid().ToString(), Text = "go on", IntentSource = () => AgentBridge.Protocol.ReplyIntent.Steer });

        Assert.Equal((AgentBridge.Protocol.AnswerOutcome.Refused, "something is already typed in Copilot's input box at the machine (14 characters: \"half a thought\"); send or clear it there first"), (result.Outcome, result.Reason));
        Assert.Empty(Keys(WaitFor(echo.Log, lines => lines)));
    }

    [WindowsFact]
    public async Task A_reply_into_a_box_read_as_its_hint_is_typed_but_sends_no_Enter_while_the_box_never_reads_back_its_words()
    {
        // Under the idle footer the words are the CLI's hint, so the reply is typed (a draft types nothing, above); were they someone's,
        // typing would not replace them, the box never reads back just the reply, and no Enter goes.
        string[] hint = [.. CopilotIdle.Take(3), "\u2503 half a thought", .. CopilotIdle.Skip(4)];
        var echo = StartEcho(show: hint);
        using var f = new Fixture();
        const string Id = "55555555-5555-4555-8555-555555555556";
        var events = f.CopilotSession(Id, echo.Pid, lockWrite: DateTimeOffset.UtcNow);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        f.Processes.Run(AgentBridge.Protocol.AgentKind.Copilot, echo.Pid);
        await using var source = new AgentBridge.Host.Core.SessionSource(f.Options(), f.Processes, TimeProvider.System);
        await source.RefreshAsync();
        var replies = new ReplyService(source, f.Processes, new NoBridge(), new NoGuard(), new WorkerInjector(Worker),
            new ReplyOptions { CopilotHome = f.CopilotHome, PlatformSupported = true });

        var result = await replies.ReplyAsync(new AgentBridge.Protocol.ReplyRequest { Id = Id, Request = Guid.NewGuid().ToString(), Text = "go on", IntentSource = () => AgentBridge.Protocol.ReplyIntent.Steer });

        Assert.Equal(AgentBridge.Protocol.AnswerOutcome.Unconfirmed, result.Outcome);
        var keys = Keys(WaitFor(echo.Log, lines => Keys(lines).Any(k => k.Split(' ')[^1] == "103") ? lines : null));
        Assert.DoesNotContain(keys, k => k.Split(' ')[^1] == "13");
    }

    static ReplyService AttachmentReplies(Fixture f, AgentBridge.Host.Core.SessionSource source, IConsoleInjector injector,
        AgentBridge.Host.Delivery.Staging.AttachmentStore store, Action? beforeInject = null) =>
        new(source, f.Processes, new NoBridge(), new NoGuard(), new PatientScreens(injector, beforeInject),
            new ReplyOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, ConfirmTimeout = TimeSpan.FromSeconds(60), PollInterval = TimeSpan.FromMilliseconds(50) },
            attachments: store);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_attachment_reply_fixture_recovers_a_read_only_screen_miss_without_retyping(int missingRead)
    {
        using var f = new Fixture();
        const string Id = "44444444-4444-4444-8444-444444444444";
        var events = f.CopilotSession(Id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        f.Processes.Run(AgentBridge.Protocol.AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        using var store = new AgentBridge.Host.Delivery.Staging.AttachmentStore(new() { StagingRoot = Path.Combine(f.Root, "attachments") }, sweep: false);
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        var file = Guid.NewGuid().ToString();
        store.Start("phone", new() { Attachment = file, Name = "shot.png", Size = png.Length, Sha256 = AgentBridge.Protocol.Attachments.Base64Url(System.Security.Cryptography.SHA256.HashData(png)) });
        store.Chunk("phone", new() { Attachment = file, Offset = 0, Data = Convert.ToBase64String(png) });
        string? staged = null;
        var injector = new AttachmentConsole(missingRead, plan =>
        {
            var words = string.Concat(plan.Sends.Select(send => send.Text));
            staged = words.Split(' ')[0][1..];
            Assert.Equal($"@{staged} what is this?", words);
            Assert.Single(plan.Sends, send => send.Enter);
            Fixture.Append(events, Copilot.Event("user.message", new { content = words, attachments = new[] { new { type = "file", path = staged, displayName = "@" + staged } }, delivery = "idle" }, 5));
        });
        var observers = 0;
        var replies = AttachmentReplies(f, source, injector, store, () =>
        {
            Assert.Equal(3, injector.Reads);
            observers++;
        });
        var request = new AgentBridge.Protocol.ReplyRequest { Id = Id, Request = Guid.NewGuid().ToString(), Text = "what is this?", Attachments = [new() { Id = file }] };

        var result = await replies.ReplyAsync(request, "phone");
        var repeated = await replies.ReplyAsync(request, "phone");

        Assert.Equal((AgentBridge.Protocol.AnswerOutcome.Delivered, (string?)null), (result.Outcome, result.Reason));
        Assert.Equal(result, repeated);
        Assert.Equal(3, injector.Reads);
        Assert.Equal(1, injector.Writes);
        Assert.Equal(1, observers);
        Assert.NotNull(staged);
        Assert.Equal(png, File.ReadAllBytes(staged));
    }

    sealed class AttachmentConsole(int missingRead, Action<KeyPlan> typed) : IConsoleInjector
    {
        public int Reads { get; private set; }
        public int Writes { get; private set; }

        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) =>
            Task.FromResult(++Reads == missingRead
                ? new ConsoleScreen(null, "the injector stopped responding while reading the screen")
                : new ConsoleScreen(CopilotIdle, null));

        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            Writes++;
            typed(plan);
            return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "ok"));
        }
    }

    // A reply with a file: staged privately, its path typed as an @ mention ahead of the words
    // by the real worker, and delivered once the "CLI" records the prompt with it attached.
    [WindowsFact]
    public async Task A_reply_with_an_attachment_types_its_staged_path_as_an_at_mention_and_is_delivered_once_attached()
    {
        var echo = StartEcho(show: CopilotIdle);
        using var f = new Fixture();
        const string Id = "44444444-4444-4444-8444-444444444444";
        var events = f.CopilotSession(Id, echo.Pid);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        f.Processes.Run(AgentBridge.Protocol.AgentKind.Copilot, echo.Pid);
        await using var source = new AgentBridge.Host.Core.SessionSource(f.Options(), f.Processes, TimeProvider.System);
        await source.RefreshAsync();
        using var store = new AgentBridge.Host.Delivery.Staging.AttachmentStore(new() { StagingRoot = Path.Combine(f.Root, "attachments") }, sweep: false);
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        var file = Guid.NewGuid().ToString();
        store.Start("phone", new() { Attachment = file, Name = "shot.png", Size = png.Length, Sha256 = AgentBridge.Protocol.Attachments.Base64Url(System.Security.Cryptography.SHA256.HashData(png)) });
        store.Chunk("phone", new() { Attachment = file, Offset = 0, Data = Convert.ToBase64String(png) });
        // Screen reads may be retried for 90 s; the echo's key deadline starts only at injection.
        Task<(string Words, string Path)>? cli = null;
        var replies = AttachmentReplies(f, source, new WorkerInjector(Worker), store, () => cli = Task.Run(() =>
        {
            var downs = WaitFor(echo.Log, lines => Keys(lines).Where(k => k.StartsWith("key 1 ", StringComparison.Ordinal)).ToList() is { Count: > 0 } d && d[^1] == "key 1 13 13" ? d : null, seconds: 60);
            var words = new string([.. downs.SkipLast(1).Select(k => (char)int.Parse(k.Split(' ')[3], CultureInfo.InvariantCulture))]);
            var path = words.Split(' ')[0][1..];
            Fixture.Append(events, Copilot.Event("user.message", new { content = words, attachments = new[] { new { type = "file", path, displayName = "@" + path } }, delivery = "idle" }, 5));
            return (words, path);
        }));

        var result = await replies.ReplyAsync(new AgentBridge.Protocol.ReplyRequest { Id = Id, Request = Guid.NewGuid().ToString(), Text = "what is this?", Attachments = [new() { Id = file }] }, "phone");

        if (cli is null) { throw new Xunit.Sdk.XunitException($"the reply did not reach injection: {result.Outcome}: {result.Reason}"); }
        var (typedWords, staged) = await cli;
        Assert.Equal($"@{staged} what is this?", typedWords);
        Assert.Equal(png, File.ReadAllBytes(staged));
        Assert.Equal((AgentBridge.Protocol.AnswerOutcome.Delivered, (string?)null), (result.Outcome, result.Reason));
    }

    sealed class NoBridge : IAgentHaBridgeProbe
    {
        public string? Active() => null;
    }

    // Ending a session through the real StopService, the real worker and the real process
    // control, against an echo program of the tests' own playing the agent. Only processes
    // started here are ever opened, typed into or terminated.
    [WindowsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ending_an_idle_session_types_exit_and_terminates_it_through_its_handle_only_if_it_does_not_exit(bool exits)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var echo = StartEcho(exits ? "/exit" : null, CopilotIdle);
        using var f = new Fixture();
        const string Id = "44444444-4444-4444-8444-444444444444";
        // The lock is newer than the process, as a live CLI's is; an older one is a dead CLI's.
        var events = f.CopilotSession(Id, echo.Pid, lockWrite: DateTimeOffset.UtcNow);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        using (var p = Process.GetProcessById(echo.Pid))
        {
            f.Processes.Run(AgentBridge.Protocol.AgentKind.Copilot, echo.Pid, startedAt: new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero));
        }
        await using var source = new AgentBridge.Host.Core.SessionSource(f.Options(), f.Processes, TimeProvider.System);
        await source.RefreshAsync();
        var stops = new StopService(source, f.Processes, new NoBridge(), new WorkerInjector(Worker), new WindowsProcessControl(),
            new StopOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = TimeSpan.FromSeconds(exits ? 15 : 1) });

        var result = await stops.StopAsync(new AgentBridge.Protocol.StopRequest { Id = Id, Request = Guid.NewGuid().ToString() });

        output.WriteLine($"{result.Outcome} {result.Reason} forced={result.Forced}");
        // A test run elevated (GitHub's Windows runners are) starts an elevated echo, which
        // the host must refuse before typing or terminating anything: the real check, for real.
        if (Elevated)
        {
            Assert.Equal(AgentBridge.Protocol.StopOutcome.Refused, result.Outcome);
            Assert.Contains("runs as administrator", result.Reason);
            Thread.Sleep(500);
            Assert.Empty(Keys(WaitFor(echo.Log, lines => lines)));
            using var p = Process.GetProcessById(echo.Pid);
            Assert.False(p.HasExited);
            return;
        }
        Assert.Equal((AgentBridge.Protocol.StopOutcome.Ended, exits ? (bool?)null : true), (result.Outcome, result.Forced));
        var typed = WaitFor(echo.Log, lines => Keys(lines).Where(k => k.StartsWith("key 1 ", StringComparison.Ordinal)).ToList() is { Count: >= 6 } d ? d : null);
        Assert.Equal("/exit\r", new string([.. typed.Take(6).Select(k => (char)int.Parse(k.Split(' ')[3], CultureInfo.InvariantCulture))]));
        Assert.Equal(exits, WaitFor(echo.Log, lines => lines.Length > 0 ? lines : null).Contains("exiting"));
        Assert.True(Exited(echo.Pid));
    }

    [WindowsFact]
    public void The_process_control_holds_only_the_process_that_started_when_the_session_said_and_never_the_host_itself()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var echo = StartEcho();
        DateTimeOffset started;
        using (var p = Process.GetProcessById(echo.Pid)) { started = new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero); }
        var control = new WindowsProcessControl();

        var opened = control.Open(echo.Pid, started);
        using (var held = opened.Process)
        {
            if (Elevated) { Assert.Contains("runs as administrator", opened.Refusal); }
            else
            {
                Assert.NotNull(held);
                Assert.Equal(echo.Pid, held.Id);
            }
        }
        // Another start time is another process that has taken the id: as good as gone.
        Assert.Equal((null, true, null), Shape(control.Open(echo.Pid, started.AddSeconds(-5))));
        Assert.Contains("this host", control.Open(Environment.ProcessId, DateTimeOffset.UtcNow).Refusal);
        // Nothing here was ended.
        using (var p = Process.GetProcessById(echo.Pid)) { Assert.False(p.HasExited); }

        static (IHeldProcess?, bool, string?) Shape(HeldOpen o) => (o.Process, o.Gone, o.Refusal);
    }

    [WindowsFact]
    public void A_session_the_host_terminates_exits_with_zero_so_its_terminal_tab_closes_instead_of_lingering()
    {
        if (!OperatingSystem.IsWindows() || Elevated) { return; }
        var echo = StartEcho();
        using var process = Process.GetProcessById(echo.Pid);
        var startedAt = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);

        using (var held = new WindowsProcessControl().Open(echo.Pid, startedAt).Process)
        {
            Assert.NotNull(held);
            Assert.Null(held.Terminate());
            Assert.True(held.WaitForExitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
        }

        Assert.True(GetExitCodeProcess(started[^1], out var code));
        Assert.Equal(0u, code);
    }

    sealed class NoGuard : ITargetGuard
    {
        public string? Refuse(int processId) => null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Size;
        public nint Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessW(string? application, StringBuilder commandLine, nint processAttributes, nint threadAttributes,
        bool inherit, uint flags, nint environment, string? directory, ref StartupInfo startup, out ProcessInformation info);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll")]
    static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(nint window);

    [DllImport("kernel32.dll")]
    static extern bool GetExitCodeProcess(nint process, out uint exitCode);

    [DllImport("kernel32.dll")]
    static extern bool TerminateProcess(nint process, uint exitCode);

    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("user32.dll")]
    static extern bool PostMessageW(nint window, uint message, nint w, nint l);
}

// G5 and the elevation guard against this machine's real state, read-only.
public class WindowsGuardTests
{
    [WindowsFact]
    public void The_probe_lists_this_sessions_mutexes_and_finds_one_named_like_agent_ha_bridges_daemon()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        // An id no installation has, so only listing the namespace can find it.
        var name = "AgentBridgeDaemon_" + Guid.NewGuid().ToString("N");
        var probe = new AgentHaBridgeProbe();
        Assert.DoesNotContain(name, probe.Active() ?? "");

        using (new Mutex(false, @"Local\" + name))
        {
            var found = new HashSet<string>();
            Assert.True(AgentHaBridgeProbe.NamedMutexes(found));
            Assert.Contains(name, found);
            Assert.Contains(name, probe.Active());
        }

        Assert.DoesNotContain(name, probe.Active() ?? "");
    }

    [WindowsFact]
    public void The_elevation_guard_reads_a_processes_integrity_level_and_refuses_only_an_elevated_one()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var level = TargetGuard.IntegrityLevel(Environment.ProcessId);

        Assert.True(level >= 0x2000, $"level 0x{level:X}");
        Assert.Equal(level >= 0x3000, new TargetGuard().Refuse(Environment.ProcessId) is not null);
        Assert.NotNull(new TargetGuard().Refuse(0));
    }
}
