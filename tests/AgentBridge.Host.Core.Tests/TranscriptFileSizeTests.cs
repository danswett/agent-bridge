using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Discovery;
using AgentBridge.Protocol;
using Xunit;

public class TranscriptFileSizeTests
{
    [Theory]
    [InlineData(0L)]
    [InlineData(52_428_801L)]
    public void Transcript_size_comes_from_metadata_even_when_content_cannot_be_opened(long bytes)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "synthetic.jsonl");
        using var locked = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        locked.SetLength(bytes);
        locked.Flush();

        Assert.Equal(((long?)bytes, (string?)null), TranscriptFileSize.Read(path));
    }

    [Theory]
    [InlineData(null, "path-unavailable")]
    [InlineData("missing.jsonl", "not-found")]
    [InlineData("\0", "invalid-path")]
    public void An_unavailable_transcript_has_a_reason_instead_of_a_guessed_size(string? path, string reason)
    {
        using var f = new Fixture();
        if (path == "missing.jsonl") { path = Path.Combine(f.Root, path); }
        Assert.Equal(((long?)null, reason), TranscriptFileSize.Read(path));
    }

    [Theory]
    [InlineData(AgentKind.Copilot)]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    public void Transcript_metadata_tracks_partial_bytes_shrink_and_disappearance_for_its_session(AgentKind agent)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "synthetic.jsonl");
        File.WriteAllText(path, "unfinished");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        var discovered = new DiscoveredSession("session-one", agent, path, null, 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time, hostId: "host-one");
        var first = tracker.Update(discovered);
        Assert.Equal(10, first.TranscriptBytes);
        Assert.Equal("session-one", first.Id);
        Assert.Equal(new TranscriptObservation(f.Time.GetUtcNow(), "file-size", "host-one"), first.TranscriptObservation);
        f.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Same(first, tracker.Update(discovered));

        File.WriteAllText(path, "x");
        var smaller = tracker.Update(discovered);
        Assert.Equal(1, smaller.TranscriptBytes);
        Assert.Equal(f.Time.GetUtcNow(), smaller.TranscriptObservation!.ObservedAt);
        File.AppendAllText(path, "unparsed");
        // Growth alone under TranscriptStep shows nothing new (#7703 P14).
        var quiet = tracker.Update(discovered);
        Assert.Equal((1L, smaller.UpdatedAt, smaller.TranscriptObservation), (quiet.TranscriptBytes!.Value, quiet.UpdatedAt, quiet.TranscriptObservation));
        File.Delete(path);
        var missing = tracker.Update(discovered);
        Assert.Null(missing.TranscriptBytes);
        Assert.Equal("not-found", missing.TranscriptBytesUnavailable);
        var noPath = tracker.Update(discovered with { TranscriptPath = null });
        Assert.Equal("path-unavailable", noPath.TranscriptBytesUnavailable);
    }

    [Fact]
    public void A_size_change_alone_is_shown_only_past_the_step_and_any_shown_change_carries_the_exact_size()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "synthetic.jsonl");
        File.WriteAllText(path, "unfinished");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        var discovered = new DiscoveredSession("session-one", AgentKind.Copilot, path, null, 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time, hostId: "host-one");
        var first = tracker.Update(discovered);

        using (var grow = new FileStream(path, FileMode.Open, FileAccess.Write)) { grow.SetLength(10 + SessionTracker.TranscriptStep - 1); }
        f.Time.Advance(TimeSpan.FromSeconds(1));
        var quiet = tracker.Update(discovered);
        Assert.Equal((first.TranscriptBytes, first.UpdatedAt, first.TranscriptObservation), (quiet.TranscriptBytes, quiet.UpdatedAt, quiet.TranscriptObservation));

        // Something shown (the process here) carries the size as it is now.
        var shown = tracker.Update(discovered with { ProcessId = 101 });
        Assert.Equal(10 + SessionTracker.TranscriptStep - 1, shown.TranscriptBytes);
        Assert.Equal(f.Time.GetUtcNow(), shown.TranscriptObservation!.ObservedAt);

        using (var grow = new FileStream(path, FileMode.Open, FileAccess.Write)) { grow.SetLength(10 + 2 * SessionTracker.TranscriptStep - 1); }
        Assert.Equal(10 + 2 * SessionTracker.TranscriptStep - 1, tracker.Update(discovered with { ProcessId = 101 }).TranscriptBytes);
    }

    // Q8's read of #8458 (P1-1): the stuck-turn watch's reading is how far a successful pass parsed, served with that pass's session. A pass
    // whose stat sees an appended working event but whose content read fails is no reading at all, so an old idle is never acted on; a
    // trailing line not yet finished is not consumed, so the transcript reads as grown.
    [Fact]
    public async Task A_turn_reading_is_the_consumed_position_of_a_successful_pass_never_a_stat_taken_before_a_failed_read()
    {
        using var f = new Fixture();
        const string id = "77777777-7777-4777-8777-777777777777";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time, hostId: "host-one");
        await source.RefreshAsync();

        var idle = source.TurnReading(id);
        Assert.NotNull(idle);
        Assert.Equal(SessionStatus.Idle, idle.Value.Session.Status);
        Assert.Equal(new FileInfo(path).Length, idle.Value.Consumed);
        Assert.Equal(path, idle.Value.Transcript);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(bytes[^idle.Value.Anchor!.Length..], idle.Value.Anchor);
        Assert.NotEmpty(idle.Value.Anchor);

        Fixture.Append(path, Copilot.TurnStart(4));
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            f.Time.Advance(TimeSpan.FromSeconds(1));
            await source.RefreshAsync();
            Assert.Null(source.TurnReading(id));
        }

        f.Time.Advance(TimeSpan.FromSeconds(1));
        await source.RefreshAsync();
        var working = source.TurnReading(id);
        Assert.NotNull(working);
        Assert.Equal(SessionStatus.Working, working.Value.Session.Status);
        Assert.Equal(new FileInfo(path).Length, working.Value.Consumed);

        File.AppendAllText(path, "{\"type\":\"assistant.turn_end\"");
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await source.RefreshAsync();
        var partial = source.TurnReading(id);
        Assert.NotNull(partial);
        Assert.True(partial.Value.Consumed < new FileInfo(path).Length);
    }

    // #10267 S7Rs: a line the parser could not use, or a tail that skipped content, is no clean read either: only a whole committed reading.
    [Fact]
    public async Task A_malformed_line_makes_the_read_snapshot_unread()
    {
        using var f = new Fixture();
        const string id = "6f6f6f6f-6f6f-46f6-86f6-6f6f6f6f6f6f";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time, hostId: "host-one");
        await source.RefreshAsync();
        Assert.True(Assert.Single(source.ReadSnapshot()).Read);
        Fixture.Append(path, "{\"type\":\"assistant.turn_start\",\"data\":{");
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await source.RefreshAsync();
        var (session, read) = Assert.Single(source.ReadSnapshot());
        Assert.Equal(SessionStatus.Idle, session.Status);
        Assert.False(read);
    }

    // #10267 Q35: a trailing line not yet finished (a turn starting) is not consumed, so the old Idle is no evidence: unread until the pass
    // consumes the transcript to its end, then read as it is.
    [Fact]
    public async Task A_trailing_unfinished_line_makes_the_read_snapshot_unread()
    {
        using var f = new Fixture();
        const string id = "6e6e6e6e-6e6e-46e6-86e6-6e6e6e6e6e6e";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time, hostId: "host-one");
        await source.RefreshAsync();
        Assert.True(Assert.Single(source.ReadSnapshot()).Read);
        var start = Copilot.TurnStart(4);
        File.AppendAllText(path, start[..^1]);
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await source.RefreshAsync();
        var (session, read) = Assert.Single(source.ReadSnapshot());
        Assert.Equal(SessionStatus.Idle, session.Status);
        Assert.False(read);
        File.AppendAllText(path, start[^1..] + "\n");
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await source.RefreshAsync();
        (session, read) = Assert.Single(source.ReadSnapshot());
        Assert.Equal((SessionStatus.Working, true), (session.Status, read));
    }

    // #10267 Q35: a snapshot taken while a pass is in flight (stop-safety generation unset) is no evidence either, even with the file
    // unchanged: the pass may be committing a turn that started.
    [Fact]
    public async Task A_read_snapshot_taken_mid_pass_is_unread()
    {
        using var f = new Fixture();
        const string id = "6f6f6f6f-6f6f-46f6-86f6-6f6f6f6f6f6f";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time, hostId: "host-one");
        await source.RefreshAsync();
        Assert.True(Assert.Single(source.ReadSnapshot()).Read);
        bool? midPass = null;
        f.Processes.Queried = _ => midPass ??= Assert.Single(source.ReadSnapshot()).Read;
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await source.RefreshAsync();
        Assert.False(midPass);
        Assert.True(Assert.Single(source.ReadSnapshot()).Read);
    }

    // #8458 HsmcQ: the reading's session is the committed, unbudgeted one the stop checks read (GetForStop), never the listed form, whose
    // budget can drop every sub-agent (escaped text) while a running task agent counts in no background.
    [Fact]
    public async Task A_turn_reading_is_the_committed_full_session_not_the_budgeted_list_form()
    {
        using var f = new Fixture();
        const string id = "7a7a7a7a-7a7a-47a7-87a7-7a7a7a7a7a7a";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.ToolStart("c1", "task", new { }, 3),
            Copilot.SubagentStarted("c1", "a1", 4, mode: "sync"));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time, hostId: "host-one");
        await source.RefreshAsync();

        var reading = source.TurnReading(id);
        Assert.NotNull(reading);
        Assert.Null(source.Snapshot().Single(s => s.Id == id).Activity.History);
        Assert.NotNull(reading.Value.Session.Activity.History);
        Assert.Equal(source.GetForStop(id), reading.Value.Session);
        Assert.Contains(reading.Value.Session.Subagents ?? [], a => !a.Finished);
    }

    // Q8 at dfb20a52 and Q17 at f04588e9 (P1s on #8458): a transcript emptied or replaced resets the parser, which dates nothing, while the
    // status keeps its old idle time. No consumed length is given, even when that read fails after parsing and the next pass finds it
    // unchanged, until the new transcript itself dates the status.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_reset_transcript_gives_no_consumed_length_until_it_dates_the_status_itself(bool readFails)
    {
        using var f = new Fixture();
        const string id = "66666666-6666-4666-8666-666666666666";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        tracker.Update(discovered);
        Assert.NotNull(tracker.TranscriptConsumed);
        File.WriteAllText(path, readFails ? "{\"type\":\"session.info\"}\n" : "");
        tracker.Tail!.AfterParse = readFails ? () => throw new IOException("anchor read failed") : null;
        tracker.Update(discovered);
        Assert.Null(tracker.TranscriptConsumed);
        tracker.Tail.AfterParse = null;
        tracker.Update(discovered);
        Assert.Null(tracker.TranscriptConsumed);
        Fixture.Append(path, Copilot.TurnStart(5), Copilot.TurnEnd(6));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((SessionStatus.Idle, new FileInfo(path).Length), (tracker.Update(discovered).Status, tracker.TranscriptConsumed));
    }

    // #8458 HmNUq: a reset with dated turns whose anchor read fails publishes, next unchanged pass, the new transcript's anchor.
    [Fact]
    public void A_reset_whose_anchor_read_failed_publishes_the_new_transcripts_anchor()
    {
        using var f = new Fixture();
        const string id = "68686868-6868-4686-8686-686868686868";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        tracker.Update(discovered);
        File.WriteAllText(path, "");
        Fixture.Append(path, Copilot.User("again, longer", 7), Copilot.TurnStart(8), Copilot.TurnEnd(9));
        tracker.Tail!.AfterParse = () => throw new IOException("anchor read failed");
        tracker.Update(discovered);
        tracker.Tail.AfterParse = null;
        tracker.Update(discovered);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(bytes[^tracker.TranscriptAnchor!.Length..], tracker.TranscriptAnchor);
        Assert.NotEmpty(tracker.TranscriptAnchor);
    }

    // #8458 Hn7dK: a reset whose anchor read failed, then a same-size rewrite before the next pass, is parsed again, never paired with the
    // replacement's anchor while it keeps the first parse's Idle.
    [Fact]
    public void A_same_size_rewrite_after_an_anchorless_reset_is_parsed_again()
    {
        using var f = new Fixture();
        const string id = "69696969-6969-4696-8696-696969696969";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        tracker.Update(discovered);
        string[] idle = [Copilot.User("again", 7), Copilot.TurnStart(8), Copilot.TurnEnd(9)];
        File.WriteAllText(path, "");
        Fixture.Append(path, idle);
        tracker.Tail!.AfterParse = () => throw new IOException("anchor read failed");
        tracker.Update(discovered);
        tracker.Tail.AfterParse = null;
        var working = new[] { Copilot.User("again" + new string('x', idle[2].Length + 1), 7), Copilot.TurnStart(8) };
        File.WriteAllText(path, "");
        Fixture.Append(path, working);
        Assert.Equal(new FileInfo(path).Length, idle.Sum(l => l.Length + 1));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SessionStatus.Working, tracker.Update(discovered).Status);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(bytes[^tracker.TranscriptAnchor!.Length..], tracker.TranscriptAnchor);
    }

    // #8458 Q24 P1 at 372d9f8e: a read that parsed and then lost its anchor forces a replay next pass; one that resets the parser and
    // then fails must not publish the reset default Idle (the live stuck-turn cancel reads the snapshot), and the replay is tried again.
    [Fact]
    public void A_forced_replay_that_fails_keeps_the_running_turn_and_is_tried_again()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var f = new Fixture();
        const string id = "6a6a6a6a-6a6a-46a6-86a6-6a6a6a6a6a6a";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        tracker.Update(discovered);
        File.WriteAllText(path, "");
        Fixture.Append(path, Copilot.User("again", 7), Copilot.TurnStart(8));
        tracker.Tail!.AfterParse = () => throw new IOException("anchor read failed");
        Assert.Equal(SessionStatus.Working, tracker.Update(discovered).Status);
        tracker.Tail.AfterParse = null;
        var length = new FileInfo(path).Length;
        using (var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            // The replay forced by the missing anchor resets the parser, then cannot read the transcript.
            held.Lock(0, length);
            f.Time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(SessionStatus.Working, tracker.Update(discovered).Status);
            Assert.Equal(SessionStatus.Working, tracker.Update(discovered).Status);
            held.Unlock(0, length);
        }
        Assert.Equal(SessionStatus.Working, tracker.Update(discovered).Status);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(bytes[^tracker.TranscriptAnchor!.Length..], tracker.TranscriptAnchor);
    }

    // #8458 Q33 P1 at a68f9032: a replay that parses a new running turn and then fails must not show the last build's Idle (the
    // idle end, a fleet stop and the stuck-turn cancel all trust it).
    [Fact]
    public void A_failed_replay_that_parsed_a_running_turn_is_not_shown_idle()
    {
        using var f = new Fixture();
        const string id = "6b6b6b6b-6b6b-46b6-86b6-6b6b6b6b6b6b";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        Assert.Equal(SessionStatus.Idle, tracker.Update(discovered).Status);
        File.WriteAllText(path, "");
        Fixture.Append(path, Copilot.User("again", 7), Copilot.TurnStart(8));
        tracker.Tail!.BeforeReplayEnd = () => throw new IOException("replay failed");
        Assert.Equal(SessionStatus.Working, tracker.Update(discovered).Status);
        Assert.False(tracker.TranscriptRead);
        tracker.Tail.BeforeReplayEnd = null;
        Assert.Equal(SessionStatus.Working, tracker.Update(discovered).Status);
        Assert.True(tracker.TranscriptRead);
    }

    // #10267 P1 at 5305538e: a failed replay that parsed a question after the turn's end (raw Idle, effective Waiting) must show it, and a
    // later replay that fails before reaching it must not drop it again: only a replay that parses through replaces it.
    [Fact]
    public void A_failed_replay_that_parsed_a_question_keeps_it_until_a_replay_parses_through()
    {
        using var f = new Fixture();
        const string id = "6d6d6d6d-6d6d-46d6-86d6-6d6d6d6d6d6d";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        Assert.Equal(SessionStatus.Idle, tracker.Update(discovered).Status);
        File.WriteAllText(path, "");
        Fixture.Append(path, Copilot.User("again", 7), Copilot.TurnStart(8), Copilot.TurnEnd(9), Copilot.Permission("r1", "c1", Copilot.Prompts["commands"], 10));
        tracker.Tail!.BeforeReplayEnd = () => throw new IOException("replay failed");
        var failed = tracker.Update(discovered);
        Assert.Equal(SessionStatus.Waiting, failed.Status);
        Assert.NotNull(failed.Question);
        File.WriteAllText(path, "");
        Fixture.Append(path, Copilot.User("again", 7), Copilot.TurnStart(8), Copilot.TurnEnd(9));
        var again = tracker.Update(discovered);
        Assert.Equal(SessionStatus.Waiting, again.Status);
        Assert.NotNull(again.Question);
        tracker.Tail.BeforeReplayEnd = null;
        Assert.Equal(SessionStatus.Idle, tracker.Update(discovered).Status);
        Assert.True(tracker.TranscriptRead);
    }

    // #10017 CCR: a failed replay whose partial parse is shown takes its turn's status too, so a form set aside shows the running turn, not
    // the last build's Idle.
    [Fact]
    public void A_failed_replay_that_parsed_a_form_mid_turn_keeps_that_turn_running()
    {
        using var f = new Fixture();
        const string id = "6f6f6f6f-6f6f-46f6-86f6-6f6f6f6f6f6f";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        Assert.Equal(SessionStatus.Idle, tracker.Update(discovered).Status);
        File.WriteAllText(path, "");
        Fixture.Append(path, Copilot.User("again", 7), Copilot.TurnStart(8), Copilot.ToolStart("q1", "ask_user", new { message = "Which?" }, 9));
        tracker.Tail!.BeforeReplayEnd = () => throw new IOException("replay failed");
        var failed = tracker.Update(discovered);
        Assert.Equal((SessionStatus.Waiting, "q1"), (failed.Status, failed.Question?.Id));
        Assert.False(tracker.TranscriptRead);
        Assert.Equal(SessionStatus.Working, tracker.TurnStatus);
    }

    // #10017 CCR: a failed replay that stopped after an old form and its turn's end, before the turn now running, is no evidence of an Idle:
    // the turn stays Working, so a keeper's close does not show the running session Idle.
    [Fact]
    public void A_failed_replay_that_stopped_at_an_old_form_keeps_the_running_turn()
    {
        using var f = new Fixture();
        const string id = "6f6f6f6f-6f6f-46f6-86f6-6f6f6f6f6f71";
        var path = f.CopilotSession(id, 100);
        string[] prefix = [Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.ToolStart("q1", "ask_user", new { message = "Which?" }, 3), Copilot.TurnEnd(4)];
        Fixture.Append(path, [.. prefix, Copilot.ToolDone("q1", 5), Copilot.User("next", 6), Copilot.TurnStart(7)]);
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        var built = tracker.Update(discovered);
        Assert.Equal((SessionStatus.Working, null), (built.Status, built.Question?.Id));
        File.WriteAllText(path, "");
        Fixture.Append(path, prefix);
        tracker.Tail!.BeforeReplayEnd = () => throw new IOException("replay failed");
        var failed = tracker.Update(discovered);
        Assert.Equal((SessionStatus.Waiting, "q1"), (failed.Status, failed.Question?.Id));
        Assert.False(tracker.TranscriptRead);
        Assert.Equal(SessionStatus.Working, tracker.TurnStatus);
    }

    // #10017 CCR: a failed replay that keeps the last build's form keeps what is beside it, so a keeper's close still lists a delegate's
    // pending approval.
    [Fact]
    public void A_failed_replay_that_keeps_the_last_form_keeps_what_is_beside_it()
    {
        using var f = new Fixture();
        const string id = "6f6f6f6f-6f6f-46f6-86f6-6f6f6f6f6f70";
        var path = f.CopilotSession(id, 100);
        string[] start = [Copilot.User("delegate it", 1), Copilot.TurnStart(1), Copilot.Assistant("", 1, tools: ["t1"]),
            Copilot.ToolStart("t1", "task", new { name = "helper", description = "Help out", mode = "background", prompt = "Do the thing" }, 1),
            Copilot.SubagentStarted("t1", "a1", 1), Copilot.ToolDone("t1", 1), Copilot.User("Do the thing", 1, "a1"), Copilot.TurnStart(1, "a1"),
            Copilot.Assistant("Started it.", 2), Copilot.TurnEnd(2), Copilot.User("ask me", 10)];
        Fixture.Append(path, [.. start, Copilot.ToolStart("own", "ask_user", new { message = "Which?" }, 10),
            Copilot.ToolStart("c9", "powershell", new { command = "gh pr checks" }, 11, "a1"), Copilot.Permission("r1", "c9", Copilot.Prompts["commands"], 11)]);
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        Assert.Equal("own", tracker.Update(discovered).Question?.Id);
        Assert.Equal("a1", tracker.BesideForm?.Agent);
        File.WriteAllText(path, "");
        Fixture.Append(path, start);
        tracker.Tail!.BeforeReplayEnd = () => throw new IOException("replay failed");
        Assert.Equal("own", tracker.Update(discovered).Question?.Id);
        Assert.False(tracker.TranscriptRead);
        Assert.Equal("a1", tracker.BesideForm?.Agent);
    }

    // #10267 P1 at 5305538e, the hook path: a Claude working hook newer than the transcript, seen while a replay keeps failing, is shown.
    [Fact]
    public void A_working_hook_during_a_failed_replay_is_shown()
    {
        using var f = new Fixture();
        const string id = "6e6e6e6e-6e6e-46e6-86e6-6e6e6e6e6e6e";
        var t = f.ClaudeTranscript(id);
        f.Processes.Run(AgentKind.Claude, 900);
        Fixture.Append(t, Claude.User("go", 1), Claude.Assistant(2, "end_turn"));
        var discovered = new DiscoveredSession(id, AgentKind.Claude, t, Path.GetDirectoryName(t), 900);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        Assert.Equal(SessionStatus.Idle, tracker.Update(discovered).Status);
        File.WriteAllText(t, "");
        Fixture.Append(t, Claude.User("again", 5), Claude.Assistant(6, "end_turn"));
        tracker.Tail!.BeforeReplayEnd = () => throw new IOException("replay failed");
        var hooked = discovered with { Registration = new(id, 900, t, null, null, "working", Fixture.T0.AddMinutes(5), null, null, false, t + ".json", null) };
        Assert.Equal(SessionStatus.Working, tracker.Update(hooked).Status);
        Assert.False(tracker.TranscriptRead);
    }

    // #10267 Q33 R5 P1: a failed replay that parsed a Claude background shell after the turn's end must still show it (the idle end and a
    // fleet stop recheck the snapshot before ending the session).
    [Fact]
    public void A_failed_replay_that_parsed_a_Claude_background_shell_shows_it()
    {
        using var f = new Fixture();
        const string id = "6c6c6c6c-6c6c-46c6-86c6-6c6c6c6c6c6c";
        var t = f.ClaudeTranscript(id);
        f.ClaudeRegistration(id, 900, t);
        f.Processes.Run(AgentKind.Claude, 900);
        Fixture.Append(t, Claude.User("go", 1), Claude.Assistant(2, "end_turn"));
        var discovered = new DiscoveredSession(id, AgentKind.Claude, t, Path.GetDirectoryName(t), 900);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        Assert.Equal(SessionStatus.Idle, tracker.Update(discovered).Status);
        File.WriteAllText(t, "");
        var started = System.Text.Json.Nodes.JsonNode.Parse(Claude.ToolResult("bash1", 7))!.AsObject();
        started["toolUseResult"] = new System.Text.Json.Nodes.JsonObject { ["backgroundTaskId"] = "bg1" };
        Fixture.Append(t, Claude.User("again", 5),
            Claude.Assistant(6, "tool_use", Claude.ToolUse("bash1", "Bash", new System.Text.Json.Nodes.JsonObject { ["command"] = "sleep 99999", ["run_in_background"] = true })),
            started.ToJsonString(), Claude.Assistant(8, "end_turn"));
        tracker.Tail!.BeforeReplayEnd = () => throw new IOException("replay failed");
        Assert.Equal(new Background { Shells = 1 }, tracker.Update(discovered).Activity.Background);
        Assert.False(tracker.TranscriptRead);
        tracker.Tail.BeforeReplayEnd = null;
        Assert.Equal(new Background { Shells = 1 }, tracker.Update(discovered).Activity.Background);
        Assert.True(tracker.TranscriptRead);
    }

    // #8458 Hp5Kx: a malformed line after a dated Idle may have been a turn start, a tool or a question: no consumed length (no recovery
    // reading), even once a later event dates the status (Hsma8 below).
    [Fact]
    public void A_malformed_line_after_a_dated_idle_gives_no_reading_even_once_a_later_event_dates_the_status()
    {
        using var f = new Fixture();
        const string id = "6a6a6a6a-6a6a-46a6-86a6-6a6a6a6a6a6a";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        Assert.Equal(SessionStatus.Idle, tracker.Update(discovered).Status);
        Assert.NotNull(tracker.TranscriptConsumed);
        Fixture.Append(path, "{\"type\":\"assistant.turn_start\",\"data\":{");
        f.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SessionStatus.Idle, tracker.Update(discovered).Status);
        Assert.True(tracker.TranscriptComplete);
        Assert.Null(tracker.TranscriptConsumed);
        f.Time.Advance(TimeSpan.FromSeconds(1));
        tracker.Update(discovered);
        Assert.Null(tracker.TranscriptConsumed);
        Fixture.Append(path, Copilot.TurnStart(5));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((SessionStatus.Working, (long?)null), (tracker.Update(discovered).Status, tracker.TranscriptConsumed));
    }

    // #8458 Hsma8: a later dated status change does not bring back work a malformed line lost. A malformed subagent.started, then the task
    // call's completion and the turn's end, dates an Idle that never saw the running agent: no reading until the transcript is read anew.
    [Fact]
    public void A_malformed_subagent_start_gives_no_reading_after_a_later_dated_idle_until_a_reset()
    {
        using var f = new Fixture();
        const string id = "6b6b6b6b-6b6b-46b6-86b6-6b6b6b6b6b6b";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        tracker.Update(discovered);
        var started = Copilot.SubagentStarted("c1", "a1", 6);
        Fixture.Append(path, Copilot.User("more", 4), Copilot.TurnStart(5), started[..^1], Copilot.ToolDone("c1", 7), Copilot.TurnEnd(8));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SessionStatus.Idle, tracker.Update(discovered).Status);
        Assert.Null(tracker.TranscriptConsumed);
        File.WriteAllText(path, "");
        Fixture.Append(path, Copilot.User("again", 9), Copilot.TurnStart(10), Copilot.TurnEnd(11));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        tracker.Update(discovered);
        Assert.Equal(new FileInfo(path).Length, tracker.TranscriptConsumed);
    }

    // #10267 M54K: a well-formed subagent.started with neither agentId nor toolCallId cannot be followed, so a dated Idle after it is no reading.
    [Fact]
    public void A_subagent_start_with_no_identity_gives_no_reading()
    {
        using var f = new Fixture();
        const string id = "6b6b6b6c-6b6b-46b6-86b6-6b6b6b6b6b6b";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        tracker.Update(discovered);
        var started = System.Text.Json.Nodes.JsonNode.Parse(Copilot.SubagentStarted("c1", "a1", 6))!.AsObject();
        started.Remove("agentId");
        started["data"]!.AsObject().Remove("toolCallId");
        Fixture.Append(path, Copilot.User("more", 4), Copilot.TurnStart(5), started.ToJsonString(), Copilot.TurnEnd(8));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SessionStatus.Idle, tracker.Update(discovered).Status);
        Assert.Null(tracker.TranscriptConsumed);
    }

    // #10267 thread at SessionState.cs:180: an undated status change after a dated idle leaves the status undated, so its idle gives no reading.
    [Fact]
    public void An_undated_turn_after_a_dated_idle_gives_no_reading()
    {
        using var f = new Fixture();
        const string id = "6c6c6c6c-6c6c-46c6-86c6-6c6c6c6c6c6c";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        tracker.Update(discovered);
        Assert.NotNull(tracker.TranscriptConsumed);
        Fixture.Append(path,
            "{\"type\":\"assistant.turn_start\",\"data\":{\"turnId\":\"u1\"},\"id\":\"" + Guid.NewGuid() + "\",\"parentId\":null}",
            "{\"type\":\"assistant.turn_end\",\"data\":{\"turnId\":\"u1\"},\"id\":\"" + Guid.NewGuid() + "\",\"parentId\":null}");
        f.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SessionStatus.Idle, tracker.Update(discovered).Status);
        Assert.Null(tracker.TranscriptConsumed);
    }

    // #10267 thread at TranscriptParser.cs:151: a tool start the parser skips (no toolCallId) is lost work, so the transcript reads as malformed.
    [Fact]
    public void A_skipped_tool_start_gives_no_reading()
    {
        using var f = new Fixture();
        const string id = "6d6d6d6d-6d6d-46d6-86d6-6d6d6d6d6d6d";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        tracker.Update(discovered);
        Assert.NotNull(tracker.TranscriptConsumed);
        Fixture.Append(path, Copilot.User("more", 4), Copilot.TurnStart(5), Copilot.Event("tool.execution_start", new { toolName = "x" }, 6), Copilot.TurnEnd(7));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SessionStatus.Idle, tracker.Update(discovered).Status);
        Assert.Null(tracker.TranscriptConsumed);
    }

    // Q8's P1 at dfb20a52, again on #8458's threads: a metadata event (session.start, session.resume) changes no status, so the default Idle it
    // dates is not the runtime's own idle. A cold start or a reset transcript that holds only metadata gives no consumed length.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Metadata_alone_never_dates_the_default_idle(bool reset)
    {
        using var f = new Fixture();
        const string id = "67676767-6767-4676-8676-676767676767";
        var path = f.CopilotSession(id, 100);
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        if (reset)
        {
            Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
            tracker.Update(discovered);
            Assert.NotNull(tracker.TranscriptConsumed);
            File.WriteAllText(path, "");
        }
        Fixture.Append(path, Copilot.Event("session.start", new { selectedModel = "m" }, 10), Copilot.Event("session.resume", new { selectedModel = "m" }, 11));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SessionStatus.Idle, tracker.Update(discovered).Status);
        Assert.Null(tracker.TranscriptConsumed);
        Fixture.Append(path, Copilot.TurnStart(12), Copilot.TurnEnd(13));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((SessionStatus.Idle, new FileInfo(path).Length), (tracker.Update(discovered).Status, tracker.TranscriptConsumed));
    }

    [Fact]
    public async Task Published_transcript_sizes_stay_bound_to_the_right_sessions_and_host()
    {
        using var f = new Fixture();
        const string firstId = "88888888-8888-4888-8888-888888888888";
        const string secondId = "99999999-9999-4999-8999-999999999999";
        File.WriteAllText(f.CopilotSession(firstId, 100), "abc");
        File.WriteAllText(f.CopilotSession(secondId, 101), "abcde");
        f.Processes.Run(AgentKind.Copilot, 100);
        f.Processes.Run(AgentKind.Copilot, 101);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time, hostId: "host-one");
        await source.RefreshAsync();

        Assert.Equal(3, source.Get(firstId)!.TranscriptBytes);
        Assert.Equal(5, source.Get(secondId)!.TranscriptBytes);
        foreach (var session in source.Snapshot())
        {
            var json = JsonSerializer.SerializeToElement(session, ProtocolJson.Options);
            Assert.Equal(session.TranscriptBytes, json.GetProperty("transcript_bytes").GetInt64());
            Assert.Equal("host-one", json.GetProperty("transcript_observation").GetProperty("host_id").GetString());
            Assert.False(json.TryGetProperty("transcript_bytes_unavailable", out _));
        }
    }
}
