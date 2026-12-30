using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AgentReplyFlowTests
{
    // Typed-delivery contract (#8527): a stopped lane handoff takes back out only the words its sends provably wrote. A box
    // holding exactly those is cleared (Ctrl+U to the proved cursor, then Ctrl+E) and reported cleared; one character more is not the host's, so the box
    // is never pressed on, the handoff is parked as a foreign draft, and the next reply finds the box occupied.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Contract_a_stopped_lane_handoff_withdraws_only_its_own_written_words(bool foreign)
    {
        var frame = await IdleClaudeLaneAsync();
        var injects = 0;
        console.OnInject = plan =>
        {
            if (Withdrawing(plan)) { console.Rows = ClaudeCleared(); return; }
            console.Rows = ClaudeIdle(frame[..(++injects == 1 ? 100 : foreign ? 106 : 105)]);
        };
        console.Result = plan => injects < 2 || Withdrawing(plan) ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 5, SubmitWritten = false, EnterWritten = false };
        var service = Replier();
        var result = await HandOffAsync(service, ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        if (!foreign)
        {
            AssertWithdrew();
            Assert.Equal(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
            return;
        }
        Assert.DoesNotContain(console.Plans, p => Clears(p.Plan));
        Assert.Equal("foreign-draft", await result.ResumeHandoff!());
        Assert.DoesNotContain(console.Plans, p => Clears(p.Plan));
        console.Result = null;
        var next = await service.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
    }

    // #9003: a written chunk holding a dialog phrase ("Enter to confirm") is still the host's own words: the box is read
    // against what the sends provably wrote, not the whole plan, so it is taken out and offered again. A box holding the
    // phrase but not exactly those words is never pressed on, nor is one that showed the whole plan, more than was
    // written, and is put back to the written start before the resume (#9061 review zjFn), nor one that showed the written
    // start and one character more and is put back the same way (#9061 review t__).
    [Theory]
    [InlineData("own")]
    [InlineData("foreign")]
    [InlineData("whole-plan")]
    [InlineData("foreign-restored")]
    public async Task A_stopped_Claude_handoff_whose_written_chunk_holds_a_dialog_phrase_is_withdrawn_and_offered_again(string box)
    {
        var foreign = box != "own";
        await IdleClaudeLaneAsync();
        var frame = "journal envelope q1 Enter to confirm " + new string('x', 110);
        var injects = 0;
        console.OnInject = plan =>
        {
            if (Withdrawing(plan)) { console.Rows = ClaudeCleared(); return; }
            if (++injects == 1) { console.Rows = ClaudeIdle(frame[..100]); }
            else if (box is "foreign" or "foreign-restored") { console.Rows = ClaudeIdle(frame[..100] + "Z"); }
            else if (box == "whole-plan") { console.Rows = ClaudeIdle(frame); }
        };
        console.Result = plan => injects < 2 || Withdrawing(plan) ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 0, SubmitWritten = false, EnterWritten = false };

        var result = await HandOffAsync(Replier(), ClaudeId, frame);

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        if (foreign)
        {
            Assert.DoesNotContain(console.Plans, p => Clears(p.Plan));
            if (box is "whole-plan" or "foreign-restored") { console.Rows = ClaudeIdle(frame[..100]); }
            var resumed = await result.ResumeHandoff!();
            Assert.NotEqual(ReplyResult.ResumeCleared, resumed);
            if (box == "foreign-restored") { Assert.Equal("foreign-draft", resumed); }
            Assert.DoesNotContain(console.Plans, p => Clears(p.Plan));
            return;
        }
        AssertWithdrew();
        Assert.Equal(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
    }

    // #8624: the transcript moves while the take-back press's worker attaches, after its Proceed and before its keys. The
    // press's own fence stops the keys, and the handoff is settled as met by a moved transcript: no take-back is offered again.
    [Fact]
    public async Task A_stopped_lane_handoff_whose_transcript_moves_while_its_press_attaches_is_not_offered_again()
    {
        var frame = await IdleClaudeLaneAsync();
        var typed = "";
        console.OnInject = plan =>
        {
            if (Typed(plan) == "\u0005\u0015") { typed = ""; console.Rows = ClaudeIdle(); return; }
            typed += Typed(plan);
            console.Rows = ClaudeIdle(typed[..^10]);
            console.Attached = () => { console.Attached = null; Fixture.Append(claude, ClaudePrompt("something else")); };
        };
        var result = await HandOffAsync(Replier(), ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Null(result.ResumeHandoff);
        Assert.Contains(logged, l => l.Contains("withdraw transcript-advanced", StringComparison.Ordinal));
    }

    // #8623: the occupied mark of a stopped Codex handoff outlives a host restart for the same process (id and start time),
    // so the restarted host still refuses to type on the end of the words it could not take out; a mark kept for an
    // earlier process that had the same id is dropped, not obeyed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stopped_handoffs_occupied_mark_outlives_a_host_restart_for_the_same_process_only(bool sameProcess)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = CodexIdle();
        var marks = new MemoryMarks();
        if (sameProcess)
        {
            var frame = "journal envelope q1 " + new string('x', 110);
            var typed = "";
            console.OnInject = plan => { typed += Typed(plan); console.Rows = CodexIdle(typed[..^10]); };
            var before = Replier();
            before.UseMarks(marks);
            Assert.Equal(AnswerOutcome.Unconfirmed, (await HandOffAsync(before, CodexId, frame)).Outcome);
            Assert.Single(marks.Kept.Values);
        }
        else
        {
            marks.Save(new FragmentMark(CodexId, 400, Fixture.T0.AddHours(-3)));
        }
        console.OnInject = null;
        var plans = console.Plans.Count;
        var restarted = Replier();
        restarted.UseMarks(marks);
        var next = await restarted.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        if (sameProcess)
        {
            Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
            Assert.Equal(plans, console.Plans.Count);
            Assert.Single(marks.Kept.Values);
        }
        else
        {
            Assert.NotEqual(ReplyRefusal.Occupied, next.Refusal);
            Assert.Empty(marks.Kept);
        }
    }

    // #9132 review: the mark keeps the identity the handoff was fenced on, though discovery then loses the binding; read back,
    // it holds while the live start is unknown, and is dropped once the same id shows another start.
    [Fact]
    public async Task A_stopped_handoffs_mark_keeps_its_fenced_identity_and_is_dropped_only_for_a_confirmed_other_process()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = CodexIdle();
        var marks = new MemoryMarks();
        var fenced = source.ProcessOf(CodexId)!;
        var rebound = new Rebound(source);
        var frame = "journal envelope q1 " + new string('x', 110);
        var typed = "";
        console.OnInject = plan => { typed += Typed(plan); console.Rows = CodexIdle(typed[..^10]); rebound.Process = _ => null; };
        var before = Replier(over: rebound);
        before.UseMarks(marks);
        Assert.Equal(AnswerOutcome.Unconfirmed, (await HandOffAsync(before, CodexId, frame)).Outcome);
        Assert.Equal(fenced.StartedAt, Assert.Single(marks.Kept.Values).ProcessStarted);
        console.OnInject = null;
        rebound.Process = _ => fenced with { StartedAt = null };
        var restarted = Replier(over: rebound);
        restarted.UseMarks(marks);
        Assert.Equal(ReplyRefusal.Occupied, (await restarted.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer)).Refusal);
        Assert.Single(marks.Kept.Values);
        rebound.Process = null;
        Assert.Equal(ReplyRefusal.Occupied, (await restarted.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer)).Refusal);
        rebound.Process = _ => fenced with { StartedAt = fenced.StartedAt!.Value.AddSeconds(5) };
        // The fragment still shows, so the box refuses (#8801 calls that Occupied too), but no longer as the mark's.
        Assert.DoesNotContain("could not take back out", (await restarted.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer)).Reason);
        Assert.Empty(marks.Kept);
    }

    sealed class Rebound(ISessionSource inner) : ISessionSource
    {
        public Func<string, SessionProcess?>? Process;
        public SessionProcess? ProcessOf(string id) => Process is { } p ? p(id) : inner.ProcessOf(id);
        public long Revision => inner.Revision;
        public event EventHandler<SessionChange>? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
        public IReadOnlyList<Session> Snapshot() => inner.Snapshot();
        public SessionList List(string? cursor = null) => inner.List(cursor);
        public Session? Get(string id) => inner.Get(id);
        public Session? GetForDelivery(string id) => inner.GetForDelivery(id);
        public Session? GetForStop(string id) => inner.GetForStop(id);
        public (Session Budgeted, Session Unbudgeted)? GetForms(string id) => inner.GetForms(id);
        public SessionFiles? Files(string id) => inner.Files(id);
        public DiscoveryHeld? Held => inner.Held;
        public string? OtherHolder(string id, ISet<SessionProcess> console) => inner.OtherHolder(id, console);
        public SessionSubscription Subscribe() => inner.Subscribe();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => inner.RefreshAsync(cancellationToken);
        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // #9132 review: a Claude stopped handoff's mark also outlives a restart for the same process, and its fragment stays visible in the
    // unlabeled box, which an ordinary Claude reply would otherwise append to: the restarted host refuses it as occupied, typing nothing.
    [Fact]
    public async Task A_restarted_host_refuses_a_Claude_reply_onto_a_stopped_handoffs_fragment()
    {
        var frame = await IdleClaudeLaneAsync();
        var injects = 0;
        console.OnInject = plan => console.Rows = ClaudeIdle(frame[..(++injects == 1 ? 100 : 106)]);
        console.Result = plan => injects < 2 ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 5, SubmitWritten = false, EnterWritten = false };
        var marks = new MemoryMarks();
        var before = Replier();
        before.UseMarks(marks);
        var stopped = await HandOffAsync(before, ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, stopped.Outcome);
        Assert.Equal("foreign-draft", await stopped.ResumeHandoff!());
        Assert.Single(marks.Kept.Values);
        (console.OnInject, console.Result) = (null, null);
        var plans = console.Plans.Count;

        var restarted = Replier();
        restarted.UseMarks(marks);
        var next = await restarted.ReplyAsync(new ReplyRequest { Id = ClaudeId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);

        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
        Assert.Equal(plans, console.Plans.Count);
        Assert.Single(marks.Kept.Values);
    }

    // #9132 review: discovery rebinding the session while a reply reads the screen leaves the reply's process id stale; the reply is
    // refused as stale, and the mark kept for the newly bound process is neither dropped nor judged by the old id.
    [Fact]
    public async Task A_reply_whose_process_was_rebound_meanwhile_keeps_the_new_processes_mark()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = CodexIdle();
        var fenced = source.ProcessOf(CodexId)!;
        var newer = fenced with { Id = 401, StartedAt = fenced.StartedAt!.Value.AddHours(1) };
        f.Processes.Run(AgentKind.Codex, newer.Id, startedAt: newer.StartedAt);
        var marks = new MemoryMarks();
        marks.Save(new FragmentMark(CodexId, newer.Id, newer.StartedAt!.Value));
        var rebound = new Rebound(source);
        var service = Replier(over: rebound);
        service.UseMarks(marks);
        console.AfterRead = _ => { console.AfterRead = null; rebound.Process = _ => newer; };

        var next = await service.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);

        Assert.Equal(AnswerOutcome.Stale, next.Outcome);
        Assert.Empty(console.Plans);
        Assert.Single(marks.Kept.Values);
    }

    // Copilot review (#9132): discovery rebinding the session after the reply's stale check, as the mark is looked up, never
    // drops the newly bound process's mark: one process snapshot answers both, and a mark for another process is dropped only
    // once that process is confirmed gone (no longer listed with its start) or its id is reused.
    [Fact]
    public async Task A_rebind_after_the_stale_check_never_drops_a_live_processes_mark()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = CodexIdle();
        var fenced = source.ProcessOf(CodexId)!;
        var newer = fenced with { Id = 401, StartedAt = fenced.StartedAt!.Value.AddHours(1) };
        f.Processes.Run(AgentKind.Codex, newer.Id, startedAt: newer.StartedAt);
        var marks = new MemoryMarks();
        marks.Save(new FragmentMark(CodexId, newer.Id, newer.StartedAt!.Value));
        var rebound = new Rebound(source);
        var service = Replier(over: rebound);
        service.UseMarks(marks);
        var reads = 0;
        console.AfterRead = _ => { console.AfterRead = null; rebound.Process = _ => reads++ == 0 ? fenced : newer; };

        await service.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);

        Assert.Single(marks.Kept.Values);
    }

    // Copilot review (#9132): a mark outlives any age while its process lives, so a restart more than a week after the handoff still
    // refuses a reply onto the same process's fragment; a mark whose process is gone is dropped when the marks are read back.
    [Fact]
    public async Task A_restart_past_a_week_still_refuses_for_the_same_process_and_drops_a_gone_processes_mark()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = CodexIdle();
        var live = source.ProcessOf(CodexId)!;
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Fixture.T0);
        var dir = Path.Combine(Path.GetTempPath(), "marks-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new AgentBridge.Host.FragmentMarkStore(dir, _ => { });
            store.Save(new FragmentMark(CodexId, live.Id, live.StartedAt!.Value));
            store.Save(new FragmentMark("c0de0000-0000-4000-8000-0000000000ff", 402, Fixture.T0.AddHours(-2)));
            clock.Advance(TimeSpan.FromDays(8));
            console.Rows = CodexIdle("journal envelope q1 left");
            var restarted = Replier();
            restarted.UseMarks(new AgentBridge.Host.FragmentMarkStore(dir, _ => { }));
            var next = await restarted.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
            Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
            Assert.Equal([CodexId], new AgentBridge.Host.FragmentMarkStore(dir, _ => { }).All().Select(m => m.Session));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // #9670 review (Q24): Windows lists a runtime whose command line was not read as unidentified while the list stays Known, so a
    // restart then must not take the marked process for gone: its mark holds until it is recognised again and refuses the next reply.
    [Fact]
    public async Task A_restart_keeps_the_mark_of_a_process_listed_only_as_unidentified()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        var live = source.ProcessOf(CodexId)!;
        var listed = f.Processes.GetAgentProcesses(AgentKind.Codex).Single(p => p.Id == live.Id);
        var marks = new MemoryMarks();
        marks.Save(new FragmentMark(CodexId, live.Id, live.StartedAt!.Value));
        f.Processes.KnownWithUnidentified = true;
        f.Processes.Unidentify(AgentKind.Codex, live.Id);

        var restarted = Replier();
        restarted.UseMarks(marks);
        Assert.Single(marks.Kept.Values);

        f.Processes.Exit(AgentKind.Codex, live.Id);
        f.Processes.Run(AgentKind.Codex, live.Id, listed.CommandLine, listed.StartedAt);
        console.Rows = CodexIdle("journal envelope q1 left");
        var next = await restarted.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
        Assert.Empty(console.Plans);
    }

    // #8504 (c), CCR r4987534367: Codex shows a pasted burst only after buffering it, two to four seconds on (docs/host-replies.md),
    // so its box reading empty just after the stop is not yet proof: the paste that then shows stays marked, and no reply joins it.
    [Fact]
    public async Task A_stopped_Codex_lane_handoff_waits_out_paste_buffering_before_believing_an_empty_box()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = CodexIdle();
        var frame = "journal envelope q1 " + new string('x', 110);
        long? injected = null;
        console.OnInject = _ => injected ??= clock.GetTimestamp();
        console.AfterRead = _ =>
        {
            if (injected is { } at && clock.GetElapsedTime(at) > TimeSpan.FromSeconds(1)) { console.Rows = CodexIdle(frame[..100]); }
        };
        var service = Replier();
        var result = await service.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = frame,
            RequireIdle = true, RequireEmptyBox = true, StillCurrent = () => true, HandoffText = () => frame }, Peer);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains(logged, l => l.Contains("stopped typing a lane handoff", StringComparison.Ordinal) && l.Contains("withdraw composer-unverified", StringComparison.Ordinal));
        console.AfterRead = null;
        var next = await service.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
        // #8504: Codex's take-back presses the real Ctrl+U on the paste once it shows; nothing else is typed after it.
        Assert.Contains(console.Plans.Skip(1), p => p.Plan.Sends is [{ Submit: SubmitKey.Clear }]);
        Assert.All(console.Plans.Skip(1), p => Assert.True(p.Plan.Sends is [{ Text: "", Submit: SubmitKey.Clear }]));
    }

    // #10593 (Q40): a final Enter stopped after the paste showed hands over the typed rows; only the row before any send is the placeholder.
    [Fact]
    public async Task A_stopped_Codex_handoff_never_credits_the_last_typed_row_as_its_empty_placeholder()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = CodexIdle();
        const string frame = "journal envelope q1 harmless";
        console.OnInject = plan => console.Rows = Withdrawing(plan)
            ? [.. CodexIdle(frame)[..^1], CodexIdle()[^1]]
            : CodexIdle(frame);
        console.Result = plan => plan.Sends.Any(s => s.Submit == SubmitKey.Enter)
            ? new InjectionResult(InjectionStatus.NothingTyped, AgentBridge.Host.Delivery.Windows.WorkerInjector.ScreenChanged)
            : null;

        var result = await HandOffAsync(Replier(), CodexId, frame);

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Single(console.Plans, p => Clears(p.Plan));
        Assert.NotEqual(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
        Assert.DoesNotContain(logged, l => l.Contains("withdraw cleared", StringComparison.Ordinal));
    }

    // #10593 review (Copilot): the placeholder credits a clear only as the box's one row, with the caret on its first cell.
    [Theory]
    [InlineData("draft-row")]
    [InlineData("caret")]
    public async Task A_stopped_Codex_handoff_credits_its_placeholder_only_alone_and_under_the_caret(string mode)
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        console.Rows = CodexIdle();
        const string frame = "journal envelope q1 harmless";
        console.OnInject = plan =>
        {
            if (!Withdrawing(plan)) { console.Rows = CodexIdle(frame); return; }
            console.Rows = mode == "draft-row" ? [.. CodexIdle()[..5], "  half a thought", .. CodexIdle()[5..]] : CodexIdle();
            if (mode == "caret") { console.Cursor = new ScreenCell(5, 4); }
        };
        console.Result = plan => plan.Sends.Any(s => s.Submit == SubmitKey.Enter)
            ? new InjectionResult(InjectionStatus.NothingTyped, AgentBridge.Host.Delivery.Windows.WorkerInjector.ScreenChanged)
            : null;

        var result = await HandOffAsync(Replier(), CodexId, frame);

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.NotEqual(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
        Assert.DoesNotContain(logged, l => l.Contains("withdraw cleared", StringComparison.Ordinal));
    }

    sealed class MemoryMarks : IFragmentMarks
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, FragmentMark> Kept = new(StringComparer.Ordinal);
        public void Save(FragmentMark mark) => Kept[mark.Session] = mark;
        public void Drop(string session) => Kept.TryRemove(session, out _);
        public IReadOnlyList<FragmentMark> All() => [.. Kept.Values];
    }
}