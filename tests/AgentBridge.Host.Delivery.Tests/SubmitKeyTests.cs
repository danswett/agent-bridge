using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Windows;
using AgentBridge.Protocol;
using Xunit;

public sealed class SubmitKeyTests
{
    [Theory]
    [InlineData("Enter to confirm", false, false)]
    [InlineData("eNtEr To CoNfIrM", false, true)]
    [InlineData("ENTER TO CONFIRM", false, true)]
    [InlineData("spinner changed", true, true)]
    public void Dialog_checks_round_trip_through_the_worker_ignoring_case_without_changing_legacy_checks(string text, bool safe, bool legacySafe)
    {
        var check = new ScreenRowCheck(0, ScreenCheck.WithNoneIgnoreCase, ["Enter to confirm"]);
        Assert.Equal(safe, check.Passes([text]));
        Assert.False(check.Passes([]));
        var plan = new KeyPlan([new("", SubmitKey.Enter, 0, 0, Checks: [check])]);
        var worker = System.Reflection.Assembly.Load("agent-bridge-injector").GetType("AgentBridge.Injector.Program")!;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(plan.ToWorkerScript()));
        var sends = Assert.IsAssignableFrom<System.Collections.IList>(worker.GetMethod("Read", flags)!.Invoke(null, [input]));
        var send = Assert.Single(sends.Cast<object>());
        var decoded = Assert.Single(Assert.IsType<List<(char Kind, int Row, string[] Values)>>(send.GetType().GetProperty("Checks")!.GetValue(send)));
        Assert.Equal('!', decoded.Kind);
        var passes = worker.GetMethod("Passes", flags)!;
        Assert.Equal(safe, passes.Invoke(null, [new List<string> { text }, decoded.Kind, decoded.Row, decoded.Values, null]));
        Assert.Equal(false, passes.Invoke(null, [new List<string>(), decoded.Kind, decoded.Row, decoded.Values, null]));
        Assert.Equal(legacySafe, passes.Invoke(null, [new List<string> { text }, '-', decoded.Row, decoded.Values, null]));
    }

    // The cursor check, host and worker agreeing (KeyPlan: "the two must agree"): it passes only with the cursor read at exactly
    // that cell. No cursor (outside the window, or a read that gave none) never passes, and neither does a check that names no
    // single column in plain digits: a send held to a cell is never typed for want of knowing where the cursor is.
    [Theory]
    [InlineData(2, 9, 2, 9, true)]
    [InlineData(2, 9, 3, 9, false)]
    [InlineData(2, 9, 27, 9, false)]
    [InlineData(2, 9, 2, 8, false)]
    [InlineData(2, 9, null, null, false)]
    public void A_cursor_check_round_trips_through_the_worker_and_passes_only_at_its_cell(int column, int row, int? cursorColumn, int? cursorRow, bool passes)
    {
        var check = ScreenRowCheck.Cursor(new ScreenCell(column, row));
        ScreenCell? cursor = cursorColumn is { } x && cursorRow is { } y ? new ScreenCell(x, y) : null;
        var rows = Enumerable.Repeat("> Try \"refactor <filepath>\"", 12).ToList();
        Assert.Equal(passes, check.Passes(rows, cursor));
        // Asked without a cursor at all, as code written before it asks: never passed.
        Assert.False(check.Passes(rows));

        var worker = System.Reflection.Assembly.Load("agent-bridge-injector").GetType("AgentBridge.Injector.Program")!;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(new KeyPlan([new("x", SubmitKey.None, 0, 0, Checks: [check])]).ToWorkerScript()));
        var send = Assert.Single(Assert.IsAssignableFrom<System.Collections.IList>(worker.GetMethod("Read", flags)!.Invoke(null, [input])).Cast<object>());
        var decoded = Assert.Single(Assert.IsType<List<(char Kind, int Row, string[] Values)>>(send.GetType().GetProperty("Checks")!.GetValue(send)));
        Assert.Equal(('@', row), (decoded.Kind, decoded.Row));
        var cell = worker.GetNestedType("Cell", System.Reflection.BindingFlags.NonPublic)!;
        var workerCursor = cursor is { } at ? Activator.CreateInstance(cell, at.Column, at.Row) : null;
        var workerPasses = worker.GetMethod("Passes", flags)!;
        Assert.Equal(passes, workerPasses.Invoke(null, [rows, decoded.Kind, decoded.Row, decoded.Values, workerCursor]));
        // A check naming no single plain column is no cell: the worker types nothing, wherever the cursor is.
        foreach (var bad in new[] { Array.Empty<string>(), ["2", "2"], ["+2"], [" 2"], ["two"] })
        {
            Assert.Equal(false, workerPasses.Invoke(null, [rows, '@', row, bad, Activator.CreateInstance(cell, column, row)]));
            Assert.False(new ScreenRowCheck(row, ScreenCheck.CursorAt, bad).Passes(rows, new ScreenCell(column, row)));
        }
    }

    // #5993: a plan with a Final check says "final" first and "end" last, and the worker reads to "end", not to the end of
    // stdin, which stays open for its "go"; cut before "end" it is no plan. A plan without Final is read as before.
    [Theory]
    [InlineData(true, "", 1)]
    [InlineData(true, "go\n", 1)]
    [InlineData(true, null, -1)]
    [InlineData(false, "", 1)]
    public void Worker_reads_a_final_plan_to_its_end_line_and_leaves_the_answers_unread(bool final, string? after, int count)
    {
        var plan = new KeyPlan([new("", SubmitKey.Enter, 0, 0)]) { Final = final ? () => null : null };
        var script = plan.ToWorkerScript();
        Assert.Equal(final, script.Split('\n')[1] == "final" && script.EndsWith("end\n", StringComparison.Ordinal));
        if (after is null) { script = script[..^"end\n".Length]; }
        var worker = System.Reflection.Assembly.Load("agent-bridge-injector").GetType("AgentBridge.Injector.Program")!;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(script + after));
        var sends = worker.GetMethod("Read", flags)!.Invoke(null, [input]) as System.Collections.IList;
        Assert.Equal(count, sends?.Count ?? -1);
        if (after == "go\n")
        {
            var commands = (StreamReader)worker.GetField("commands", flags)!.GetValue(null)!;
            Assert.Equal("go", commands.ReadLine());
        }
    }

    [Theory]
    [InlineData(SubmitKey.Queue)]
    [InlineData(SubmitKey.Tab)]
    public void Compat_false_preserves_native_enqueue_and_explicit_None_removes_it(SubmitKey key)
    {
        var send = new KeySend("hello", key, 0, 0);
        Assert.Equal(key, (send with { Enter = false }).Submit);
        Assert.Equal(SubmitKey.None, (send with { Submit = SubmitKey.None }).Submit);
    }

    [Fact]
    public void Queue_is_a_distinct_submit_with_its_own_delay_and_never_Enter()
    {
        var plan = new KeyPlan([new("hello", SubmitKey.Queue, 300, 20)]);
        Assert.Contains(" 2 300 20\n", plan.ToWorkerScript());
        Assert.False(plan.Sends[0].Enter);
        Assert.Equal(TimeSpan.FromMilliseconds(320), plan.Duration);
        Assert.Equal("5 chars queue", plan.Describe());
    }

    [Theory]
    [InlineData("0", SubmitKey.None)]
    [InlineData("1", SubmitKey.Enter)]
    [InlineData("2", SubmitKey.Queue)]
    [InlineData("3", SubmitKey.Tab)]
    [InlineData("4", SubmitKey.Clear)]
    public void Worker_decodes_every_explicit_submit_without_treating_queue_as_none(string token, SubmitKey expected)
    {
        Assert.True(SubmitKeys.TryDecode(token, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("5")]
    [InlineData("01")]
    [InlineData("queue")]
    public void Unknown_worker_submit_is_refused_before_any_keys(string token) =>
        Assert.False(SubmitKeys.TryDecode(token, out _));

    [Fact]
    public void Undefined_submit_never_becomes_an_unsubmitted_text_burst()
    {
        Assert.Throws<ArgumentException>(() => new KeyPlan([new("hello", (SubmitKey)99, 0, 0)]).ToWorkerScript());
        Assert.Throws<ArgumentException>(() => ConsoleKeyInput.Submit((SubmitKey)99));
    }

    [Fact]
    public void Queue_writes_Q_down_and_up_with_left_control_not_a_text_control_character()
    {
        var records = ConsoleKeyInput.Submit(SubmitKey.Queue);
        Assert.Equal(2, records.Length);
        Assert.Equal(new[] { 1, 0 }, records.Select(r => r.KeyDown));
        Assert.All(records, r =>
        {
            Assert.Equal((ushort)1, r.EventType);
            Assert.Equal((ushort)1, r.RepeatCount);
            Assert.Equal((ushort)0x51, r.VirtualKeyCode);
            Assert.Equal(8u, r.ControlKeyState);
            Assert.Equal('\u0011', r.UnicodeChar);
        });
        Assert.Empty(ConsoleKeyInput.Submit(SubmitKey.None));
    }

    [Fact]
    public void Codex_enqueue_is_a_real_Tab_key_with_no_Enter_or_control_chord()
    {
        var records = ConsoleKeyInput.Submit(SubmitKey.Tab);
        Assert.Equal(new[] { 1, 0 }, records.Select(r => r.KeyDown));
        Assert.All(records, r =>
        {
            Assert.Equal((ushort)0x09, r.VirtualKeyCode);
            Assert.Equal('\t', r.UnicodeChar);
            Assert.Equal(0u, r.ControlKeyState);
        });
        var plan = new KeyPlan([new("hello", SubmitKey.None, 0, 300), new("", SubmitKey.Tab, 0, 0)]);
        Assert.Contains(" 3 0 0\n", plan.ToWorkerScript());
        Assert.Equal("5 chars | tab", plan.Describe());
        Assert.DoesNotContain(plan.Sends, s => s.Submit == SubmitKey.Enter);
    }

    // #8504 Codex: its box edits only on real key events, so taking a stopped handoff back out is Ctrl+E then Ctrl+U as
    // virtual keys with left control held, never the control characters typed as text (VK 0), which Codex ignores.
    [Fact]
    public void Clear_writes_Ctrl_E_then_Ctrl_U_as_real_keys_and_round_trips_through_the_worker()
    {
        var records = ConsoleKeyInput.Submit(SubmitKey.Clear);
        Assert.Equal(new ushort[] { 0x45, 0x45, 0x55, 0x55 }, records.Select(r => r.VirtualKeyCode));
        Assert.Equal(new[] { '\u0005', '\u0005', '\u0015', '\u0015' }, records.Select(r => r.UnicodeChar));
        Assert.Equal(new[] { 1, 0, 1, 0 }, records.Select(r => r.KeyDown));
        Assert.All(records, r => { Assert.Equal((ushort)1, r.EventType); Assert.Equal((ushort)1, r.RepeatCount); Assert.Equal(8u, r.ControlKeyState); });
        Assert.DoesNotContain(records, r => r.VirtualKeyCode is 13 or 0x1B || r.UnicodeChar is '\r' or '\u0003');

        var plan = new KeyPlan([new("", SubmitKey.Clear, 0, 0)]);
        Assert.Contains(" 4 0 0\n", plan.ToWorkerScript());
        Assert.Equal("clear", plan.Describe());
        Assert.False(plan.Sends[0].Enter);
        var worker = System.Reflection.Assembly.Load("agent-bridge-injector").GetType("AgentBridge.Injector.Program")!;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(plan.ToWorkerScript()));
        var send = Assert.Single(Assert.IsAssignableFrom<System.Collections.IList>(worker.GetMethod("Read", flags)!.Invoke(null, [input])).Cast<object>());
        Assert.Equal("Clear", send.GetType().GetProperty("Submit")!.GetValue(send)!.ToString());
    }

    [Theory]
    [InlineData(AgentKind.Copilot, SubmitKey.Queue, "EscapeEscape")]
    [InlineData(AgentKind.Codex, SubmitKey.Tab, "Unknown")]
    [InlineData(AgentKind.Claude, null, "Escape")]
    public void Documented_adapter_actions_never_activate_unverified_enqueue_or_inject_stop(AgentKind agent, SubmitKey? enqueue, string stop)
    {
        var input = QueueSubmitPolicy.Inputs[agent];
        Assert.Equal(enqueue, input.Enqueue);
        Assert.Equal(stop, input.Stop.ToString());
        foreach (var kind in Enum.GetValues<DeliveryTerminalKind>().Append((DeliveryTerminalKind)99))
        {
            Assert.False(QueueSubmitPolicy.CanEnqueue(agent, kind));
            Assert.Null(QueueSubmitPolicy.Select(agent, kind, false, true));
            Assert.Equal(SubmitKey.Enter, QueueSubmitPolicy.Select(agent, kind, true, true));
            Assert.Equal(SubmitKey.Enter, QueueSubmitPolicy.Select(agent, kind, false, true, urgent: true));
        }
        foreach (var key in new[] { input.Enqueue, input.Steer }.OfType<SubmitKey>())
        {
            Assert.DoesNotContain(ConsoleKeyInput.Submit(key), r => r.UnicodeChar == '\u0003' || r.VirtualKeyCode == 0x1B);
        }
    }

    [Fact]
    public void Text_keeps_UTF16_pairs_and_Enter_retains_its_virtual_key()
    {
        var records = ConsoleKeyInput.Text("\uD83D\uDE80\r");
        Assert.Equal(6, records.Length);
        Assert.Equal(new[] { '\uD83D', '\uDE80', '\r' }, records.Where(r => r.KeyDown == 1).Select(r => r.UnicodeChar));
        Assert.All(records[..4], r => Assert.Equal((ushort)0, r.VirtualKeyCode));
        Assert.All(records[4..], r => Assert.Equal((ushort)13, r.VirtualKeyCode));
        Assert.All(ConsoleKeyInput.Submit(SubmitKey.Enter), r => Assert.Equal((ushort)13, r.VirtualKeyCode));
    }

    // #8354 review: the host's own Ctrl+E/Ctrl+U go as real Ctrl key events (Codex ignores them as characters); nothing else gains Ctrl,
    // and the interrupt character never becomes a Ctrl+C key.
    [Fact]
    public void The_line_clear_keys_go_as_Ctrl_key_events_and_nothing_else_does()
    {
        var records = ConsoleKeyInput.Text("\u0005\u0015a\u0003\t");
        Assert.Equal(new (char, ushort, uint, int)[] { ('\u0005', 0x45, 8, 1), ('\u0005', 0x45, 8, 0), ('\u0015', 0x55, 8, 1), ('\u0015', 0x55, 8, 0) },
            records[..4].Select(r => (r.UnicodeChar, r.VirtualKeyCode, r.ControlKeyState, r.KeyDown)));
        Assert.All(records[4..], r => Assert.Equal(((ushort)0, 0u), (r.VirtualKeyCode, r.ControlKeyState)));
    }

    [Fact]
    public void Every_unqualified_terminal_waits_while_working_then_submits_only_when_idle()
    {
        foreach (var kind in Enum.GetValues<DeliveryTerminalKind>().Append((DeliveryTerminalKind)99))
        {
            Assert.Null(QueueSubmitPolicy.Select(AgentKind.Copilot, kind, false, true));
            Assert.Equal(SubmitKey.Enter, QueueSubmitPolicy.Select(AgentKind.Copilot, kind, true, true));
            Assert.Equal(SubmitKey.Enter, QueueSubmitPolicy.Select(AgentKind.Copilot, kind, false, true, urgent: true));
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, null)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void Unknown_state_or_occupied_box_never_authorizes_even_urgent_keys(bool? idle, bool? empty)
    {
        foreach (var agent in Enum.GetValues<AgentKind>().Append((AgentKind)99))
        {
            Assert.Null(QueueSubmitPolicy.Select(agent, DeliveryTerminalKind.WindowsTerminal, idle, empty));
            Assert.Null(QueueSubmitPolicy.Select(agent, DeliveryTerminalKind.WindowsTerminal, idle, empty, urgent: true));
        }
    }
}
