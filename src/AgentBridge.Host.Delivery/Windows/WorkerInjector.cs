using System.Diagnostics;
using System.Globalization;
using System.Text;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Delivery.Copilot;

namespace AgentBridge.Host.Delivery.Windows;

// Types a plan through agent-bridge-injector, a NativeAOT WinExe started for each answer.
// The host never attaches to a console itself: Windows ends every process attached to a
// console when that console's window closes (spike S1), and a person closing a session
// window while an answer is typed into it must cost that answer, not the host.
//
// The worker says "writing <n>" (flushed) before each write to the console, so the host
// knows whether anything may have landed whatever happens to the worker after that.
public sealed class WorkerInjector : IConsoleInjector
{
    public const string FileName = "agent-bridge-injector.exe";

    // One worker at a time: a process holds one console, and two answers in flight to two
    // sessions gain nothing from racing each other's keys.
    static readonly SemaphoreSlim One = new(1, 1);

    readonly string path;
    readonly Action<string> log;

    // log: the host's log, which alone is told why the worker could not start (#995): the
    // result's detail reaches a person's receipt, and an exception's text must not (#802).
    public WorkerInjector(string? path = null, Action<string>? log = null)
    {
        this.path = path ?? Path.Combine(AppContext.BaseDirectory, FileName);
        this.log = log ?? (_ => { });
    }

