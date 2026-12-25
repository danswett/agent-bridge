using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AgentReplyFlowTests
{
    // Typed-delivery contract (#8527): a stopped lane handoff takes back out only the words its sends provably wrote. A box
    // holding exactly those is cleared (Ctrl+E Ctrl+U) and reported cleared; one character more is not the host's, so the box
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
            if (Typed(plan) == "\u0005\u0015") { console.Rows = ClaudeIdle(); return; }
            console.Rows = ClaudeIdle(frame[..(++injects == 1 ? 100 : foreign ? 106 : 105)]);
        };
        console.Result = plan => injects < 2 || Typed(plan) == "\u0005\u0015" ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 5, SubmitWritten = false, EnterWritten = false };
        var service = Replier();
        var result = await HandOffAsync(service, ClaudeId, frame);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        if (!foreign)
        {
            Assert.Equal("\u0005\u0015", Typed(console.Plans[^1].Plan));
            Assert.Equal(ReplyResult.ResumeCleared, await result.ResumeHandoff!());
            return;
        }
        Assert.DoesNotContain(console.Plans, p => Typed(p.Plan) == "\u0005\u0015");
        Assert.Equal("foreign-draft", await result.ResumeHandoff!());
        Assert.DoesNotContain(console.Plans, p => Typed(p.Plan) == "\u0005\u0015");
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
            if (Typed(plan) == "\u0005\u0015") { console.Rows = ClaudeIdle(); return; }
            if (++injects == 1) { console.Rows = ClaudeIdle(frame[..100]); }
            else if (box is "foreign" or "foreign-restored") { console.Rows = ClaudeIdle(frame[..100] + "Z"); }
            else if (box == "whole-plan") { console.Rows = ClaudeIdle(frame); }
        };
        console.Result = plan => injects < 2 || Typed(plan) == "\u0005\u0015" ? null
            : new InjectionResult(InjectionStatus.Interrupted, "the chunk ended") { TextWritten = 0, SubmitWritten = false, EnterWritten = false };

        var result = await HandOffAsync(Replier(), ClaudeId, frame);

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        if (foreign)
        {
            Assert.DoesNotContain(console.Plans, p => Typed(p.Plan) == "\u0005\u0015");
            if (box is "whole-plan" or "foreign-restored") { console.Rows = ClaudeIdle(frame[..100]); }
            var resumed = await result.ResumeHandoff!();
            Assert.NotEqual(ReplyResult.ResumeCleared, resumed);
            if (box == "foreign-restored") { Assert.Equal("foreign-draft", resumed); }
            Assert.DoesNotContain(console.Plans, p => Typed(p.Plan) == "\u0005\u0015");
            return;
        }
        Assert.Equal("\u0005\u0015", Typed(console.Plans[^1].Plan));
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
        public int? Pid;
        public SessionProcess? ProcessOf(string id) => Process is { } p ? p(id) : inner.ProcessOf(id);
        public long Revision => inner.Revision;
        public event EventHandler<SessionChange>? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
        public IReadOnlyList<Session> Snapshot() => inner.Snapshot();
        public SessionList List(string? cursor = null) => inner.List(cursor);
        public Session? Get(string id) => inner.Get(id);
        public Session? GetForDelivery(string id) => inner.GetForDelivery(id) is { } s && Pid is { } p ? s with { ProcessId = p } : inner.GetForDelivery(id);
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
        var dir = Path.Combine(Path.GetTempPath(), "marks-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new AgentBridge.Host.FragmentMarkStore(dir, _ => { });
            store.Save(new FragmentMark(CodexId, live.Id, live.StartedAt!.Value));
            store.Save(new FragmentMark("c0de0000-0000-4000-8000-0000000000ff", 402, Fixture.T0.AddHours(-2)));
            // #9132 review: the store keeps no save time, so the files themselves are made a week and a day old.
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) { File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-8)); }
            console.Rows = CodexIdle("journal envelope q1 left");
            var restarted = Replier();
            restarted.UseMarks(new AgentBridge.Host.FragmentMarkStore(dir, _ => { }));
            var next = await restarted.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
            Assert.Equal(ReplyRefusal.Occupied, next.Refusal);
            // The mark's own refusal, not Codex's ordinary one for a box that holds words.
            Assert.Contains("could not take back out", next.Reason);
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
        Assert.Single(console.Plans);
    }

    // Copilot review (#9132): a session rebound to another process while the first still runs keeps both processes' marks; the box
    // of the second reading empty clears only its own, so a reply after discovery switches back is still refused onto the first's words.
    [Fact]
    public async Task Clearing_a_rebound_processes_mark_keeps_the_first_processes_mark()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        var fenced = source.ProcessOf(CodexId)!;
        var newer = fenced with { Id = 401, StartedAt = fenced.StartedAt!.Value.AddHours(1) };
        f.Processes.Run(AgentKind.Codex, newer.Id, startedAt: newer.StartedAt);
        var marks = new MemoryMarks();
        marks.Save(new FragmentMark(CodexId, fenced.Id, fenced.StartedAt!.Value));
        marks.Save(new FragmentMark(CodexId, newer.Id, newer.StartedAt!.Value));
        var rebound = new Rebound(source) { Process = _ => newer, Pid = newer.Id };
        var service = Replier(over: rebound);
        service.UseMarks(marks);
        console.Rows = CodexIdle();

        await service.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Equal(fenced.Id, Assert.Single(marks.Kept.Values).ProcessId);

        (rebound.Process, rebound.Pid) = (null, null);
        console.Rows = CodexIdle("journal envelope q1 left");
        var back = await service.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Contains("could not take back out", back.Reason);
    }

    // Copilot review (#9132): after a restart a marked Codex box that reads empty once may still be buffering the stopped handoff's
    // paste; the mark holds until the box has stayed empty past Codex's paste settle, so a paste that then shows is never typed after.
    [Fact]
    public async Task A_marked_Codex_box_read_empty_once_is_not_cleared_before_its_paste_settles()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        var live = source.ProcessOf(CodexId)!;
        var marks = new MemoryMarks();
        marks.Save(new FragmentMark(CodexId, live.Id, live.StartedAt!.Value));
        var service = Replier();
        service.UseMarks(marks);
        console.Rows = CodexIdle();
        console.AfterRead = _ => { console.AfterRead = null; console.Rows = CodexIdle("journal envelope q1 left"); };

        var next = await service.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);

        Assert.Contains("could not take back out", next.Reason);
        Assert.Empty(console.Plans);
        Assert.Single(marks.Kept.Values);
    }

    // Copilot review (#9536): discovery rebinding the session during the settle's last screen read leaves the box read the old
    // process's: the reply is refused as stale and the mark kept, never cleared and typed into the old process.
    [Fact]
    public async Task A_rebind_during_the_last_settle_read_is_stale_and_keeps_the_mark()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        var live = source.ProcessOf(CodexId)!;
        var newer = live with { Id = 401, StartedAt = live.StartedAt!.Value.AddHours(1) };
        f.Processes.Run(AgentKind.Codex, newer.Id, startedAt: newer.StartedAt);
        console.Rows = CodexIdle();
        var reads = 0;
        var control = new MemoryMarks();
        control.Save(new FragmentMark(CodexId, live.Id, live.StartedAt!.Value));
        // Reads until the mark is cleared: the last one is the settle's last.
        console.AfterRead = _ => { if (!control.Kept.IsEmpty) { reads++; } };
        var first = Replier();
        first.UseMarks(control);
        await first.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);
        Assert.Empty(control.Kept);
        var settled = reads;
        var plans = console.Plans.Count;

        var marks = new MemoryMarks();
        marks.Save(new FragmentMark(CodexId, live.Id, live.StartedAt!.Value));
        var rebound = new Rebound(source);
        var service = Replier(over: rebound);
        service.UseMarks(marks);
        console.Rows = CodexIdle();
        reads = 0;
        console.AfterRead = _ => { if (++reads == settled) { rebound.Process = _ => newer; } };

        var next = await service.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);

        Assert.Equal(AnswerOutcome.Stale, next.Outcome);
        Assert.Equal(plans, console.Plans.Count);
        Assert.Equal(live.Id, Assert.Single(marks.Kept.Values).ProcessId);
    }

    // Copilot review (#9536): agent-ha-bridge starting during a marked Codex box's paste settle keeps the reply out (G5, read-only): it is
    // refused before the mark is cleared or anything is typed.
    [Fact]
    public async Task Agent_ha_bridge_starting_during_the_paste_settle_refuses_the_reply_and_keeps_the_mark()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        var live = source.ProcessOf(CodexId)!;
        var marks = new MemoryMarks();
        marks.Save(new FragmentMark(CodexId, live.Id, live.StartedAt!.Value));
        var service = Replier();
        service.UseMarks(marks);
        console.Rows = CodexIdle();
        console.AfterRead = _ => probe.Running = "agent-ha-bridge is running";
        try
        {
            var next = await service.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message" }, Peer);

            Assert.Equal(AnswerOutcome.Refused, next.Outcome);
            Assert.Contains("agent-ha-bridge is running", next.Reason);
            Assert.Empty(console.Plans);
            Assert.Single(marks.Kept.Values);
        }
        finally { probe.Running = null; }
    }

    // Copilot review (#9536): a lane's screen evidence lasts 3 s and the settle waits longer; the fence is refreshed before it is
    // checked again, so a box that stayed empty is cleared and the reply typed, not refused stale on every retry.
    [Fact]
    public async Task A_lane_fence_expiring_during_the_paste_settle_is_refreshed_before_the_mark_is_cleared()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "end_turn", Claude.Text("Done.")));
        await source.RefreshAsync();
        var live = source.ProcessOf(CodexId)!;
        var marks = new MemoryMarks();
        marks.Save(new FragmentMark(CodexId, live.Id, live.StartedAt!.Value));
        var service = Replier();
        service.UseMarks(marks);
        console.Rows = CodexIdle();
        // The agent records the reply, so the fenced send leaves no mark of its own (main's #8812 MarkLeft); only the old mark is judged.
        console.OnInject = plan => Fixture.Append(rollout, CodexPrompt(Typed(plan)));
        var seen = clock.GetTimestamp();

        var next = await service.ReplyAsync(new ReplyRequest { Id = CodexId, Request = Guid.NewGuid().ToString(), Text = "the next message",
            StillCurrent = () => clock.GetElapsedTime(seen) < TimeSpan.FromSeconds(3),
            RefreshStillCurrent = () => { seen = clock.GetTimestamp(); return Task.CompletedTask; } }, Peer);

        Assert.NotEqual(AnswerOutcome.Stale, next.Outcome);
        Assert.Empty(marks.Kept);
        Assert.Single(console.Plans);
    }

    sealed class MemoryMarks : IFragmentMarks
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int), FragmentMark> Kept = new();
        public void Save(FragmentMark mark) => Kept[(mark.Session, mark.ProcessId)] = mark;
        public void Drop(string session, int processId) => Kept.TryRemove((session, processId), out _);
        public IReadOnlyList<FragmentMark> All() => [.. Kept.Values];
    }
}