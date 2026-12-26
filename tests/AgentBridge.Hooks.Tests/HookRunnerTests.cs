using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Hooks;
using Xunit;

namespace AgentBridge.Hooks.Tests;

// Ported from agent-ha-bridge's hook/main_test.go and tests/test-native-hook.ps1, for this
// product's hook. The difference that matters: with no host taking events, it prints the fixed
// reply and runs nothing else, where agent-ha-bridge's ran its PowerShell hook.
// Run alone: one test holds every pool thread for a moment, which nothing beside it should feel.
[Collection(nameof(HookRunnerTests))]
public sealed class HookRunnerTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "ab-hook-" + Guid.NewGuid().ToString("N")[..8]);
    readonly DateTimeOffset _now = new(2026, 10, 29, 14, 0, 0, TimeSpan.FromHours(-7));
    IReadOnlyList<int> _ancestors = [20, 30];

    string Bin => Path.Combine(_root, "bin");
    string Runtime => Path.Combine(_root, "home", ".agent-ha-bridge", "runtime");
    string Spool => SpoolContract.SpoolDirectory(Runtime);

    public HookRunnerTests()
    {
        Directory.CreateDirectory(Bin);
        Directory.CreateDirectory(Runtime);
        File.WriteAllBytes(Path.Combine(Bin, HookRunner.PointerFile), HookRunner.Pointer(Runtime));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    void Heartbeat(TimeSpan age)
    {
        var path = SpoolContract.HeartbeatPath(Runtime);
        File.WriteAllText(path, "1");
        File.SetLastWriteTimeUtc(path, _now.UtcDateTime - age);
    }

    HookEnvironment Env(DateTimeOffset? at = null, TimeSpan? drain = null, TimeSpan? inputWait = null, TimeSpan? letThrough = null,
        Func<string?>? token = null, Func<string, string, string, string, Action<string>, string?>? askHost = null) => new()
    {
        Token = token ?? (() => null),
        AskHost = askHost ?? ((_, _, _, _, _) => throw new InvalidOperationException("no host in these tests")),
        FallbackDrain = drain ?? TimeSpan.FromSeconds(2),
        InputWait = inputWait ?? TimeSpan.FromSeconds(5),
        LetThroughInputWait = letThrough ?? TimeSpan.FromMilliseconds(500),
        ExecutableDirectory = Bin,
        Now = () => at ?? _now,
        ProcessId = 4242,
        Ancestors = () => _ancestors,
        ElapsedMs = () => 7,
        Version = "9.9.9",
    };

    string Invoke(string stdin, params string[] args) => Invoke(stdin, Env(), args);

    static string Invoke(string stdin, HookEnvironment env, params string[] args)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(stdin));
        using var output = new MemoryStream();
        Assert.Equal(0, HookRunner.Run(args, input, output, env));
        return Encoding.UTF8.GetString(output.ToArray());
    }

    string[] SpoolFiles() => Directory.Exists(Spool) ? Directory.GetFiles(Spool).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray() : [];

    List<JsonElement> Log()
    {
        var path = SpoolContract.LogPath(Runtime);
        if (!File.Exists(path)) { return []; }
        return File.ReadAllLines(path).Where(l => l.Length > 0).Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
    }

    [Fact]
    public void Each_hook_replies_exactly_what_its_PowerShell_script_printed()
    {
        Heartbeat(TimeSpan.Zero);
        var cases = new Dictionary<string, string>
        {
            ["claude/register"] = "",
            ["claude/stop"] = "",
            ["claude/ask"] = "",
            ["claude/notification"] = "",
            ["codex/hook"] = "",
            ["copilot/ask_user"] = "{\"permissionDecision\":\"allow\"}\n",
            ["copilot/agent_stop"] = "{}\n",
            ["copilot/permission"] = "{}\n",
        };
        foreach (var (key, want) in cases)
        {
            Assert.Equal(want, Invoke("{\"a\":1}", key.Split('/')));
        }
        Assert.Equal(cases.Keys.Order(), SpoolContract.Keys.Order());
    }

    [Fact]
    public void With_the_host_taking_events_the_event_is_spooled_verbatim_with_its_ancestry_and_nothing_is_printed_for_Claude()
    {
        Heartbeat(TimeSpan.FromSeconds(5));
        Assert.Equal("", Invoke("  {\"session_id\":\"s1\"}\n", "claude", "stop"));

        var names = SpoolFiles();
        var name = Assert.Single(names);
        Assert.Matches(new Regex(@"^\d{20}-4242-[0-9a-f]{8}\.json$"), name);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Spool, name)));
        var e = doc.RootElement;
        // The fields agent-ha-bridge's daemon reads (Invoke-DaemonHookSpool), by these names.
        Assert.Equal(["v", "agent", "hook", "ancestors", "receivedAt", "event"], e.EnumerateObject().Select(p => p.Name));
        Assert.Equal(1, e.GetProperty("v").GetInt32());
        Assert.Equal("claude", e.GetProperty("agent").GetString());
        Assert.Equal("stop", e.GetProperty("hook").GetString());
        Assert.Equal([20, 30], e.GetProperty("ancestors").EnumerateArray().Select(a => a.GetInt32()));
        Assert.Equal(_now, DateTimeOffset.Parse(e.GetProperty("receivedAt").GetString()!));
        Assert.Equal("{\"session_id\":\"s1\"}", e.GetProperty("event").GetRawText());
    }

    [Fact]
    public void Spool_names_sort_in_the_order_the_events_happened()
    {
        Heartbeat(TimeSpan.Zero);
        for (var i = 0; i < 3; i++)
        {
            Invoke("{\"n\":" + i + "}", Env(_now.AddMilliseconds(2 - i)), "codex", "hook");
        }
        var names = SpoolFiles();
        Assert.Equal(3, names.Length);
        using var first = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Spool, names[0])));
        Assert.Equal(2, first.RootElement.GetProperty("event").GetProperty("n").GetInt32());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(120)]
    public void With_no_host_taking_events_the_fixed_reply_is_printed_and_nothing_is_spooled(int heartbeatAgeSeconds)
    {
        if (heartbeatAgeSeconds >= 0) { Heartbeat(TimeSpan.FromSeconds(heartbeatAgeSeconds)); }
        Assert.Equal("{\"permissionDecision\":\"allow\"}\n", Invoke("{\"q\":1}", "copilot", "ask_user"));
        Assert.Empty(SpoolFiles());
        var line = Assert.Single(Log());
        Assert.Equal("reply", line.GetProperty("path").GetString());
        Assert.Equal(heartbeatAgeSeconds < 0 ? "no daemon heartbeat" : "daemon heartbeat 120s old", line.GetProperty("reason").GetString());
    }

    [Fact]
    public void A_Codex_event_nobody_will_hear_withdraws_its_sessions_approval_marker()
    {
        string Marker(string id)
        {
            var path = SpoolContract.ApprovalMarkerPath(Runtime, id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{}");
            return path;
        }
        var other = Marker("x2");
        // No heartbeat: the event goes nowhere, so whatever it settled at the terminal is unknown.
        var unheard = Marker("x1");
        Invoke("{\"session_id\":\"x1\",\"hook_event_name\":\"PreToolUse\"}", "codex", "hook");
        Assert.False(File.Exists(unheard));
        Assert.True(File.Exists(other));
        // However deeply nested, as deep as the hook accepts.
        var deep = Marker("x1");
        Invoke("{\"session_id\":\"x1\",\"tool_input\":" + string.Concat(Enumerable.Repeat("{\"a\":", 200)) + "{}" + new string('}', 200) + "}", "codex", "hook");
        Assert.False(File.Exists(deep));
        // Nor through the fixed-reply registration.
        var forced = Marker("x1");
        Invoke("{\"session_id\":\"x1\",\"hook_event_name\":\"Stop\"}", Env(drain: TimeSpan.FromSeconds(5)), "--fallback", "codex", "hook");
        Assert.False(File.Exists(forced));
        // Spooled, a new prompt is the host's to settle.
        Heartbeat(TimeSpan.Zero);
        var heard = Marker("x1");
        Invoke("{\"session_id\":\"x1\",\"hook_event_name\":\"PermissionRequest\"}", "codex", "hook");
        Assert.True(File.Exists(heard));
    }

    [Fact]
    public void A_spooled_Codex_event_that_retires_an_approval_withdraws_its_marker_before_Codex_moves_on()
    {
        Heartbeat(TimeSpan.Zero);
        var marker = SpoolContract.ApprovalMarkerPath(Runtime, "x1");
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        File.WriteAllText(marker, "{}");

        // Answered at the terminal: until the host reaches the event, the marker would offer it.
        Invoke("{\"session_id\":\"x1\",\"hook_event_name\":\"PreToolUse\"}", "codex", "hook");

        Assert.False(File.Exists(marker));
        Assert.Single(SpoolFiles());
    }

    [Fact]
    public async Task Ask_user_is_let_through_before_its_event_is_read_and_is_not_held_by_an_open_stdin()
    {
        Heartbeat(TimeSpan.Zero);
        // This half observes ordering, not a deadline: only the test closes stdin. Its
        // ten-second watchdogs remain bounded even if the runner pauses for over 30 s.
        using var pipe = new OpenPipe("{\"toolName\":\"ask_user\"}"u8.ToArray(), waitForClose: true);
        using var output = new FlushedOutput();
        var run = Started(pipe, output, Env(inputWait: Timeout.InfiniteTimeSpan, letThrough: Timeout.InfiniteTimeSpan), "copilot", "ask_user");
        try
        {
            var reply = await output.Reply.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(run.IsCompleted);
            Assert.Equal("{\"permissionDecision\":\"allow\"}\n", reply);
        }
        finally
        {
            pipe.Close_();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(0, await run);
        Assert.Single(SpoolFiles());

        // And done long before the 30 s any other hook would wait.
        using var open = new OpenPipe("{\"toolName\":\"ask_user\"}"u8.ToArray());
        using var boundedOutput = new FlushedOutput();
        var bounded = Started(open, boundedOutput, Env(inputWait: TimeSpan.FromSeconds(30)), "copilot", "ask_user");
        try
        {
            Assert.Equal(0, await bounded.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("{\"permissionDecision\":\"allow\"}\n", await boundedOutput.Reply.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            open.Close_();
            await bounded.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void A_hook_that_finds_another_rotating_the_log_leaves_the_megabyte_just_rotated()
    {
        var log = SpoolContract.LogPath(Runtime);
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllText(log + ".1", "rotated by the first\n");
        File.WriteAllText(log, new string('x', (int)SpoolContract.LogMaxBytes) + "\n");
        // Saw a full log, but by the time it holds the lock the first has rotated it.
        SpoolContract.BeforeRotate = l =>
        {
            File.Move(l, l + ".1", overwrite: true);
            File.WriteAllText(l, "{\"first\":true}\n");
        };
        try { SpoolContract.Record(Runtime, "claude", "stop", "spool", null, DateTimeOffset.Now, 1); }
        finally { SpoolContract.BeforeRotate = null; }

        Assert.StartsWith("xxxx", File.ReadAllText(log + ".1"));
        Assert.StartsWith("{\"first\":true}", File.ReadAllText(log));
        Assert.Equal(2, File.ReadAllLines(log).Length);

        // Nor rotates while another holds the lock.
        File.WriteAllText(log, new string('x', (int)SpoolContract.LogMaxBytes) + "\n");
        File.WriteAllText(log + ".1", "kept\n");
        using (new FileStream(log + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            SpoolContract.Record(Runtime, "claude", "stop", "spool", null, DateTimeOffset.Now, 1);
        }
        Assert.Equal("kept\n", File.ReadAllText(log + ".1"));
    }

    [Fact]
    public void The_fallback_target_prints_the_fixed_reply_and_never_spools_even_with_the_host_up()
    {
        Heartbeat(TimeSpan.Zero);
        Assert.Equal("{}\n", Invoke("{}", "--fallback", "copilot", "agent_stop"));
        Assert.Equal("", Invoke("{}", "--fallback", "claude", "stop"));
        Assert.Empty(SpoolFiles());
        // Each run is logged as unspooled, as the intake must know of a Codex hook that was not.
        Assert.Equal(["copilot/agent_stop:reply:--fallback", "claude/stop:reply:--fallback"],
            Log().Select(l => $"{l.GetProperty("agent").GetString()}/{l.GetProperty("hook").GetString()}:{l.GetProperty("path").GetString()}:{l.GetProperty("reason").GetString()}"));
    }

    [Fact]
    public void A_hook_with_no_pointer_beside_it_prints_the_fixed_reply_and_writes_nowhere()
    {
        File.Delete(Path.Combine(Bin, HookRunner.PointerFile));
        Heartbeat(TimeSpan.Zero);
        Assert.Equal("{}\n", Invoke("{}", "copilot", "permission"));
        File.WriteAllText(Path.Combine(Bin, HookRunner.PointerFile), "{\"version\":1,\"runtimeRoot\":\"relative\\\\path\"}");
        Assert.Equal("{}\n", Invoke("{}", "copilot", "permission"));
        Assert.Empty(SpoolFiles());
        Assert.Empty(Log());
    }

    [Fact]
    public void What_the_PowerShell_hook_would_have_ignored_is_not_handed_on()
    {
        Heartbeat(TimeSpan.Zero);
        foreach (var stdin in new[] { "", "   ", "not json", "{\"a\":1} trailing" })
        {
            Assert.Equal("{\"permissionDecision\":\"allow\"}\n", Invoke(stdin, "copilot", "ask_user"));
        }
        Assert.Empty(SpoolFiles());
        Assert.Equal("", Invoke("{}", "gemini", "stop"));
        Assert.Equal("", Invoke(""));
        Assert.All(Log(), l => Assert.Equal("unusable event", l.GetProperty("reason").GetString()));
    }

    [Fact]
    public void An_event_that_has_already_ended_is_judged_on_what_it_holds_however_short_the_wait()
    {
        // With no time at all to wait, an input already whole is still read and classified, not
        // reported unfinished: the outcome cannot depend on how soon a slow runner reads it (#266).
        Heartbeat(TimeSpan.Zero);
        var none = Env(inputWait: TimeSpan.Zero, letThrough: TimeSpan.Zero);
        Assert.Equal("{\"permissionDecision\":\"allow\"}\n", Invoke("not json", none, "copilot", "ask_user"));
        Assert.Equal("", Invoke("{\"session_id\":\"s1\"}", none, "claude", "stop"));
        var marker = SpoolContract.ApprovalMarkerPath(Runtime, "x1");
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        File.WriteAllText(marker, "{}");
        Invoke("{\"session_id\":\"x1\",\"hook_event_name\":\"Stop\"}", Env(drain: TimeSpan.Zero), "--fallback", "codex", "hook");
        Assert.False(File.Exists(marker));

        Assert.Single(SpoolFiles());
        var lines = Log();
        Assert.Equal(["reply", "spool", "reply"], lines.Select(l => l.GetProperty("path").GetString()));
        Assert.Equal("unusable event", lines[0].GetProperty("reason").GetString());
    }

    [Fact]
    public void A_pipe_its_agent_has_closed_is_read_in_time_while_every_pool_thread_is_busy()
    {
        // A read queued to the pool behind other work waited for a thread, not the writer, and
        // the deadline ran out with the event long since sent (#266). Run from a thread outside
        // the pool, as the real hook's Main is: a pool thread waiting would just run it itself.
        Heartbeat(TimeSpan.Zero);
        // Not disposed: work items still queued when the test ends wait on it after it is set.
        var release = new ManualResetEventSlim();
        ThreadPool.GetMinThreads(out var workers, out _);
        for (var i = 0; i < workers + 200; i++) { ThreadPool.UnsafeQueueUserWorkItem(_ => release.Wait(TimeSpan.FromSeconds(30)), null); }
        try
        {
            var closed = new OpenPipe("not json"u8.ToArray());
            closed.Close_();
            using var output = new MemoryStream();
            var exit = -1;
            var hook = new Thread(() => exit = HookRunner.Run(["copilot", "ask_user"], closed, output, Env(inputWait: TimeSpan.FromSeconds(5), letThrough: TimeSpan.FromSeconds(5))));
            hook.Start();
            Assert.True(hook.Join(TimeSpan.FromSeconds(30)));
            Assert.Equal(0, exit);
        }
        finally { release.Set(); }
        Assert.Equal("unusable event", Log().Single().GetProperty("reason").GetString());
    }

    [Fact]
    public void Every_run_is_logged_with_the_path_it_took_and_why()
    {
        Heartbeat(TimeSpan.Zero);
        Invoke("{}", "claude", "stop");
        Invoke("nope", "claude", "stop");
        // A file where the spool folder should be.
        Directory.Delete(Spool, true);
        File.WriteAllText(Spool, "x");
        Invoke("{}", "codex", "hook");
        File.Delete(Spool);
        Heartbeat(TimeSpan.FromMinutes(5));
        Invoke("{}", "codex", "hook");

        var lines = Log();
        Assert.Equal(["spool", "reply", "reply", "reply"], lines.Select(l => l.GetProperty("path").GetString()));
        Assert.False(lines[0].TryGetProperty("reason", out _));
        Assert.Equal("unusable event", lines[1].GetProperty("reason").GetString());
        Assert.StartsWith("spool failed: ", lines[2].GetProperty("reason").GetString());
        Assert.Equal("daemon heartbeat 300s old", lines[3].GetProperty("reason").GetString());
        Assert.All(lines, l =>
        {
            Assert.Equal(7, l.GetProperty("ms").GetInt64());
            Assert.True(DateTimeOffset.TryParse(l.GetProperty("at").GetString(), out _));
        });
    }

    [Fact]
    public void Nothing_is_logged_for_an_unknown_hook_or_a_version_check()
    {
        Heartbeat(TimeSpan.Zero);
        Invoke("{}", "gemini", "stop");
        Assert.Equal("9.9.9\n", Invoke("", "--version"));
        Assert.Empty(Log());
    }

    [Fact]
    public void The_log_keeps_one_previous_megabyte()
    {
        Heartbeat(TimeSpan.Zero);
        var path = SpoolContract.LogPath(Runtime);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)'x', (int)SpoolContract.LogMaxBytes).ToArray());
        Invoke("{}", "claude", "stop");
        Assert.Equal(SpoolContract.LogMaxBytes, new FileInfo(path + ".1").Length);
        Assert.Single(Log());
    }

    [Fact]
    public void An_unexpected_failure_still_prints_the_fixed_reply_and_exits_zero()
    {
        Heartbeat(TimeSpan.Zero);
        var env = new HookEnvironment
        {
            ExecutableDirectory = Bin,
            Now = () => _now,
            Ancestors = () => throw new InvalidOperationException("boom"),
        };
        Assert.Equal("{\"permissionDecision\":\"allow\"}\n", Invoke("{}", env, "copilot", "ask_user"));

        using var output = new MemoryStream();
        Assert.Equal(0, HookRunner.Run(["copilot", "permission"], new Unreadable(), output, Env()));
        Assert.Equal("{}\n", Encoding.UTF8.GetString(output.ToArray()));
    }

    // #742: the failure is left for the host as the hook's release and the exception's type only, at most three waiting.
    [Fact]
    public void An_unexpected_failure_leaves_the_host_a_closed_note_and_never_more_than_three()
    {
        Heartbeat(TimeSpan.Zero);
        var env = new HookEnvironment
        {
            ExecutableDirectory = Bin,
            Now = () => _now,
            Version = "9.9.9",
            Ancestors = () => throw new InvalidOperationException("C:\\Users\\dana secret"),
        };
        for (var i = 0; i < SpoolContract.MaxFailures + 2; i++) { Invoke("{}", env, "claude", "stop"); }

        var notes = Directory.GetFiles(SpoolContract.FailureDirectory(Runtime));
        Assert.Equal(SpoolContract.MaxFailures, notes.Length);
        var bytes = File.ReadAllBytes(notes[0]);
        Assert.DoesNotContain("dana", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        Assert.Equal(("9.9.9", "System.InvalidOperationException"), SpoolContract.ParseFailure(bytes)!.Value);
        Assert.Empty(SpoolFiles());
    }

    [Fact]
    public void Hooks_failing_at_once_still_leave_at_most_three_notes()
    {
        Parallel.For(0, 24, i => SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, i));

        Assert.Equal(Enumerable.Range(0, SpoolContract.MaxFailures).Select(i => SpoolContract.FailureSlot(SpoolContract.FailureDirectory(Runtime), i)),
            Directory.GetFiles(SpoolContract.FailureDirectory(Runtime)).Order(StringComparer.Ordinal));
    }

    // #5847: a note past its age gives its slot to a new failure, and a failure that could leave none is still logged.
    [Fact]
    public void An_expired_note_frees_its_slot_and_a_dropped_note_is_logged()
    {
        var folder = SpoolContract.FailureDirectory(Runtime);
        var env = new HookEnvironment
        {
            ExecutableDirectory = Bin,
            Now = () => _now,
            Version = "9.9.9",
            Ancestors = () => throw new InvalidOperationException("boom"),
        };
        Heartbeat(TimeSpan.Zero);
        for (var i = 0; i < SpoolContract.MaxFailures + 1; i++) { Invoke("{}", env, "claude", "stop"); }
        Assert.Equal(["failed|failure note dropped"],
            Log().Where(l => l.GetProperty("path").GetString() == "failed").Select(l => $"{l.GetProperty("path").GetString()}|{(l.TryGetProperty("reason", out var r) ? r.GetString() : "")}"));

        File.SetLastWriteTimeUtc(SpoolContract.FailureSlot(folder, 1), (_now - SpoolContract.MaxFailureAge - TimeSpan.FromMinutes(1)).UtcDateTime);
        Assert.True(SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, 7));
        Assert.Equal(SpoolContract.MaxFailures, Directory.GetFiles(folder).Length);
        Assert.Equal(_now.UtcDateTime, File.GetLastWriteTimeUtc(SpoolContract.FailureSlot(folder, 1)));
        Assert.False(SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, 8));
    }

    // An expired note a failing run removes never reaches the host, so that run logs its drop.
    [Fact]
    public void An_expired_note_a_failing_run_removes_is_logged_by_that_run()
    {
        var folder = SpoolContract.FailureDirectory(Runtime);
        for (var i = 0; i < SpoolContract.MaxFailures; i++) { Assert.True(SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, i)); }
        File.SetLastWriteTimeUtc(SpoolContract.FailureSlot(folder, 1), (_now - SpoolContract.MaxFailureAge - TimeSpan.FromMinutes(1)).UtcDateTime);
        var env = new HookEnvironment
        {
            ExecutableDirectory = Bin,
            Now = () => _now,
            Version = "9.9.9",
            Ancestors = () => throw new InvalidOperationException("boom"),
        };
        Heartbeat(TimeSpan.Zero);
        Invoke("{}", env, "claude", "stop");
        Assert.Equal(["failed|expired failure note dropped"],
            Log().Where(l => l.GetProperty("path").GetString() == "failed").Select(l => $"{l.GetProperty("path").GetString()}|{(l.TryGetProperty("reason", out var r) ? r.GetString() : "")}"));
        Assert.Equal(_now.UtcDateTime, File.GetLastWriteTimeUtc(SpoolContract.FailureSlot(folder, 1)));
    }

    [Fact]
    public void An_expired_note_that_cannot_be_deleted_does_not_stop_a_free_slot()
    {
        // Only Windows refuses to delete a file held open without delete sharing.
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = SpoolContract.FailureDirectory(Runtime);
        Assert.True(SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, 1));
        File.SetLastWriteTimeUtc(SpoolContract.FailureSlot(folder, 0), (_now - SpoolContract.MaxFailureAge - TimeSpan.FromMinutes(1)).UtcDateTime);
        using (new FileStream(SpoolContract.FailureSlot(folder, 0), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.True(SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, 2));
        }
        Assert.True(File.Exists(SpoolContract.FailureSlot(folder, 1)));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    // #8183: between finding a note expired and moving it, the host took it and another hook left a fresh note in its
    // slot. The fresh note is kept, not pruned in its place, and nothing is counted as expired.
    [Fact]
    public void A_fresh_note_that_took_an_expired_one_s_slot_is_not_pruned_in_its_place()
    {
        var folder = SpoolContract.FailureDirectory(Runtime);
        for (var i = 0; i < SpoolContract.MaxFailures; i++) { Assert.True(SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, i)); }
        File.SetLastWriteTimeUtc(SpoolContract.FailureSlot(folder, 1), (_now - SpoolContract.MaxFailureAge - TimeSpan.FromMinutes(1)).UtcDateTime);
        SpoolContract.BeforePrune = path =>
        {
            File.Delete(path);
            File.WriteAllText(path, """{"v":1,"type":"System.TimeoutException"}""");
            File.SetLastWriteTimeUtc(path, _now.UtcDateTime);
        };
        try
        {
            Assert.False(SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, 9, out var expired));
            Assert.Equal(0, expired);
        }
        finally { SpoolContract.BeforePrune = null; }

        var notes = Directory.GetFiles(folder);
        Assert.Equal(SpoolContract.MaxFailures, notes.Length);
        Assert.Contains(notes, n => File.ReadAllText(n).Contains("System.TimeoutException", StringComparison.Ordinal));
    }

    // Review on #8183: the fresh note moved out by mistake found its slot filled again by another hook before it went back,
    // and every other slot taken. It is handed to the host under a claim name rather than deleted.
    [Fact]
    public void A_fresh_note_moved_out_by_mistake_is_kept_for_the_host_when_every_slot_is_taken_again()
    {
        var folder = SpoolContract.FailureDirectory(Runtime);
        for (var i = 0; i < SpoolContract.MaxFailures; i++) { Assert.True(SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, i)); }
        File.SetLastWriteTimeUtc(SpoolContract.FailureSlot(folder, 1), (_now - SpoolContract.MaxFailureAge - TimeSpan.FromMinutes(1)).UtcDateTime);
        SpoolContract.BeforePrune = path =>
        {
            File.Delete(path);
            File.WriteAllText(path, """{"v":1,"type":"System.TimeoutException"}""");
            File.SetLastWriteTimeUtc(path, _now.UtcDateTime);
        };
        SpoolContract.AfterPruneMove = path => File.WriteAllText(path, """{"v":1,"type":"System.InvalidOperationException"}""");
        try { Assert.False(SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, 9, out _)); }
        finally { (SpoolContract.BeforePrune, SpoolContract.AfterPruneMove) = (null, null); }

        var kept = Enumerable.Range(0, SpoolContract.MaxFailures).Select(slot => SpoolContract.FailureClaim(folder, slot)).Where(File.Exists).ToArray();
        Assert.Single(kept);
        Assert.Contains("System.TimeoutException", File.ReadAllText(kept[0]), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    // Review on #8183: a note the host has claimed still holds its slot until journaled, so a hook neither refills that
    // slot nor counts the folder as having room, and at most MaxFailures notes ever wait.
    [Fact]
    public void A_slot_the_host_has_claimed_is_not_refilled_before_it_is_journaled()
    {
        var folder = SpoolContract.FailureDirectory(Runtime);
        Directory.CreateDirectory(folder);
        File.WriteAllText(SpoolContract.FailureClaim(folder, 0), """{"v":1,"type":"System.TimeoutException"}""");
        Assert.True(SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, 1));
        Assert.False(File.Exists(SpoolContract.FailureSlot(folder, 0)));
        Assert.True(SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, 2));
        Assert.False(SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, 3));
        Assert.Equal(SpoolContract.MaxFailures, Directory.GetFiles(folder).Length);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    // #8183: a linked failure folder is one the host never reads, so the hook neither prunes nor writes through it.
    [Fact]
    [Trait("Category", "Process")]
    public void A_linked_failure_folder_is_left_alone()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        var stale = SpoolContract.FailureSlot(outside, 0);
        File.WriteAllText(stale, "{}");
        File.SetLastWriteTimeUtc(stale, (_now - SpoolContract.MaxFailureAge - TimeSpan.FromMinutes(1)).UtcDateTime);
        var folder = SpoolContract.FailureDirectory(Runtime);
        Directory.CreateDirectory(Runtime);
        if (OperatingSystem.IsWindows())
        {
            using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", folder, outside]) { RedirectStandardOutput = true, UseShellExecute = false })!;
            mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
        }
        else { Directory.CreateSymbolicLink(folder, outside); }

        Assert.False(SpoolContract.RecordFailure(Runtime, "9.9.9", "System.Exception", _now, 1, out var expired));
        Assert.Equal(0, expired);
        Assert.True(File.Exists(stale));
        Assert.Equal([stale], Directory.GetFiles(outside));
        Directory.Delete(folder);
    }

    [Theory]
    [InlineData("""{"v":1,"version":"1.2.3","type":"System.Exception","message":"x"}""")]
    [InlineData("""{"v":2,"version":"1.2.3","type":"System.Exception"}""")]
    [InlineData("""{"v":1,"version":1,"type":"System.Exception"}""")]
    [InlineData("""{"v":1,"version":"1.2.3"}""")]
    [InlineData("""{"v":1,"type":"System.Exception","type":"System.Exception"}""")]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("""{"v":1,"type":"System.Exception"}garbage""")]
    [InlineData("""{"v":1,"type":"System.Exception"}{}""")]
    public void A_note_the_hook_did_not_write_is_refused(string note) =>
        Assert.Null(SpoolContract.ParseFailure(Encoding.UTF8.GetBytes(note)));

    sealed class Unreadable : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("the pipe broke");
    }

    [Fact]
    public void Copilot_ask_user_gets_its_allow_at_once_even_with_more_input_than_any_event()
    {
        Heartbeat(TimeSpan.Zero);
        var huge = "{\"x\":\"" + new string('a', SpoolContract.MaxEventBytes) + "\"}";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("{\"permissionDecision\":\"allow\"}\n", Invoke(huge, "copilot", "ask_user"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
        // Cut at the limit, it is no longer one JSON value, so it is not spooled half-read.
        Assert.Empty(SpoolFiles());
    }

    [Fact]
    public void A_spool_file_agent_ha_bridges_Go_hook_wrote_reads_back_as_the_same_event()
    {
        var go = "{\"v\":1,\"agent\":\"codex\",\"hook\":\"hook\",\"ancestors\":[812,600,4],\"receivedAt\":\"2026-10-29T14:00:00.123456789-07:00\",\"event\":{\"session_id\":\"x\",\"hook_event_name\":\"PreToolUse\"}}";
        var e = SpoolContract.Parse(Encoding.UTF8.GetBytes(go), "00000000000000000001-1-abcdef01.json")!;
        Assert.Equal(("codex/hook", 1), (e.Key, e.Version));
        Assert.Equal([812, 600, 4], e.Ancestors);
        Assert.Equal("PreToolUse", e.Event.GetProperty("hook_event_name").GetString());
        Assert.NotNull(e.ReceivedAt);
        Assert.Null(SpoolContract.Parse("[1]"u8, "x.json"));
        Assert.Null(SpoolContract.Parse("{\"agent\":1,\"hook\":\"x\"}"u8, "x.json"));
    }

    [Fact]
    public void The_walk_up_the_process_tree_stops_at_its_limit_an_unknown_process_and_a_loop()
    {
        var parents = new Dictionary<int, int> { [10] = 20, [20] = 30, [30] = 1, [1] = 0 };
        int? Lookup(int p) => parents.TryGetValue(p, out var v) ? v : null;
        Assert.Equal([10, 20, 30, 1], Ancestry.Walk(10, 12, Lookup));
        Assert.Equal([10, 20], Ancestry.Walk(10, 2, Lookup));
        var loop = new Dictionary<int, int> { [5] = 6, [6] = 5 };
        Assert.Equal([5, 6], Ancestry.Walk(5, 12, p => loop.TryGetValue(p, out var v) ? v : null));
        Assert.Equal([99], Ancestry.Walk(99, 12, Lookup));
    }

    [Fact]
    public void The_real_ancestry_starts_at_this_processs_parent()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) { return; }
        var chain = Ancestry.OfParent();
        Assert.NotEmpty(chain);
        Assert.DoesNotContain(Environment.ProcessId, chain);
        using var parent = System.Diagnostics.Process.GetProcessById(chain[0]);
        Assert.False(parent.HasExited);
        Assert.Equal(chain[0], Ancestry.ParentOf(Environment.ProcessId));
    }
    [Fact]
    public void Two_hooks_that_open_the_log_at_the_same_end_both_keep_their_record()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var log = SpoolContract.LogPath(Runtime);
        File.WriteAllText(log, "{\"at\":\"earlier\"}\n");

        using (var first = AtomicAppend.Open(log))
        using (var second = AtomicAppend.Open(log))
        {
            Assert.True(first.Append("{\"agent\":\"codex\",\"path\":\"fallback\"}\n"u8));
            Assert.True(second.Append("{\"agent\":\"claude\",\"path\":\"spool\"}\n"u8));
        }

        Assert.Equal(["{\"at\":\"earlier\"}", "{\"agent\":\"codex\",\"path\":\"fallback\"}", "{\"agent\":\"claude\",\"path\":\"spool\"}"], File.ReadAllLines(log));
    }
    // Stdin as an agent's pipe that has sent what it will and never closes: a read past the
    // data waits until the test ends it.
    sealed class OpenPipe(byte[] data, bool waitForClose = false) : Stream, IDisposable
    {
        int _at;
        readonly ManualResetEventSlim _closed = new();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_at < data.Length)
            {
                var n = Math.Min(count, data.Length - _at);
                Array.Copy(data, _at, buffer, offset, n);
                _at += n;
                return n;
            }
            if (waitForClose) { _closed.Wait(); }
            else { _closed.Wait(TimeSpan.FromSeconds(30)); }
            return 0;
        }
        public void Close_() => _closed.Set();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    sealed class FlushedOutput : MemoryStream
    {
        readonly TaskCompletionSource<string> _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> Reply => _reply.Task;
        public override void Flush()
        {
            base.Flush();
            _reply.TrySetResult(Encoding.UTF8.GetString(ToArray()));
        }
    }

    // A real hook starts on its own main thread, not behind work queued to the test's pool.
    static Task<int> Started(Stream stdin, Stream stdout, HookEnvironment env, params string[] args) =>
        Task.Factory.StartNew(() => HookRunner.Run(args, stdin, stdout, env), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    static (Task<int> Run, MemoryStream Output) Started(Stream stdin, HookEnvironment env, params string[] args)
    {
        var output = new MemoryStream();
        return (Started(stdin, output, env, args), output);
    }

    [Fact]
    public async Task The_fallback_replies_at_once_even_when_stdin_never_closes()
    {
        var pipe = new OpenPipe("{\"toolName\":\"ask_user\"}"u8.ToArray());
        var (run, output) = Started(pipe, Env(drain: TimeSpan.FromMilliseconds(100)), "--fallback", "copilot", "agent_stop");

        var exit = await run.WaitAsync(TimeSpan.FromSeconds(10));
        pipe.Close_();
        Assert.Equal(0, exit);
        Assert.Equal("{}\n", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public async Task Ask_user_is_let_through_in_bounded_time_when_its_agent_never_closes_stdin()
    {
        Heartbeat(TimeSpan.Zero);
        var pipe = new OpenPipe("{\"toolName\":\"ask_user\"}"u8.ToArray());
        var (run, output) = Started(pipe, Env(inputWait: TimeSpan.FromMilliseconds(200)), "copilot", "ask_user");

        var exit = await run.WaitAsync(TimeSpan.FromSeconds(10));
        pipe.Close_();
        Assert.Equal(0, exit);
        Assert.Equal("{\"permissionDecision\":\"allow\"}\n", Encoding.UTF8.GetString(output.ToArray()));
        // Possibly not all of it: never spooled.
        Assert.Empty(SpoolFiles());
        Assert.StartsWith("event not finished within", Log().Last().GetProperty("reason").GetString());
    }

    [Fact]
    public async Task An_event_that_fills_the_budget_gets_the_fixed_reply_without_waiting_for_more()
    {
        Heartbeat(TimeSpan.Zero);
        var full = new byte[SpoolContract.MaxEventBytes];
        Array.Fill(full, (byte)' ');
        var pipe = new OpenPipe(full);
        var (run, output) = Started(pipe, Env(), "copilot", "agent_stop");

        await run.WaitAsync(TimeSpan.FromSeconds(10));
        pipe.Close_();
        Assert.Equal("{}\n", Encoding.UTF8.GetString(output.ToArray()));
        Assert.Empty(SpoolFiles());
        Assert.Equal("event too large", Log().Last().GetProperty("reason").GetString());
    }

    // #1003 C2: Claude's PermissionRequest asks the host the pointer names, with the session's credential, and prints only its verdict.
    (string Pipe, string Host, string Token, string Event)? _asked;

    string Permission(string? token, bool withHost = true, string verdict = "allow", params string[] extra)
    {
        var host = Path.Combine(_root, "app", "agent-bridge-host.exe");
        File.WriteAllText(Path.Combine(Bin, HookRunner.PointerFile), withHost
            ? JsonSerializer.Serialize(new { version = 1, runtimeRoot = Runtime, pipe = "AgentBridge.Host.0123", host })
            : Encoding.UTF8.GetString(HookRunner.Pointer(Runtime)));
        var env = Env(token: () => token, askHost: (pipe, h, t, ev, log) => { _asked = (pipe, h, t, ev); return verdict; });
        return Invoke("{\"tool_name\":\"Bash\"}", env, ["claude", HookRunner.ClaudePermissionHook, .. extra]);
    }

    [Fact]
    public void Claude_permission_prints_the_hosts_verdict_and_spools_nothing()
    {
        Assert.Contains("\"behavior\":\"allow\"", Permission("tok"), StringComparison.Ordinal);
        Assert.Equal(("AgentBridge.Host.0123", Path.Combine(_root, "app", "agent-bridge-host.exe"), "tok", "{\"tool_name\":\"Bash\"}"), _asked);
        Assert.Empty(SpoolFiles());
        Assert.Equal("allow", Log().Last().GetProperty("path").GetString());
        Assert.DoesNotContain("tok", File.ReadAllText(SpoolContract.LogPath(Runtime)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true, "credential")]
    [InlineData("  ", true, "credential")]
    [InlineData("tok", false, "pointer")]
    public void Claude_permission_without_a_credential_or_a_named_host_asks_nobody_and_prints_nothing(string? token, bool withHost, string why)
    {
        Assert.Equal("", Permission(token, withHost));
        Assert.Null(_asked);
        Assert.Equal(why, Log().Last().GetProperty("reason").GetString());
    }

    [Fact]
    public void Claude_permission_on_the_fallback_path_asks_nobody()
    {
        Assert.Equal("", Permission("tok", extra: "--fallback"));
        Assert.Null(_asked);
    }

    [Theory]
    [InlineData("relative\\\\agent-bridge-host.exe")]
    [InlineData("C:\\\\x\\\\other.exe")]
    public void The_pointers_host_must_be_a_full_path_to_the_host(string host)
    {
        File.WriteAllText(Path.Combine(Bin, HookRunner.PointerFile), $"{{\"version\":1,\"pipe\":\"p\",\"host\":\"{host}\"}}");
        Assert.Null(HookRunner.HostPipe(Bin));
    }
}

[CollectionDefinition(nameof(HookRunnerTests), DisableParallelization = true)]
public sealed class HookRunnerTestsRunAlone;
