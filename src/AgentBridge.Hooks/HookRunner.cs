using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Hooks;

// agent-bridge-host-hook: this product's hook, registered for each agent on a machine that
// has migrated from agent-ha-bridge (docs/host-hooks.md):
//
//   agent-bridge-host-hook <agent> <hook>               spool the event while the host is
//                                                       taking them, else the fixed reply
//   agent-bridge-host-hook --fallback <agent> <hook>    the fixed reply alone
//   agent-bridge-host-hook --version
//
// It reads the event from stdin, records its process ancestry, writes both to the spool the
// host reads and prints the reply the agent expects, in tens of milliseconds. When no host is
// taking events (no fresh heartbeat), it prints the same fixed reply and nothing else: unlike
// agent-ha-bridge's hook, it has no PowerShell to fall back to, and never reaches Home
// Assistant, so an agent waits no longer with the host down than with it up.
//
// It never fails the agent (invariant 14): anything unexpected prints the fixed reply and
// exits 0. And the reply to Copilot's ask_user always lets the tool run, at once, so the
// question is shown at the terminal and stays answerable there (invariant 3).
public static class HookRunner
{
    // Beside the program: where the host's runtime is, written when a machine migrates.
    public const string PointerFile = "hook.json";

    public static int Run(IReadOnlyList<string> args, Stream stdin, Stream stdout, HookEnvironment env)
    {
        string? reply = null;
        (string Agent, string Hook)? running = null;
        var replied = false;
        void Reply()
        {
            if (replied || reply is null) { return; }
            replied = true;
            try
            {
                var bytes = Encoding.UTF8.GetBytes(reply);
                stdout.Write(bytes);
                stdout.Flush();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or NotSupportedException) { }
        }

        try
        {
            if (args.Count >= 1 && args[0] == "--version")
            {
                reply = env.Version + "\n";
                Reply();
                return 0;
            }
            var rest = args.ToList();
            var forced = rest.Remove("--fallback");
            if (rest.Count < 2) { return 0; }
            var (agent, hook) = (rest[0], rest[1]);
            // Known before anything below can throw, so a failure note this run could not leave is still logged against it.
            running = (agent, hook);
            if (agent == "claude" && hook == ClaudePermissionHook)
            {
                reply = forced ? "" : ClaudePermission(stdin, env);
                Reply();
                return 0;
            }
            reply = SpoolContract.Reply(agent, hook);
            if (reply is null) { return 0; }
            // Copilot's ask_user needs nothing from its event to be let through (invariant 3), and
            // the host reads its question from the transcript: told at once, its output closed, it
            // is not held on stdin at all; the event is then read and spooled briefly, as it can be.
            var letThrough = agent == "copilot" && hook == "ask_user";
            if (letThrough && !forced)
            {
                Reply();
                try { stdout.Dispose(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            }

            if (forced)
            {
                // The reply needs nothing from the event, so it goes before stdin is touched: an
                // inherited console, or a pipe left open, must not hold it. What was sent is then
                // drained for a moment, so a writer still writing is not cut off mid-event.
                Reply();
                // Logged as any unspooled run is: the intake reads a Codex hook that ran without
                // spooling as one that may have settled an approval, and withdraws what is pending.
                if (RuntimeRoot(env.ExecutableDirectory).Root is { } root)
                {
                    SpoolContract.Record(root, agent, hook, "reply", "--fallback", env.Now(), env.ElapsedMs());
                }
                var drain = ReadInput(stdin, env.FallbackDrain);
                if (drain.Finished && agent == "codex" && drain.Whole
                    && RuntimeRoot(env.ExecutableDirectory).Root is { } runtimeRoot && SpoolContract.CodexSessionId(Trim(drain.Bytes)) is { } session)
                {
                    SpoolContract.WithdrawCodexApproval(runtimeRoot, session);
                }
                return 0;
            }
            // Bounded in time as well as size: an agent sends its event and closes the pipe, but one
            // that left it open would otherwise hold the agent (ask_user above all, invariant 3) on
            // a hook waiting for an end that never comes. Stopped at the deadline, the read is left
            // behind; the process ends without it.
            var wait = letThrough && env.LetThroughInputWait < env.InputWait ? env.LetThroughInputWait : env.InputWait;
            var (finished, utf8, whole) = ReadInput(stdin, wait);

            var (runtime, rootProblem) = RuntimeRoot(env.ExecutableDirectory);
            if (runtime is null)
            {
                // Nowhere to record why, and nothing to hand the event to.
                Reply();
                return 0;
            }

            var path = "reply";
            string? reason = null;
            string? codexSession = null;
            string? codexEvent = null;
            try
            {
                var (alive, why) = SpoolContract.ConsumerState(runtime, env.Now());
                var trimmed = Trim(utf8);
                if (agent == "codex" && finished && whole) { (codexSession, codexEvent) = SpoolContract.CodexEvent(trimmed); }
                if (!alive) { reason = why; }
                else if (!finished) { reason = $"event not finished within {wait.TotalSeconds:0.###}s"; }
                else if (!whole) { reason = "event too large"; }
                else if (!SpoolContract.IsJson(trimmed)) { reason = "unusable event"; }
                else
                {
                    try
                    {
                        SpoolContract.Write(runtime, agent, hook, trimmed, env.Ancestors(), env.Now(), env.ProcessId);
                        path = "spool";
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        reason = "spool failed: " + e.Message;
                    }
                }
            }
            finally
            {
                // A Codex event nobody will hear may be the one that settled an approval at the
                // terminal; on a full disk even the log line saying so can be lost. So its marker
                // goes now, before Codex moves on to a prompt the phone could otherwise answer.
                // One that retires the approval does the same even when spooled: until the intake
                // reaches it (a backlog, a slow pass) the marker would offer an answered approval.
                // After spooling, so a marker armed meanwhile from an older PermissionRequest is
                // either removed here or meets this event still queued (the intake answers nothing
                // while events wait).
                if (codexSession is not null && (path != "spool" || SpoolContract.RetiresCodexApproval(codexEvent))) { SpoolContract.WithdrawCodexApproval(runtime, codexSession); }
                Reply();
                SpoolContract.Record(runtime, agent, hook, path, reason ?? rootProblem, env.Now(), env.ElapsedMs());
            }
            return 0;
        }
        catch (Exception failure)
        {
            Reply();
            // #742: left for the host as the hook's release and the exception's type only (SpoolContract.RecordFailure).
            try
            {
                if (RuntimeRoot(env.ExecutableDirectory).Root is { } root)
                {
                    var kept = SpoolContract.RecordFailure(root, env.Version, failure.GetType().FullName, env.Now(), env.ProcessId, out var expired);
                    if (running is { } run)
                    {
                        // A note past its age that this run removed never reaches the host, so its drop is counted here.
                        for (var i = 0; i < expired; i++) { SpoolContract.Record(root, run.Agent, run.Hook, "failed", "expired failure note dropped", env.Now(), env.ElapsedMs()); }
                        // A note that could not be left (every slot waiting, or the write failed twice) is counted in the log.
                        if (!kept) { SpoolContract.Record(root, run.Agent, run.Hook, "failed", "failure note dropped", env.Now(), env.ElapsedMs()); }
                    }
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            return 0;
        }
    }

    public const string ClaudePermissionHook = "permission";
    // The host's verdict on Claude's PermissionRequest (#1003 C2, not spooled), else nothing; why is logged in one word, never the event or the credential.
    static string ClaudePermission(Stream stdin, HookEnvironment env)
    {
        var (finished, utf8, whole) = ReadInput(stdin, env.InputWait);
        var runtime = RuntimeRoot(env.ExecutableDirectory).Root;
        string? why = null, verdict = null;
        if (!finished || !whole) { why = "event"; }
        else if (HostPipe(env.ExecutableDirectory) is not var (pipe, host)) { why = "pointer"; }
        else if (env.Token()?.Trim() is not { Length: > 0 } token) { why = "credential"; }
        else if (Encoding.UTF8.GetString(Trim(utf8)) is not { Length: > 0 and <= ClaudeApprovalClient.MaxEvent } text) { why = "event"; }
        else { verdict = env.AskHost(pipe, host, token, text, reason => why = reason); }
        if (runtime is not null) { SpoolContract.Record(runtime, "claude", ClaudePermissionHook, verdict ?? "none", why, env.Now(), env.ElapsedMs()); }
        return ClaudeApprovalClient.Reply(verdict);
    }

    // The host's pipe and image the pointer names (written by the host that last started serving), or null.
    public static (string Pipe, string Host)? HostPipe(string? executableDirectory)
    {
        if (string.IsNullOrEmpty(executableDirectory)) { return null; }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(executableDirectory, PointerFile)));
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("pipe", out var p) && p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 } pipe
                && root.TryGetProperty("host", out var h) && h.ValueKind == JsonValueKind.String && h.GetString() is { Length: > 0 } host
                && Path.IsPathFullyQualified(host) && string.Equals(Path.GetFileName(host), "agent-bridge-host.exe", StringComparison.OrdinalIgnoreCase)
                ? (pipe, host) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    // The runtime root the pointer beside the program names, or null with why.
    public static (string? Root, string? Problem) RuntimeRoot(string? executableDirectory)
    {
        if (string.IsNullOrEmpty(executableDirectory)) { return (null, "the hook's own folder is unknown"); }
        byte[] bytes;
        try { bytes = File.ReadAllBytes(Path.Combine(executableDirectory, PointerFile)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, $"no {PointerFile} beside the hook"); }
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var version) && version == 1
                && root.TryGetProperty("runtimeRoot", out var r) && r.ValueKind == JsonValueKind.String
                && r.GetString() is { Length: > 0 } runtime && Path.IsPathFullyQualified(runtime))
            {
                return (runtime, null);
            }
        }
        catch (JsonException) { }
        return (null, $"{PointerFile} is not valid");
    }

    // The pointer's content, for the host to write when a machine migrates. pipe and host, when given, let Claude's permission hook prove the
    // pipe's server is that host before it asks (#1003 C2).
    public static byte[] Pointer(string runtimeRoot, string? pipe = null, string? host = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteString("runtimeRoot", runtimeRoot);
            if (pipe is not null && host is not null)
            {
                writer.WriteString("pipe", pipe);
                writer.WriteString("host", host);
            }
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    // The event, read within wait unless it has already ended. A stream that can seek (a file,
    // a buffer) holds all it ever will and nothing can keep it open, so it is read to its end
    // with no deadline: racing one made an input that was already whole come back "event not
    // finished within 0.5s" whenever the read was scheduled late, as on a slow CI runner (#266).
    // Any other is read on a thread of its own rather than the pool's, so the deadline measures
    // the writer, not how soon a busy pool gets round to starting the read; left behind at the
    // deadline, that thread is a background one and does not hold the process.
    static (bool Finished, byte[] Bytes, bool Whole) ReadInput(Stream stdin, TimeSpan wait)
    {
        if (stdin.CanSeek)
        {
            var (bytes, whole) = ReadAll(stdin, SpoolContract.MaxEventBytes);
            return (true, bytes, whole);
        }
        var read = Task.Factory.StartNew(() => ReadAll(stdin, SpoolContract.MaxEventBytes), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return read.Wait(wait) ? (true, read.Result.Bytes, read.Result.Whole) : (false, [], false);
    }

    // Up to max bytes of stdin, and whether that was all of it. The budget is checked before
    // each read and bounds it, so a writer that keeps the pipe open once max bytes have come
    // cannot hold the hook waiting for one more; an event that fills it is not taken.
    static (byte[] Bytes, bool Whole) ReadAll(Stream stdin, int max)
    {
        try
        {
            using var copy = new MemoryStream();
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var room = max - (int)copy.Length;
                if (room <= 0) { return (copy.ToArray(), false); }
                var read = stdin.Read(buffer, 0, Math.Min(buffer.Length, room));
                if (read <= 0) { return (copy.ToArray(), true); }
                copy.Write(buffer, 0, read);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or NotSupportedException) { return ([], true); }
    }

    static ReadOnlySpan<byte> Trim(byte[] bytes)
    {
        var span = bytes.AsSpan();
        // A byte order mark is not JSON, but an agent on Windows may send one.
        if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) { span = span[3..]; }
        return span.Trim((ReadOnlySpan<byte>)" \t\r\n"u8);
    }
}