    public async Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path)) { return Nothing($"the injector is missing beside the host ({FileName})"); }
        try { await One.WaitAsync(cancellationToken); }
        // No worker was started, so none can be typing.
        catch (Exception e) { throw new InjectorWorkerException(e, Task.CompletedTask); }
        try
        {
            if (plan.Proceed?.Invoke() is { } stop) { return Nothing($"stopped before typing: {stop}"); }
            return await RunAsync(processId, plan, cancellationToken);
        }
        catch (Exception e) when (e is not InjectorWorkerException) { throw new InjectorWorkerException(e, Task.CompletedTask); }
        finally { One.Release(); }
    }

    // agent-bridge-injector <pid> --screen: one attach that only reads, a "row <base64>" line
    // for each row of the visible window, then "ok".
    public async Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path)) { return new ConsoleScreen(null, $"the injector is missing beside the host ({FileName})"); }
        await One.WaitAsync(cancellationToken);
        try { return await ScreenAsync(processId); }
        finally { One.Release(); }
    }

    // agent-bridge-injector <pid> --widen <columns> <created>: one attach that types nothing and
    // makes the console's screen buffer at least that wide, only while <pid> is the process
    // created then; "width <n>" as read back, then "ok".
    public Task<ConsoleWidth> WidenAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default) =>
        SizeAsync(processId, createdAt, columns, "--widen", cancellationToken);

    public Task<ConsoleWidth> SizeForLaunchAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default) =>
        SizeAsync(processId, createdAt, columns, "--launch-size", cancellationToken);

    async Task<ConsoleWidth> SizeAsync(int processId, DateTimeOffset createdAt, int columns, string mode, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) { return new ConsoleWidth(null, $"the injector is missing beside the host ({FileName})", false); }
        await One.WaitAsync(cancellationToken);
        try
        {
            var start = new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            start.ArgumentList.Add(processId.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(mode);
            start.ArgumentList.Add(columns.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(createdAt.ToFileTime().ToString(CultureInfo.InvariantCulture));
            Process? process;
            try { process = ProcessLaunch.Start(start); }
            catch (Exception e) { return new ConsoleWidth(null, CouldNotStart(processId, e), false); }
            if (process is null) { return new ConsoleWidth(null, NotStarted, false); }
            using (process)
            {
                process.StandardInput.Close();
                var errors = process.StandardError.ReadToEndAsync();
                int? width = null;
                string? final = null;
                using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    while (await process.StandardOutput.ReadLineAsync(patience.Token) is { } line)
                    {
                        if (line.StartsWith("width ", StringComparison.Ordinal) && int.TryParse(line[6..], NumberStyles.None, CultureInfo.InvariantCulture, out var w)) { width = w; }
                        else if (line == "ok" || line.StartsWith("fail ", StringComparison.Ordinal)) { final = line; }
                    }
                    await process.WaitForExitAsync(patience.Token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    return new ConsoleWidth(null, "the injector stopped responding while widening the console", false);
                }
                Note(processId, await errors);
                if (final == "ok" && width is not null) { return new ConsoleWidth(width, null, false); }
                if (final is not null)
                {
                    var parts = final.Split(' ');
                    var stage = parts.Length > 1 ? parts[1] : "?";
                    var code = parts.Length > 2 && int.TryParse(parts[2], CultureInfo.InvariantCulture, out var c) ? c : 0;
                    // A console not yet allocated to a process just started: not attached yet.
                    // "process": not the process started (gone, or its id another's): never again.
                    if (stage == "process") { return new ConsoleWidth(null, "the process is no longer the one started, so its console was left alone", false); }
                    return new ConsoleWidth(null, $"the console could not be widened ({stage} error {code})", stage == "attach" && code is 6 or 31 or 87);
                }
                return new ConsoleWidth(null, $"the injector stopped before widening the console (exit 0x{process.ExitCode:X8})", false);
            }
        }
        finally { One.Release(); }
    }

    internal async Task<string?> CaptureIdentityAsync(int processId, DateTimeOffset createdAt, CancellationToken cancellationToken = default)
    {
        await One.WaitAsync(cancellationToken);
        try
        {
            var start = new ProcessStartInfo(path)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            start.ArgumentList.Add(processId.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add("--identity");
            start.ArgumentList.Add(createdAt.ToFileTime().ToString(CultureInfo.InvariantCulture));
            Process? process;
            try { process = ProcessLaunch.Start(start); }
            catch (Exception e) { CouldNotStart(processId, e); return null; }
            if (process is null) { log(NotStarted); return null; }
            using (process)
            {
                process.StandardInput.Close();
                var errors = process.StandardError.ReadToEndAsync();
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                patience.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    var output = await process.StandardOutput.ReadToEndAsync(patience.Token);
                    await process.WaitForExitAsync(patience.Token);
                    Note(processId, await errors);
                    var rows = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    if (process.ExitCode == 0 && rows is [var identity, "ok"]
                        && QueueTarget.Decode(identity) is { } target && target.ProcessId == processId
                        && target.StartedAt == createdAt.ToFileTime() && target.InjectorPath == Path.GetFullPath(path)) { return identity; }
                    log("the injector could not capture the bound target identity");
                    return null;
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    await process.WaitForExitAsync();
                    await errors;
                    log("the injector identity capture was cancelled or timed out");
                    return null;
                }
            }
        }
        finally { One.Release(); }
    }

    async Task<ConsoleScreen> ScreenAsync(int processId)
    {
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(processId.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--screen");
        Process? process;
        try { process = ProcessLaunch.Start(start); }
        catch (Exception e) { return new ConsoleScreen(null, CouldNotStart(processId, e)); }
        if (process is null) { return new ConsoleScreen(null, NotStarted); }
        using (process)
        {
            process.StandardInput.Close();
            var errors = process.StandardError.ReadToEndAsync();
            var rows = new List<string>();
            ScreenCell? cursor = null;
            ConsoleCodePage? page = null;
            string? final = null;
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                while (await process.StandardOutput.ReadLineAsync(patience.Token) is { } line)
                {
                    if (line.StartsWith("row ", StringComparison.Ordinal))
                    {
                        try { rows.Add(Encoding.UTF8.GetString(Convert.FromBase64String(line[4..]))); }
                        catch (FormatException) { return new ConsoleScreen(null, "the injector's screen read was garbled"); }
                    }
                    // "cursor <column> <row>": taken only when it is exactly that and names a row that was read; anything else is no cursor.
                    else if (line.StartsWith("cursor ", StringComparison.Ordinal))
                    {
                        cursor = line.Split(' ') is [_, var column, var row] && int.TryParse(column, NumberStyles.None, CultureInfo.InvariantCulture, out var x)
                            && int.TryParse(row, NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y < rows.Count ? new ScreenCell(x, y) : null;
                    }
                    else if (line.StartsWith("codepage ", StringComparison.Ordinal)) { page = ConsoleCodePage.Parse(line); }
                    else if (line == "ok" || line.StartsWith("fail ", StringComparison.Ordinal)) { final = line; }
                }
                await process.WaitForExitAsync(patience.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                return new ConsoleScreen(null, "the injector stopped responding while reading the screen");
            }
            Note(processId, await errors);
            if (final == "ok") { return new ConsoleScreen(rows, null) { Cursor = cursor, CodePage = page }; }
            if (final is not null)
            {
                var parts = final.Split(' ');
                var code = parts.Length > 2 && int.TryParse(parts[2], CultureInfo.InvariantCulture, out var c) ? c : 0;
                return new ConsoleScreen(null, Explain(parts.Length > 1 ? parts[1] : "?", code));
            }
            return new ConsoleScreen(null, $"the injector stopped before reading the screen (exit 0x{process.ExitCode:X8})");
        }
    }

    async Task<InjectionResult> RunAsync(int processId, KeyPlan plan, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(plan.Duration + TimeSpan.FromSeconds(15));
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(processId.ToString(CultureInfo.InvariantCulture));
        Process? process;
        try { process = ProcessLaunch.Start(start); }
        catch (Exception e) { return Nothing(CouldNotStart(processId, e)); }
        if (process is null) { return Nothing(NotStarted); }

        var ended = false;
        try
        {
            var wrote = false;
            var evidence = new ReplyWriteEvidence(plan);
            string? final = null;
            var errors = process.StandardError.ReadToEndAsync(patience.Token);
            _ = errors.ContinueWith(t => log($"injector stderr read failed: {t.Exception!.GetBaseException().Message}"),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            try
            {
                await process.StandardInput.WriteAsync(plan.ToWorkerScript().AsMemory(), patience.Token);
                // A plan with a final check keeps stdin open: the worker asks before each send, once attached.
                if (plan.Final is null) { process.StandardInput.Close(); }
                else { await process.StandardInput.FlushAsync(patience.Token); }
            }
            // A worker that has already gone is reported by its output below.
            catch (IOException) { }

            string? stopped = null;
            async Task AnswerAsync()
            {
                if (stopped is not null) { return; }
                try { stopped = plan.Final!(); }
                catch (Exception e)
                {
                    log($"injector final check failed: {e.GetType().Name}");
                    stopped = "the final check failed";
                }
                try
                {
                    await process.StandardInput.WriteAsync((stopped is null ? "go\n" : "stop\n").AsMemory(), patience.Token);
                    if (stopped is null) { await process.StandardInput.FlushAsync(patience.Token); }
                    else { process.StandardInput.Close(); }
                }
                catch (IOException) { }
            }

            void Read(string line)
            {
                evidence.Read(line);
                if (line.StartsWith("writing", StringComparison.Ordinal)) { wrote = true; }
                else if (line == "ok" || line.StartsWith("fail ", StringComparison.Ordinal)) { final = line; }
            }

            try
            {
                while (await process.StandardOutput.ReadLineAsync(patience.Token) is { } line)
                {
                    if (plan.Final is not null && line.StartsWith("ready ", StringComparison.Ordinal)) { await AnswerAsync(); }
                    else { Read(line); }
                }
                await process.WaitForExitAsync(patience.Token);
            }
            catch (OperationCanceledException e)
            {
                ended = true;
                var exited = await EndAsync(process);
                return Cancelled(e, exited);
            }
            Note(processId, await errors);

            if (final == "ok") { return evidence.Apply(new InjectionResult(InjectionStatus.Typed, "ok")); }
            if (final is not null)
            {
                var parts = final.Split(' ');
                var stage = parts.Length > 1 ? parts[1] : "?";
                var code = parts.Length > 2 && int.TryParse(parts[2], CultureInfo.InvariantCulture, out var c) ? c : 0;
                // The host's final check refused, inside the worker's attach: nothing of that send went.
                if (stage == "final" && stopped is not null)
                {
                    return evidence.Apply(wrote ? Interrupted($"stopped part way: {stopped}") : Nothing($"stopped before typing: {stopped}"));
                }
                // A later send held to the screen, refused after an earlier one went: what went
                // stays, and nothing after it does.
                if (wrote && (stage, code) == ("screen", 0)) { return evidence.Apply(Interrupted(ScreenChangedPartway)); }
                return evidence.Apply(wrote ? Interrupted($"the injector failed while typing ({stage} error {code})") : Nothing(Explain(stage, code)));
            }
            var exit = process.ExitCode;
            // STATUS_CONTROL_C_EXIT: what Windows ends an attached process with when the
            // console it is attached to closes.
            var closed = unchecked((uint)exit) == 0xC000013A;
            if (wrote)
            {
                return evidence.Apply(Interrupted(closed ? "the session's console closed while the answer was being typed" : $"the injector stopped unexpectedly while typing (exit 0x{exit:X8})"));
            }
            return Nothing(closed ? "the session's console closed before anything was typed" : $"the injector stopped before typing (exit 0x{exit:X8})");
        }
        catch (Exception e) when (e is not InjectorWorkerException)
        {
            // Anything unforeseen leaves the worker perhaps still typing: it is ended, and the
            // exception carries the proof of its end for the host's stop fence (DeliveryGate).
            ended = true;
            throw new InjectorWorkerException(e, await EndAsync(process));
        }
        finally
        {
            if (!ended) { process.Dispose(); }
        }
    }

    internal sealed class ReplyWriteEvidence(KeyPlan plan)
    {
        readonly bool pasteOnly = plan.Sends is [{ Submit: SubmitKey.None }];
        readonly bool supported = plan.Sends is [{ Submit: SubmitKey.None }] or
            [{ Text.Length: 0, Submit: SubmitKey.Enter or SubmitKey.Queue or SubmitKey.Tab }] or
            [{ Submit: SubmitKey.None }, { Text.Length: 0, Submit: SubmitKey.Enter or SubmitKey.Queue or SubmitKey.Tab }];
        readonly int submitIndex = plan.Sends.Count - 1;
        int? text;
        bool? enter = false;
        bool writingText, writingEnter;

        public void Read(string line)
        {
            if (!supported) return;
            if (line == "writing 0") { writingText = true; text = null; }
            else if (line == "wrote 0" && !writingEnter) { writingText = false; text = plan.Sends[0].Text.Length; }
            else if (!pasteOnly && line == $"writing {submitIndex} {plan.Sends[submitIndex].Submit.ToString().ToLowerInvariant()}") { writingEnter = true; enter = null; }
            else if (line == $"wrote {submitIndex}" && writingEnter) { writingEnter = false; enter = true; }
            else if (line.StartsWith("fail partial ", StringComparison.Ordinal)
                && int.TryParse(line.AsSpan(13), CultureInfo.InvariantCulture, out var records) && records >= 0)
            {
                // Each UTF-16 character is a key-down/up pair; the down is the effect.
                if (writingText && records <= 2L * plan.Sends[0].Text.Length) text = records / 2 + records % 2;
                else if (writingEnter && records <= 2) enter = records > 0;
            }
        }

        public InjectionResult Apply(InjectionResult result) => !supported ? result : result with
        {
            TextWritten = text,
            EnterWritten = pasteOnly || plan.Sends[submitIndex].Submit == SubmitKey.Enter ? enter : null,
            SubmitWritten = enter,
            TextFingerprint = text is { } count ? InjectionResult.Fingerprint(plan.Sends[0].Text[..count]) : null,
        };
    }

    internal static InjectionResult Cancelled(Exception error, Task exited)
    {
        if (!exited.IsCompletedSuccessfully) { throw new InjectorWorkerException(error, exited); }
        // A cancelled read can leave a flushed writing announcement buffered and unread.
        return Interrupted("the injector was cancelled and its worker has exited");
    }

    // The worker may still be sending keys: end it, and wait a moment for proof. The proof is its
    // exit, not the kill, so a worker that outlives the wait keeps its handle and is watched until
    // it goes; one whose exit cannot be awaited at all faults, and is never taken as gone.
    static async Task<Task> EndAsync(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception) { }
        var exited = ExitAsync(process);
        try { await exited.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception) { }
        return exited;

        static async Task ExitAsync(Process process)
        {
            try { await process.WaitForExitAsync(); }
            finally { process.Dispose(); }
        }
    }

    // What a send held to the screen (KeySend.Expect) comes to when the screen no longer reads so.
    public const string ScreenChanged = "the prompt on the session's screen changed before anything was typed; look again and answer, or answer at the machine";

    // The same, for a send after the first: the keys before it went, and nothing after.
    public const string ScreenChangedPartway = "the session's screen changed after part of it was typed, so nothing more was";

    // What a person can do about a failure that happened before any key was written.
    internal static string Explain(string stage, int code) => (stage, code) switch
    {
        ("attach", 5) => "the session runs as administrator, and Windows blocks typing into it from here; answer at the machine",
        ("attach", 6 or 31 or 87) => "the session's process has no console the host can reach; answer at the machine",
        ("attach", _) => $"the host could not reach the session's console (error {code}); answer at the machine",
        ("input", _) => $"the host could not open the session's console input (error {code}); answer at the machine",
        ("output", _) => $"the host could not read the session's screen (error {code}); answer at the machine",
        ("screen", 0) => ScreenChanged,
        ("screen", _) => $"the host could not read the session's screen (error {code}); answer at the machine",
        _ => $"the injector could not type ({stage} error {code}); answer at the machine",
    };

    // What the worker says beside its result, on stderr: an attach that Windows refused with
    // error 1 and that it tried again ("note attach retried <n> <ms>", ConsoleAttachRetry,
    // #6168). For the host's log only, never a result, and only that exact shape: whatever else
    // a failing worker writes there is not the log's to carry (#802).
    internal static IEnumerable<string> Notes(string stderr) => stderr.Split('\n').Select(line => line.TrimEnd('\r'))
        .Where(line => line.Split(' ') is ["note", "attach", "retried", var retries, var waited]
            && int.TryParse(retries, NumberStyles.None, CultureInfo.InvariantCulture, out _)
            && int.TryParse(waited, NumberStyles.None, CultureInfo.InvariantCulture, out _));

    void Note(int processId, string stderr)
    {
        foreach (var note in Notes(stderr))
        {
            var parts = note.Split(' ');
            log($"the injector's attach to pid {processId} was refused (error 1) and tried again {parts[3]} time(s) over {parts[4]} ms");
        }
    }

    // The worker did not start, so nothing was typed. Fixed words: each caller says it in its own
    // (a reply or an answer "the machine couldn't deliver it", DeliveryReasons.Of; Launch's folder
    // trust its own, #995), and why goes to the host's log only (#802).
    public const string NotStarted = "the injector could not start";

    string CouldNotStart(int processId, Exception e)
    {
        log($"the injector could not start for pid {processId}: {e.GetType().Name}: {e.Message}");
        return NotStarted;
    }

    static InjectionResult Nothing(string detail) => new(InjectionStatus.NothingTyped, detail);
    static InjectionResult Interrupted(string detail) => new(InjectionStatus.Interrupted, detail);
}
