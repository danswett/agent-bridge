using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Inbox.Keeper;
using Xunit;

// #8288 row 16 (N16a): the headless keeper's transcript, the turns session.history serves for a headless session.
public sealed class KeeperTranscriptTests
{
    static string Folder() => Path.Combine(AppContext.BaseDirectory, "transcripts-" + Guid.NewGuid().ToString("N"));


    [Fact]
    public void A_transcript_keeps_the_newest_turns_and_bounds_each_turns_text()
    {
        var folder = Folder();
        try
        {
            var kept = new KeeperTranscript(folder);
            var big = new string('x', AgentBridge.Protocol.HistoryLimits.Response + 10);
            for (var i = 0; i <= AgentBridge.Protocol.HistoryLimits.Kept; i++)
            {
                kept.Begin(AgentBridge.Protocol.TurnKind.User, $"p{i}");
                kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = i == AgentBridge.Protocol.HistoryLimits.Kept ? big : "r" } }));
                kept.End("sess_1");
            }
            kept.Flush();
            var page = KeeperTranscript.Read(folder, "sess_1", null, 1);
            Assert.Equal((AgentBridge.Protocol.HistoryLimits.Response, true), (Encoding.UTF8.GetByteCount(page.Turns![0].Parts[0].Text!), page.Turns[0].Parts[0].Truncated));
            var all = new List<AgentBridge.Protocol.HistoryTurn>();
            for (string? before = null; ; )
            {
                var p = KeeperTranscript.Read(folder, "sess_1", before, 50);
                all.InsertRange(0, p.Turns!);
                if (p.Start is { } start) { Assert.True(start.Limited == true); break; }
                before = p.Before;
            }
            Assert.Equal((AgentBridge.Protocol.HistoryLimits.Kept, "p1"), (all.Count, all[0].Prompt!.Text));
            Assert.True(KeeperTranscript.Read(folder, "other", null, 1).Missing == true);
        }
        finally { Directory.Delete(folder, true); }
    }

    // A replay covering less than was kept (after compaction) keeps the older turns and matches only the overlap, as the same turns. A
    // completed turn matches only its exact answer (#8316 review), so the replay repeats it.
    [Fact]
    public void A_shorter_replay_never_shrinks_the_transcript()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder);
            foreach (var (kind, prompt) in new[] { (AgentBridge.Protocol.TurnKind.User, "p0"), (AgentBridge.Protocol.TurnKind.Scheduled, "p1"), (AgentBridge.Protocol.TurnKind.User, "p2") })
            {
                kept.Begin(kind, prompt);
                kept.Apply(Update("agent_message_chunk", "old"));
                kept.End("sess_1");
            }
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            foreach (var (kind, text) in new[] { ("user_message_chunk", "p1"), ("agent_message_chunk", "old"), ("user_message_chunk", "p2"), ("agent_message_chunk", "old") })
            {
                resumed.ApplyReplay(Update(kind, text));
            }
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var after = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal<string>(["p0:old", "p1:old", "p2:old"], after.Select(t => t.Prompt!.Text + ":" + t.Parts[0].Text));
            Assert.Equal(before.Select(t => (t.Id, t.Kind, t.At)), after.Select(t => (t.Id, t.Kind, t.At)));
        }
        finally { Directory.Delete(folder, true); }
    }

    // Admitted steering is never replayed: a replay of the turn it went into and those after it, keeps the steer where it
    // was and never repeats the turn (#9828). A runtime notification (a system notice, with a response) is replayed and matches.
    [Theory]
    [InlineData(new[] { "p", "notice" }, new[] { "p:a", "steer:", "notice:n" })]
    [InlineData(new[] { "p", "notice", "next" }, new[] { "p:a", "steer:", "notice:n", "next:a" })]
    public void A_replay_keeps_admitted_steering_in_place(string[] replay, string[] expected)
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.Apply(Update("agent_message_chunk", "a"));
            kept.Steered("sess_1", "steer", AgentBridge.Protocol.UserMessageFrom.Agent);
            kept.End("sess_1");
            kept.Begin(AgentBridge.Protocol.TurnKind.Notification, "notice", AgentBridge.Protocol.UserMessageFrom.Notification);
            kept.Apply(Update("agent_message_chunk", "n"));
            kept.End("sess_1");
            kept.Flush();
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            foreach (var prompt in replay)
            {
                resumed.ApplyReplay(Update("user_message_chunk", prompt));
                resumed.ApplyReplay(Update("agent_message_chunk", prompt == "notice" ? "n" : "a"));
            }
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var after = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal(expected, after.Select(t => t.Prompt!.Text + ":" + string.Concat(t.Parts.Select(p => p.Text))));
            Assert.Equal(AgentBridge.Protocol.TurnKind.Notification, after[1].Kind);
        }
        finally { Directory.Delete(folder, true); }
    }
    // A replay sharing no prompt with what was kept follows it: no saved turn is replaced by one it was not shown to cover.
    [Fact]
    public void A_replay_with_no_overlap_keeps_every_saved_turn()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder);
            foreach (var prompt in new[] { "p0", "p1", "p2" })
            {
                kept.Begin(AgentBridge.Protocol.TurnKind.User, prompt);
                kept.Apply(Update("agent_message_chunk", "old"));
                kept.End("sess_1");
            }
            kept.Flush();
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", "x"));
            resumed.ApplyReplay(Update("agent_message_chunk", "new"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            Assert.Equal<string>(["p0", "p1", "p2", "x"], KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Prompt!.Text));
        }
        finally { Directory.Delete(folder, true); }
    }

    // An agent's prompt is never shown as the owner's words, and a replay of it keeps who sent it.
    [Fact]
    public void A_transcript_keeps_who_sent_each_prompt_across_a_replay()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "mine");
            kept.Apply(Update("agent_message_chunk", "ok"));
            kept.End("sess_1");
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "theirs", AgentBridge.Protocol.UserMessageFrom.Agent);
            kept.Apply(Update("agent_message_chunk", "ok"));
            kept.End("sess_1");
            kept.Flush();
            Assert.Equal<AgentBridge.Protocol.UserMessageFrom?>([null, AgentBridge.Protocol.UserMessageFrom.Agent], KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Prompt!.From));
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            foreach (var text in new[] { "mine", "theirs", "unsaved" }) { resumed.ApplyReplay(Update("user_message_chunk", text)); resumed.ApplyReplay(Update("agent_message_chunk", "ok")); }
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            // One the keeper never saved (a crash before its turn was written) has no known sender: never the person's (#8316 review).
            Assert.Equal<AgentBridge.Protocol.UserMessageFrom?>([null, AgentBridge.Protocol.UserMessageFrom.Agent, AgentBridge.Protocol.UserMessageFrom.Other],
                KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Prompt!.From));
        }
        finally { Directory.Delete(folder, true); }
    }

    // A long turn holds no more than its limits keep while it runs: a part's text stays bounded and the oldest parts past a kind's cap go.
    [Fact]
    public void A_running_turn_is_bounded_as_it_streams()
    {
        var folder = Folder();
        try
        {
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            var chunk = new string('x', 1024);
            for (var i = 0; i < 4 * AgentBridge.Protocol.HistoryLimits.Response / chunk.Length; i++)
            {
                kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = chunk } }));
            }
            for (var i = 0; i < AgentBridge.Protocol.HistoryLimits.TextsPerTurn + 5; i++)
            {
                kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "tool_call", toolCallId = $"t{i}", title = "t", status = "completed" }));
                kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_thought_chunk", content = new { type = "text", text = "r" } }));
            }
            var running = typeof(KeeperTranscript).GetField("running", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(kept)!;
            var parts = (List<AgentBridge.Protocol.HistoryPart>)running.GetType().GetField("Parts")!.GetValue(running)!;
            Assert.True(parts.Sum(p => p.Text?.Length ?? 0) <= 2 * AgentBridge.Protocol.HistoryLimits.Response + AgentBridge.Protocol.HistoryLimits.TextsPerTurn);
            Assert.All(parts.Where(p => p.Kind != AgentBridge.Protocol.HistoryPartKind.Tool).GroupBy(p => p.Kind), g => Assert.True(g.Count() <= AgentBridge.Protocol.HistoryLimits.TextsPerTurn));
            Assert.Equal(parts.Count, parts.Select(p => p.Id).Distinct().Count());
            kept.End("sess_1");
            kept.Flush();
            var turn = KeeperTranscript.Read(folder, "sess_1", null, 1).Turns![0];
            Assert.True(turn.PartsMore > 0);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // #8316 review: a known prompt and a first large chunk are bounded when taken, not only at Finish.
    [Fact]
    public void A_running_turns_prompt_and_first_chunks_are_bounded_when_taken()
    {
        var folder = Folder();
        try
        {
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, new string('p', 3 * AgentBridge.Protocol.HistoryLimits.Prompt));
            kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = new string('x', 5 * AgentBridge.Protocol.HistoryLimits.Response) } }));
            kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_thought_chunk", content = new { type = "text", text = new string('y', 5 * AgentBridge.Protocol.HistoryLimits.Reasoning) } }));
            var running = typeof(KeeperTranscript).GetField("running", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(kept)!;
            Assert.True(((string)running.GetType().GetField("Prompt")!.GetValue(running)!).Length <= AgentBridge.Protocol.HistoryLimits.Prompt);
            var parts = (List<AgentBridge.Protocol.HistoryPart>)running.GetType().GetField("Parts")!.GetValue(running)!;
            Assert.All(parts, p => Assert.True(p.Text!.Length <= 2 * AgentBridge.Protocol.HistoryLimits.Response && p.Truncated == true));
            kept.End("sess_1");
            kept.Flush();
            Assert.True(KeeperTranscript.Read(folder, "sess_1", null, 1).Turns![0].Prompt!.Truncated);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // #8316 review: a tool call whose id looks like a text part's never shares its part id, and its updates still find it.
    [Fact]
    public void A_tool_calls_part_id_never_collides_with_a_text_parts()
    {
        var folder = Folder();
        try
        {
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "a" } }));
            kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "tool_call", toolCallId = "r0", title = "t", status = "pending" }));
            kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "tool_call_update", toolCallId = "r0", status = "completed" }));
            kept.End("sess_1");
            kept.Flush();
            var parts = KeeperTranscript.Read(folder, "sess_1", null, 1).Turns![0].Parts;
            Assert.Equal(2, parts.Select(p => p.Id).Distinct().Count());
            Assert.Equal(("r0", AgentBridge.Protocol.ToolStatus.Done), (parts[1].Tool!.Id, parts[1].Tool!.Status));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // #8316 review: a write whose move fails leaves no temporary file behind.
    [Fact]
    public void A_failed_transcript_write_leaves_no_temporary_file()
    {
        var folder = Folder();
        try
        {
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.End("sess_1");
            // Made after End, which loads the session: there an unreadable file skips the write, so the move and its cleanup never ran (#9815).
            Directory.CreateDirectory(Path.Combine(folder, "sess_1.json")); // the move onto it fails
            kept.Flush();
            Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // #8316 review: a turn asking the same thing but answering differently is never merged into a saved one, and a replay matching more
    // than one place in the saved turns overwrites none of them.
    [Fact]
    public void A_replay_never_overwrites_a_saved_turn_it_is_not_shown_to_be()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.Apply(Update("agent_message_chunk", "one"));
            kept.End("sess_1");
            kept.Flush();
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", "p"));
            resumed.ApplyReplay(Update("agent_message_chunk", "two"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var turns = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal<string>(["p:one", "p:two"], turns.Select(t => t.Prompt!.Text + ":" + t.Parts[0].Text));
            Assert.Equal<AgentBridge.Protocol.UserMessageFrom?>([null, AgentBridge.Protocol.UserMessageFrom.Other], turns.Select(t => t.Prompt!.From));

            var ambiguous = new KeeperTranscript(folder);
            ambiguous.BeginReplay();
            foreach (var (kind, text) in new[] { ("user_message_chunk", "p"), ("agent_message_chunk", "two"), ("user_message_chunk", "x"), ("agent_message_chunk", "y") })
            {
                ambiguous.ApplyReplay(Update(kind, text));
            }
            ambiguous.CommitReplay("sess_1");
            ambiguous.Flush();
            var after = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal(turns.Select(t => t.Id), after.Take(2).Select(t => t.Id));
        }
        finally { Directory.Delete(folder, true); }
    }

    // #8316 review: after compaction, a replayed turn whose answer only contains the saved one ("NOT OK" holding "OK") is a different turn:
    // the saved turn stays as it was and the replayed one is never shown as the person's words.
    [Fact]
    public void A_replayed_answer_containing_a_saved_one_is_a_different_turn()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder);
            foreach (var (prompt, answer) in new[] { ("p0", "a"), ("p1", "b"), ("x", "OK") })
            {
                kept.Begin(AgentBridge.Protocol.TurnKind.User, prompt);
                kept.Apply(Update("agent_message_chunk", answer));
                kept.End("sess_1");
            }
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", "x"));
            resumed.ApplyReplay(Update("agent_message_chunk", "NOT OK"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var after = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal<string>(["p0:a", "p1:b", "x:OK", "x:NOT OK"], after.Select(t => t.Prompt!.Text + ":" + t.Parts[0].Text));
            Assert.Equal(before.Select(t => t.Id), after.Take(3).Select(t => t.Id));
            Assert.Equal(AgentBridge.Protocol.UserMessageFrom.Other, after[^1].Prompt!.From);
        }
        finally { Directory.Delete(folder, true); }
    }

    // #8316 review: a cut reasoning part leaves the response whole, so the saved answer must equal the replayed one ("NOT OK" holding "OK" is
    // still a different turn). Reasoning parts dropped past their cap leave it whole too, though the turn reads as truncated, even in a turn
    // over half the byte budget (#9599 review: 51 thoughts of 256 chars and 50 tools).
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(true, 256)]
    public void A_cut_reasoning_part_still_needs_the_same_answer(bool dropped, int size)
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var thought = new string('t', AgentBridge.Protocol.HistoryLimits.Reasoning + 1);
            void Think(Action<JsonElement> apply)
            {
                if (!dropped) { apply(Update("agent_thought_chunk", thought)); return; }
                for (var i = 0; i <= AgentBridge.Protocol.HistoryLimits.TextsPerTurn; i++)
                {
                    apply(Update("agent_thought_chunk", new string('r', size)));
                    if (i < 50) { apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "tool_call", toolCallId = $"t{i}", title = "t", status = "completed" })); }
                }
            }
            var kept = new KeeperTranscript(folder);
            foreach (var (prompt, answer) in new[] { ("p0", "a"), ("p1", "b"), ("x", "OK") })
            {
                kept.Begin(AgentBridge.Protocol.TurnKind.User, prompt);
                if (prompt == "x") { Think(u => kept.Apply(u)); }
                kept.Apply(Update("agent_message_chunk", answer));
                kept.End("sess_1");
            }
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.True(dropped ? before[^1].PartsMore > 0 : before[^1].Parts[0].Truncated);
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", "x"));
            Think(resumed.ApplyReplay);
            resumed.ApplyReplay(Update("agent_message_chunk", "NOT OK"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            // Two big turns need more than one page.
            var after = new List<AgentBridge.Protocol.HistoryTurn>();
            for (string? cursor = null; ;)
            {
                var page = KeeperTranscript.Read(folder, "sess_1", cursor, 50);
                after.InsertRange(0, page.Turns!);
                if ((cursor = page.Before) is null) { break; }
            }
            Assert.Equal<string>(["p0:a", "p1:b", "x:OK", "x:NOT OK"], after.Select(t => t.Prompt!.Text + ":" + t.Parts[^1].Text));
            Assert.Equal(before.Select(t => t.Id), after.Take(3).Select(t => t.Id));
            Assert.Equal(AgentBridge.Protocol.UserMessageFrom.Other, after[^1].Prompt!.From);
        }
        finally { Directory.Delete(folder, true); }
    }

    // #8316 review: a tool-only turn says nothing, so its prompt alone never identifies it: a replayed one calling another tool is a different turn.
    [Fact]
    public void A_replayed_tool_only_turn_with_other_tools_is_a_different_turn()
    {
        var folder = Folder();
        try
        {
            JsonElement Text(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            JsonElement Tool(string id) => JsonSerializer.SerializeToElement(new { sessionUpdate = "tool_call", toolCallId = id, title = "t", status = "completed" });
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "x");
            kept.Apply(Tool("t1"));
            kept.End("sess_1");
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Text("user_message_chunk", "x"));
            resumed.ApplyReplay(Tool("t2"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var after = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal(2, after.Count);
            Assert.Equal(before[0].Id, after[0].Id);
            Assert.Equal("t1", after[0].Parts.Single().Tool!.Id);
            Assert.Null(after[0].Prompt!.From);
            Assert.Equal("t2", after[1].Parts.Single().Tool!.Id);
            Assert.Equal(AgentBridge.Protocol.UserMessageFrom.Other, after[1].Prompt!.From);
        }
        finally { Directory.Delete(folder, true); }
    }

    // #8316 review: the running turn's snapshot keeps the newest Kept turns too, so a page never serves one outside them.
    [Fact]
    public void A_running_turn_never_serves_more_than_the_kept_turns()
    {
        var folder = Folder();
        try
        {
            var now = DateTimeOffset.UnixEpoch;
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder, () => now);
            for (var i = 0; i < AgentBridge.Protocol.HistoryLimits.Kept; i++) { kept.Begin(AgentBridge.Protocol.TurnKind.User, $"p{i}"); kept.End("sess_1"); }
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "live");
            now = now.AddSeconds(5);
            kept.Apply(Update("agent_message_chunk", "r"), "sess_1");
            kept.Flush();
            var served = new List<AgentBridge.Protocol.HistoryTurn>();
            string? before = null;
            AgentBridge.Protocol.HistoryResult page;
            do { page = KeeperTranscript.Read(folder, "sess_1", before, 50); served.InsertRange(0, page.Turns!); before = page.Before; } while (before is not null);
            Assert.Equal(AgentBridge.Protocol.HistoryLimits.Kept, served.Count);
            Assert.Equal("live", served[^1].Prompt!.Text);
            Assert.True(page.Start!.Limited);
        }
        finally { Directory.Delete(folder, true); }
    }

    // #8316 review: a prompt the byte budget shortens keeps its turn id across a replay.
    [Fact]
    public void A_shortened_prompt_keeps_its_turn_id_across_a_replay()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var prompt = new string('\u0001', 8192);
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, prompt);
            kept.Apply(Update("agent_message_chunk", "r"));
            kept.End("sess_1");
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", prompt));
            resumed.ApplyReplay(Update("agent_message_chunk", "r"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            Assert.Equal(before.Select(t => t.Id), KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Id));
        }
        finally { Directory.Delete(folder, true); }
    }

    // #8316 review: steering admitted into a running turn is kept, with its sender, right after that turn; with none running, at once.
    [Fact]
    public void Steering_is_kept_after_the_turn_it_went_into()
    {
        var folder = Folder();
        try
        {
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.Steered("sess_1", "steer", AgentBridge.Protocol.UserMessageFrom.Agent);
            kept.End("sess_1");
            kept.Flush();
            var turns = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal<string>(["p", "steer"], turns.Select(t => t.Prompt!.Text));
            Assert.Equal(AgentBridge.Protocol.TurnKind.Notification, turns[1].Kind);
            Assert.Equal(AgentBridge.Protocol.UserMessageFrom.Agent, turns[1].Prompt!.From);
            kept.Steered("sess_1", "idle", AgentBridge.Protocol.UserMessageFrom.Agent);
            kept.Flush();
            Assert.Equal<string>(["p", "steer", "idle"], KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Prompt!.Text));
        }
        finally { Directory.Delete(folder, true); }
    }

    // #10386: the runtime starts activity's next turn at a steer it took, so what the turn says after it is the steer's on every page: served
    // while the turn runs, once it ends, and after a replay. A reply said after it is its own part, though no tool came between.
    [Fact]
    public void What_a_turn_says_after_a_steer_is_the_steers()
    {
        var folder = Folder();
        try
        {
            var now = DateTimeOffset.UnixEpoch;
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder, () => now);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.Apply(Update("agent_message_chunk", "a"));
            kept.Steered("sess_1", "steer", AgentBridge.Protocol.UserMessageFrom.Agent);
            now = now.AddSeconds(2);
            kept.Apply(Update("agent_message_chunk", "b"), "sess_1");
            kept.Flush();
            string[] Said() => [.. KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Prompt!.Text + ":" + string.Concat(t.Parts.Select(p => p.Text)))];
            var running = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal(["p:a", "steer:b"], Said());
            Assert.True(running[1].Running);
            kept.End("sess_1");
            kept.Flush();
            Assert.Equal(["p:a", "steer:b"], Said());
            Assert.Equal(running.Select(t => t.Id), KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Id));
            now = now.AddSeconds(2);
            var resumed = new KeeperTranscript(folder, () => now);
            resumed.BeginReplay();
            foreach (var (kind, text) in new[] { ("user_message_chunk", "p"), ("agent_message_chunk", "a"), ("agent_message_chunk", "b") }) { resumed.ApplyReplay(Update(kind, text)); }
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            Assert.Equal(["p:a", "steer:b"], Said());
        }
        finally { Directory.Delete(folder, true); }
    }

    // #10768 review: what came after a steer is told by its order, not its time: a chunk on the steer's own clock tick is still the steer's.
    [Fact]
    public void A_chunk_on_the_steers_own_tick_is_the_steers()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder, () => DateTimeOffset.UnixEpoch);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.Apply(Update("a"));
            kept.Steered("sess_1", "steer", AgentBridge.Protocol.UserMessageFrom.Agent);
            kept.Apply(Update("b"));
            kept.Serve("sess_1");
            kept.Flush();
            string[] Said() => [.. KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Prompt!.Text + ":" + string.Concat(t.Parts.Select(p => p.Text)))];
            Assert.Equal(["p:a", "steer:b"], Said());
            kept.End("sess_1");
            kept.Flush();
            Assert.Equal(["p:a", "steer:b"], Said());
        }
        finally { Directory.Delete(folder, true); }
    }

    // #10768 review: a keeper restarted mid-turn (an app update) replays the turn whole, as one reply; the steer saved with it still holds
    // what came after it, and what the replay adds since the save, continuing a reply it had begun as that one reply.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_replay_of_a_turn_saved_running_keeps_its_steer(bool savedB)
    {
        var turns = Replayed(kept => { if (savedB) { kept.Apply(Chunk("b")); } }, [Chunk("a"), Chunk("b"), Chunk("c")]);
        Assert.Equal("p:a|steer:bc", string.Join("|", turns.Select(t => t.Prompt!.Text + ":" + string.Concat(t.Parts.Select(p => p.Text)))));
        Assert.Single(turns[1].Parts);
    }

    // #10768 review: a tool the replay adds keeps its call though its part id is one a saved reply holds.
    [Fact]
    public void A_replayed_tool_is_kept_whatever_part_id_it_took()
    {
        var turns = Replayed(kept => kept.Apply(Chunk("b")), [Chunk("a"), Chunk("b"), Tool("r1")]);
        Assert.Contains(turns[1].Parts, p => p.Tool?.Id == "r1");
    }

    // #10768 review: the replay's plan replaces the saved one where it was, as a plan update does.
    [Fact]
    public void A_replayed_plan_replaces_the_saved_one()
    {
        var turns = Replayed(kept => kept.Apply(Chunk("b")), [Plan("two"), Chunk("a"), Chunk("b")], Plan("one"));
        var plan = Assert.Single(turns.SelectMany(t => t.Parts), p => p.Plan is not null);
        Assert.Equal(("two", true), (plan.Plan!.Single().Content, turns[0].Parts.Contains(plan)));
    }

    static JsonElement Chunk(string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text } });
    static JsonElement Tool(string id) => JsonSerializer.SerializeToElement(new { sessionUpdate = "tool_call", toolCallId = id, kind = "execute", status = "completed" });
    static JsonElement Plan(string content) => JsonSerializer.SerializeToElement(new { sessionUpdate = "plan", entries = new[] { new { content, status = "pending" } } });

    // A turn p saved running with a steer after "a" (and first before it), then replayed by a restarted keeper.
    static IReadOnlyList<AgentBridge.Protocol.HistoryTurn> Replayed(Action<KeeperTranscript> afterSteer, JsonElement[] replay, JsonElement? first = null)
    {
        var folder = Folder();
        try
        {
            var now = DateTimeOffset.UnixEpoch;
            var kept = new KeeperTranscript(folder, () => now);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            if (first is { } f) { kept.Apply(f); }
            kept.Apply(Chunk("a"));
            kept.Steered("sess_1", "steer", AgentBridge.Protocol.UserMessageFrom.Agent);
            afterSteer(kept);
            kept.Serve("sess_1");
            kept.Flush();
            now = now.AddSeconds(5);
            var resumed = new KeeperTranscript(folder, () => now);
            resumed.BeginReplay();
            resumed.ApplyReplay(JsonSerializer.SerializeToElement(new { sessionUpdate = "user_message_chunk", content = new { type = "text", text = "p" } }));
            foreach (var update in replay) { resumed.ApplyReplay(update); }
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            return KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
        }
        finally { Directory.Delete(folder, true); }
    }

    // #10768 review: a steer holds what its turn lost as the turn did (51 replies keep 50, and say so), and fits a turn's budget with its
    // own prompt, though its turn fitted with a shorter one.
    [Fact]
    public void A_steers_share_of_its_turn_keeps_its_losses_and_fits()
    {
        var folder = Folder();
        try
        {
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.Apply(Chunk("a"));
            kept.Steered("sess_1", new string('q', AgentBridge.Protocol.HistoryLimits.Prompt), AgentBridge.Protocol.UserMessageFrom.Agent);
            for (var i = 0; i <= AgentBridge.Protocol.HistoryLimits.TextsPerTurn; i++) { kept.Apply(Tool($"t{i}")); kept.Apply(Chunk($"reply {i} " + new string('x', 700))); }
            kept.End("sess_1");
            kept.Flush();
            var steer = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns![^1];
            Assert.True(steer.PartsMore > 0);
            Assert.True(AgentBridge.Protocol.ProtocolJson.ByteCount(steer) <= AgentBridge.Protocol.HistoryLimits.MaxTurnBytes);
        }
        finally { Directory.Delete(folder, true); }
    }

    // A cut prompt loses no part, so even in a turn over half the byte budget the saved answer must equal the replayed one (#9599 review:
    // a 4097-char prompt of U+0080 and nothing else).
    [Fact]
    public void A_cut_prompt_still_needs_the_same_answer()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var big = new string('\u0080', 4097);
            var kept = new KeeperTranscript(folder);
            foreach (var (prompt, answer) in new[] { ("p0", "a"), ("p1", "b"), (big, "OK") })
            {
                kept.Begin(AgentBridge.Protocol.TurnKind.User, prompt);
                kept.Apply(Update("agent_message_chunk", answer));
                kept.End("sess_1");
            }
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.True(before[^1].Prompt!.Truncated == true);
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", big));
            resumed.ApplyReplay(Update("agent_message_chunk", "NOT OK"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var after = new List<AgentBridge.Protocol.HistoryTurn>();
            for (string? cursor = null; ;)
            {
                var page = KeeperTranscript.Read(folder, "sess_1", cursor, 50);
                after.InsertRange(0, page.Turns!);
                if ((cursor = page.Before) is null) { break; }
            }
            Assert.Equal<string>(["a", "b", "OK", "NOT OK"], after.Select(t => t.Parts[^1].Text!));
            Assert.Equal(before.Select(t => t.Id), after.Take(3).Select(t => t.Id));
        }
        finally { Directory.Delete(folder, true); }
    }

    // Responses at their cap beside reasoning at its cap: the lost part may be only a thought, so the answer must still be the same (#9599 review:
    // 51 thoughts interleaved with 50 responses, the first "OK", replayed with "NOT OK" first).
    [Fact]
    public void Responses_at_their_cap_still_need_the_same_answer_when_only_reasoning_was_lost()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            void Speak(Action<JsonElement> apply, string first)
            {
                for (var i = 0; i < AgentBridge.Protocol.HistoryLimits.TextsPerTurn; i++)
                {
                    apply(Update("agent_thought_chunk", "t"));
                    apply(Update("agent_message_chunk", i == 0 ? first : "a"));
                }
                apply(Update("agent_thought_chunk", "t"));
            }
            var kept = new KeeperTranscript(folder);
            foreach (var (prompt, answer) in new[] { ("p0", "a"), ("p1", "b") })
            {
                kept.Begin(AgentBridge.Protocol.TurnKind.User, prompt);
                kept.Apply(Update("agent_message_chunk", answer));
                kept.End("sess_1");
            }
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "x");
            Speak(u => kept.Apply(u), "OK");
            kept.End("sess_1");
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal(1, before[^1].PartsMore);
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", "x"));
            Speak(resumed.ApplyReplay, "NOT OK");
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var after = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal<string>(["a", "b", "OK", "NOT OK"], after.Select(t => t.Parts.First(p => p.Kind == AgentBridge.Protocol.HistoryPartKind.Response).Text!));
            Assert.Equal(before.Select(t => t.Id), after.Take(3).Select(t => t.Id));
        }
        finally { Directory.Delete(folder, true); }
    }

    // A turn over half the byte budget that lost only reasoning to its cap lost no tool call, so a replay calling one more is a different turn
    // (#9599 review: 51 thoughts and 50 responses of 256 chars, no tools).
    [Fact]
    public void A_big_turn_that_lost_only_reasoning_needs_the_same_tool_calls()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            void Speak(Action<JsonElement> apply)
            {
                for (var i = 0; i < AgentBridge.Protocol.HistoryLimits.TextsPerTurn; i++)
                {
                    apply(Update("agent_thought_chunk", new string('t', 256)));
                    apply(Update("agent_message_chunk", new string('a', 256)));
                }
                apply(Update("agent_thought_chunk", new string('t', 256)));
            }
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "x");
            Speak(u => kept.Apply(u));
            kept.End("sess_1");
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal(1, before[0].PartsMore);
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", "x"));
            Speak(resumed.ApplyReplay);
            resumed.ApplyReplay(JsonSerializer.SerializeToElement(new { sessionUpdate = "tool_call", toolCallId = "t1", title = "t", status = "completed" }));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var after = new List<AgentBridge.Protocol.HistoryTurn>();
            for (string? cursor = null; ;)
            {
                var page = KeeperTranscript.Read(folder, "sess_1", cursor, 50);
                after.InsertRange(0, page.Turns!);
                if ((cursor = page.Before) is null) { break; }
            }
            Assert.Equal(2, after.Count);
            Assert.Equal(before[0].Id, after[0].Id);
            Assert.DoesNotContain(after[0].Parts, p => p.Tool is not null);
            Assert.Equal("t1", after[1].Parts.Single(p => p.Tool is not null).Tool!.Id);
        }
        finally { Directory.Delete(folder, true); }
    }

    // A fitted turn that kept no tool call cannot say whether the budget dropped tools or only reasoning, so a replay calling one more is
    // a different turn (#9599 review: 5 thoughts and 5 responses of 4096 chars, the budget drops one thought).
    [Fact]
    public void A_fitted_turn_that_kept_no_tool_needs_the_same_tool_calls()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            void Speak(Action<JsonElement> apply, bool skipFirstThought = false)
            {
                for (var i = 0; i < 5; i++)
                {
                    if (i > 0 || !skipFirstThought) { apply(Update("agent_thought_chunk", new string('t', 4096))); }
                    apply(Update("agent_message_chunk", new string('a', 4096)));
                }
            }
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "x");
            Speak(u => kept.Apply(u));
            kept.End("sess_1");
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal(1, before[0].PartsMore);
            Assert.Equal(4, before[0].Parts.Count(p => p.Kind == AgentBridge.Protocol.HistoryPartKind.Reasoning));
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", "x"));
            Speak(resumed.ApplyReplay, skipFirstThought: true);
            resumed.ApplyReplay(JsonSerializer.SerializeToElement(new { sessionUpdate = "tool_call", toolCallId = "t1", title = "t", status = "completed" }));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var after = new List<AgentBridge.Protocol.HistoryTurn>();
            for (string? cursor = null; ;)
            {
                var page = KeeperTranscript.Read(folder, "sess_1", cursor, 50);
                after.InsertRange(0, page.Turns!);
                if ((cursor = page.Before) is null) { break; }
            }
            Assert.Equal(2, after.Count);
            Assert.Equal(before[0].Id, after[0].Id);
            Assert.DoesNotContain(after[0].Parts, p => p.Tool is not null);
            Assert.Equal("t1", after[1].Parts.Single(p => p.Tool is not null).Tool!.Id);
        }
        finally { Directory.Delete(folder, true); }
    }

    // A fitted turn that kept no tool and no reasoning may have lost only reasoning, so its responses are still whole: a replay whose answer
    // merely contains the saved one is a different turn (#9815: 3 responses of 12500 chars between 2 thoughts of 4096, the budget drops both thoughts).
    [Fact]
    public void A_fitted_turn_that_lost_only_its_reasoning_needs_the_same_answer()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            void Speak(Action<JsonElement> apply)
            {
                for (var i = 0; i < 3; i++)
                {
                    if (i > 0) { apply(Update("agent_thought_chunk", new string('t', 4096))); }
                    apply(Update("agent_message_chunk", new string('a', 12500)));
                }
            }
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "x");
            Speak(u => kept.Apply(u));
            kept.End("sess_1");
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal(2, before[0].PartsMore);
            Assert.Equal(3, before[0].Parts.Count(p => p.Kind == AgentBridge.Protocol.HistoryPartKind.Response && p.Text!.Length == 12500));
            Assert.DoesNotContain(before[0].Parts, p => p.Kind == AgentBridge.Protocol.HistoryPartKind.Reasoning);
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", "x"));
            Speak(resumed.ApplyReplay);
            resumed.ApplyReplay(Update("agent_message_chunk", "NOT"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var after = new List<AgentBridge.Protocol.HistoryTurn>();
            for (string? cursor = null; ;)
            {
                var page = KeeperTranscript.Read(folder, "sess_1", cursor, 50);
                after.InsertRange(0, page.Turns!);
                if ((cursor = page.Before) is null) { break; }
            }
            Assert.Equal(2, after.Count);
            Assert.Equal(before[0].Id, after[0].Id);
            Assert.Equal(AgentBridge.Protocol.UserMessageFrom.Other, after[1].Prompt!.From);
        }
        finally { Directory.Delete(folder, true); }
    }

    // A transcript that cannot be read now (not one that is gone) is never taken for an empty one, so a new turn never overwrites it (#9599 review).
    [Fact]
    public void An_unreadable_transcript_is_never_overwritten()
    {
        var folder = Folder();
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "sess_1.json");
            File.WriteAllText(path, "{ not json");
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "r" } }));
            kept.End("sess_1");
            kept.Flush();
            Assert.Equal("{ not json", File.ReadAllText(path));
            File.Delete(path);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "q");
            kept.End("sess_1");
            kept.Flush();
            Assert.Equal<string>(["q"], KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Prompt!.Text));
        }
        finally { Directory.Delete(folder, true); }
    }

    // A turn missing any of its text (a cut prompt or a cut part) is marked truncated, and a page holding one is partial (#9599 review).
    [Fact]
    public void A_cut_turn_is_truncated_and_its_page_partial()
    {
        var folder = Folder();
        try
        {
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = new string('x', AgentBridge.Protocol.HistoryLimits.Response + 1) } }));
            kept.End("sess_1");
            kept.Begin(AgentBridge.Protocol.TurnKind.User, new string('y', AgentBridge.Protocol.HistoryLimits.Prompt + 1));
            kept.End("sess_1");
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "whole");
            kept.End("sess_1");
            kept.Flush();
            var page = KeeperTranscript.Read(folder, "sess_1", null, 50);
            Assert.Equal<bool?>([true, true, null], page.Turns!.Select(t => t.Truncated));
            Assert.True(page.Partial);
            Assert.Null(KeeperTranscript.Read(folder, "sess_1", null, 1).Partial);
        }
        finally { Directory.Delete(folder, true); }
    }

    // #9600 review: a running turn already saved (a usage update served it) and then abandoned with no steering leaves nothing on disk.
    [Fact]
    public void An_abandoned_turn_already_served_as_running_is_dropped_from_disk()
    {
        var folder = Folder();
        try
        {
            var now = DateTimeOffset.UnixEpoch;
            var kept = new KeeperTranscript(folder, () => now);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.End("sess_1");
            kept.Flush();
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "retried");
            now = now.AddSeconds(5);
            kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "usage_update", used = 1, size = 2 }), "sess_1");
            kept.Flush();
            Assert.Equal<string>(["p", "retried"], KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Prompt!.Text));
            kept.Abandon("sess_1");
            kept.Flush();
            Assert.Equal<string>(["p"], KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Prompt!.Text));
        }
        finally { Directory.Delete(folder, true); }
    }
}
