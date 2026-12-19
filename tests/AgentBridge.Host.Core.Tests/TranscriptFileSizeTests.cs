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
        Fixture.Append(path, Copilot.User("go", 1));
        Fixture.Append(path, Copilot.TurnStart(2));
        Fixture.Append(path, Copilot.TurnEnd(3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time, hostId: "host-one");
        await source.RefreshAsync();

        var idle = source.TurnReading(id);
        Assert.NotNull(idle);
        Assert.Equal(SessionStatus.Idle, idle.Value.Session.Status);
        Assert.Equal(new FileInfo(path).Length, idle.Value.Consumed);
        Assert.Equal(path, idle.Value.Transcript);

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

    // Q8's read of #8458 at dfb20a52 (P1): a transcript emptied or replaced resets the parser, which dates nothing, while the status keeps its
    // old idle time. That complete read of nothing is no reading until the new transcript itself dates the status.
    [Fact]
    public async Task A_reset_transcript_gives_no_turn_reading_until_it_dates_the_status_itself()
    {
        using var f = new Fixture();
        const string id = "66666666-6666-4666-8666-666666666666";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1));
        Fixture.Append(path, Copilot.TurnStart(2));
        Fixture.Append(path, Copilot.TurnEnd(3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes, f.Time, hostId: "host-one");
        await source.RefreshAsync();
        Assert.NotNull(source.TurnReading(id));
        File.WriteAllText(path, "");
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await source.RefreshAsync();
        Assert.Null(source.TurnReading(id));
        await source.RefreshAsync();
        Assert.Null(source.TurnReading(id));
        Fixture.Append(path, Copilot.TurnStart(5));
        Fixture.Append(path, Copilot.TurnEnd(6));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await source.RefreshAsync();
        var dated = source.TurnReading(id);
        Assert.NotNull(dated);
        Assert.Equal((SessionStatus.Idle, new FileInfo(path).Length), (dated.Value.Session.Status, dated.Value.Consumed));
    }

    // Q17's read of #8458 at f04588e9 (P1): a reset whose read then fails (the anchor, Unreadable) is still a reset; the next
    // unchanged pass must not publish the old idle as a reading.
    [Fact]
    public void A_reset_whose_read_fails_after_parsing_stays_undated_on_the_unchanged_pass_after()
    {
        using var f = new Fixture();
        const string id = "55555555-5555-4555-8555-555555555555";
        var path = f.CopilotSession(id, 100);
        Fixture.Append(path, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        var discovered = new DiscoveredSession(id, AgentKind.Copilot, path, Path.GetDirectoryName(path), 100);
        var tracker = new SessionTracker(discovered, f.Options(), f.Time);
        tracker.Update(discovered);
        Assert.NotNull(tracker.TranscriptConsumed);
        File.WriteAllText(path, "{\"type\":\"session.info\"}\n");
        tracker.Tail!.AfterParse = () => throw new IOException("anchor read failed");
        tracker.Update(discovered);
        Assert.Null(tracker.TranscriptConsumed);
        tracker.Tail.AfterParse = null;
        tracker.Update(discovered);
        Assert.Null(tracker.TranscriptConsumed);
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