// What the hook needs from its process, injectable so tests never depend on the real one.
public sealed class HookEnvironment
{
    public required string? ExecutableDirectory { get; init; }
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.Now;
    public int ProcessId { get; init; } = Environment.ProcessId;
    public Func<IReadOnlyList<int>> Ancestors { get; init; } = () => Ancestry.OfParent();
    public Func<long> ElapsedMs { get; init; } = SinceStart;
    public string Version { get; init; } = "dev";
    // How long --fallback waits, after replying, for an event still being written to it.
    public TimeSpan FallbackDrain { get; init; } = TimeSpan.FromSeconds(2);
    // How long the hook waits for the whole event, so an agent that never closes stdin is not
    // held: an event comes in milliseconds.
    public TimeSpan InputWait { get; init; } = TimeSpan.FromSeconds(5);
    // The same for Copilot's ask_user, which is let through before its event is read: the agent
    // waits for the process too, and the event is only for the record.
    public TimeSpan LetThroughInputWait { get; init; } = TimeSpan.FromMilliseconds(500);
    // The session's credential, which the host gave the agent it launched; the hook inherits it and hands it only to a proven host.
    public Func<string?> Token { get; init; } = () => Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN");
    // Asks the host (pipe, host image, credential, event, log of one word) for a verdict: allow, deny or null.
    public Func<string, string, string, string, Action<string>, string?> AskHost { get; init; } = (pipe, host, token, ev, log) =>
        OperatingSystem.IsWindows() ? ClaudeApprovalClient.AskAsync(pipe, host, token, ev, log).GetAwaiter().GetResult() : null;

    // How long the agent has waited on this process, from when the OS started it.
    static long SinceStart()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            return (long)(DateTime.Now - self.StartTime).TotalMilliseconds;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { return 0; }
    }
}
