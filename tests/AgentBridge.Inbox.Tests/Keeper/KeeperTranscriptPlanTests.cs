using System.Text.Json;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Protocol;
using Xunit;

// #8288 row 16 (N16b, inbox-contract §11.4a): a headless turn's latest ACP plan is one Plan part, replaced by each update, never appended.
public sealed class KeeperTranscriptPlanTests : IDisposable
{
    readonly string folder = Path.Combine(AppContext.BaseDirectory, "transcripts-" + Guid.NewGuid().ToString("N"));
    DateTimeOffset now = DateTimeOffset.UnixEpoch.AddDays(20000);

    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    static JsonElement Plan(params (string Content, string Priority, string Status)[] entries) => JsonSerializer.SerializeToElement(new
    {
        sessionUpdate = "plan", entries = entries.Select(e => new { content = e.Content, priority = e.Priority, status = e.Status }),
    });
    static JsonElement Chunk(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
    static string Shown(HistoryPart p) => string.Join(",", p.Plan!.Select(e => $"{e.Content}:{e.Priority}:{e.Status}"));
    IReadOnlyList<HistoryTurn> Read(KeeperTranscript kept)
    {
        kept.Flush();
        return KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
    }

    [Fact]
    public void A_plan_update_is_recorded_with_each_entry_content_priority_and_status()
    {
        var kept = new KeeperTranscript(folder, () => now);
        kept.Begin(TurnKind.User, "plan it");
        kept.Apply(Chunk("agent_message_chunk", "on it"));
        kept.Apply(Plan(("Read the code", "high", "completed"), ("Write the tests", "medium", "in_progress"), ("Ship", "low", "pending"), ("Odd", "urgent", "blocked")));
        kept.End("sess_1");
        var part = Assert.Single(Assert.Single(Read(kept)).Parts, p => p.Kind == HistoryPartKind.Plan);
        Assert.Equal("Read the code:High:Completed,Write the tests:Medium:InProgress,Ship:Low:Pending,Odd:Unknown:Unknown", Shown(part));
        Assert.Null(part.Text);
    }

    [Fact]
    public void A_later_plan_update_replaces_the_turns_plan_in_place_and_never_appends()
    {
        var kept = new KeeperTranscript(folder, () => now);
        kept.Begin(TurnKind.User, "plan it");
        kept.Apply(Plan(("One", "high", "pending"), ("Two", "low", "pending")));
        var at = now;
        now = now.AddMinutes(1);
        kept.Apply(Chunk("agent_message_chunk", "working"));
        kept.Apply(Plan(("One", "high", "completed")));
        kept.End("sess_1");
        var turn = Assert.Single(Read(kept));
        Assert.Equal<string>(["Plan", "Response"], turn.Parts.Select(p => p.Kind.ToString()));
        Assert.Equal(("One:High:Completed", at), (Shown(turn.Parts[0]), turn.Parts[0].At));
    }

    [Fact]
    public void The_running_turns_latest_plan_is_served_while_it_runs()
    {
        var kept = new KeeperTranscript(folder, () => now);
        kept.Begin(TurnKind.User, "plan it");
        kept.Apply(Plan(("One", "high", "in_progress")), "sess_1");
        var running = Assert.Single(Read(kept));
        Assert.Equal((true, "One:High:InProgress"), (running.Running, Shown(Assert.Single(running.Parts))));
        now = now.AddSeconds(2);
        kept.Apply(Plan(("One", "high", "completed"), ("Two", "medium", "in_progress")), "sess_1");
        running = Assert.Single(Read(kept));
        Assert.Equal((true, "One:High:Completed,Two:Medium:InProgress"), (running.Running, Shown(Assert.Single(running.Parts))));
    }

    [Fact]
    public void A_loads_replay_rebuilds_each_turns_latest_plan_without_duplicating_it()
    {
        for (var load = 0; load < 2; load++)
        {
            var resumed = new KeeperTranscript(folder, () => now);
            resumed.BeginReplay();
            foreach (var update in new[]
            {
                Chunk("user_message_chunk", "p0"), Plan(("A", "high", "pending")), Chunk("agent_message_chunk", "r0"), Plan(("A", "high", "completed")),
                Chunk("user_message_chunk", "p1"), Plan(("B", "low", "in_progress")),
            })
            {
                resumed.ApplyReplay(update);
            }
            resumed.CommitReplay("sess_1");
            var turns = Read(resumed);
            Assert.Equal<string>(["p0:Plan,Response", "p1:Plan"], turns.Select(t => t.Prompt!.Text + ":" + string.Join(",", t.Parts.Select(p => p.Kind))));
            Assert.Equal<string>(["A:High:Completed", "B:Low:InProgress"], turns.Select(t => Shown(t.Parts[0])));
        }
    }

    [Fact]
    public void A_plan_never_shares_its_part_id_with_a_tool_call_named_plan()
    {
        var kept = new KeeperTranscript(folder, () => now);
        kept.Begin(TurnKind.User, "plan it");
        kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "tool_call", toolCallId = "plan", title = "Plan tool", status = "completed" }));
        kept.Apply(Plan(("One", "high", "pending")));
        kept.Apply(Plan(("One", "high", "completed")));
        kept.End("sess_1");
        var parts = Assert.Single(Read(kept)).Parts;
        Assert.Equal<string>(["Tool", "Plan"], parts.Select(p => p.Kind.ToString()));
        Assert.Equal(parts.Count, parts.Select(p => p.Id).Distinct().Count());
        Assert.Equal("One:High:Completed", Shown(parts[1]));
    }

    [Fact]
    public void A_replayed_plan_only_turn_with_the_same_prompt_but_another_plan_is_not_taken_for_the_saved_one()
    {
        var kept = new KeeperTranscript(folder, () => now);
        kept.Begin(TurnKind.User, "plan it");
        kept.Apply(Plan(("A", "high", "completed")));
        kept.End("sess_1");
        Assert.Single(Read(kept));
        var resumed = new KeeperTranscript(folder, () => now);
        resumed.BeginReplay();
        foreach (var update in new[] { Chunk("user_message_chunk", "plan it"), Plan(("B", "low", "pending")) })
        {
            resumed.ApplyReplay(update);
        }
        resumed.CommitReplay("sess_1");
        var turns = Read(resumed);
        Assert.Equal<string>(["A:High:Completed", "B:Low:Pending"], turns.Select(t => Shown(Assert.Single(t.Parts))));
        Assert.NotEqual(turns[0].Id, turns[1].Id);
    }

    [Fact]
    public void A_plan_keeps_its_first_50_entries_and_each_entry_content_start_within_512_bytes_and_says_it_was_cut()
    {
        var kept = new KeeperTranscript(folder, () => now);
        kept.Begin(TurnKind.User, "plan it");
        var wide = string.Concat(Enumerable.Repeat("é", 300));
        kept.Apply(Plan([.. Enumerable.Range(0, 51).Select(i => (i == 0 ? wide : "step " + i, "low", "pending"))]));
        kept.End("sess_1");
        var part = Assert.Single(Assert.Single(Read(kept)).Parts, p => p.Kind == HistoryPartKind.Plan);
        Assert.Equal((50, "step 49", (bool?)true), (part.Plan!.Count, part.Plan[^1].Content, part.Truncated));
        Assert.Equal(string.Concat(Enumerable.Repeat("é", 256)), part.Plan[0].Content);
    }

    // A capped turn is big enough that one page holds only one, so these read every page.
    List<HistoryTurn> All(KeeperTranscript kept)
    {
        kept.Flush();
        var turns = new List<HistoryTurn>();
        for (string? before = null; ;)
        {
            var page = KeeperTranscript.Read(folder, "sess_1", before, 50);
            turns.InsertRange(0, page.Turns!);
            if ((before = page.Before) is null) { return turns; }
        }
    }

    // #9776: a capped plan cuts the turn and makes it big, yet loses no response, so its answer stays strict.
    static JsonElement Capped(string name) => Plan([.. Enumerable.Range(0, 51).Select(i => (name + string.Concat(Enumerable.Repeat("x", 511)) + i, "low", "pending"))]);

    [Fact]
    public void A_capped_plan_turn_still_needs_the_same_answer()
    {
        var kept = new KeeperTranscript(folder, () => now);
        kept.Begin(TurnKind.User, "p");
        kept.Apply(Capped("A"));
        kept.Apply(Chunk("agent_message_chunk", "OK"));
        kept.End("sess_1");
        Assert.True(Assert.Single(All(kept)).Truncated);
        var resumed = new KeeperTranscript(folder, () => now);
        resumed.BeginReplay();
        foreach (var update in new[] { Chunk("user_message_chunk", "p"), Capped("A"), Chunk("agent_message_chunk", "NOT OK") }) { resumed.ApplyReplay(update); }
        resumed.CommitReplay("sess_1");
        Assert.Equal<string>(["OK", "NOT OK"], All(resumed).Select(t => t.Parts.Single(p => p.Kind == HistoryPartKind.Response).Text!));
    }

    [Fact]
    public void Capped_plans_never_turn_a_false_overlap_into_an_overwrite()
    {
        var kept = new KeeperTranscript(folder, () => now);
        foreach (var name in new[] { "A", "B" })
        {
            kept.Begin(TurnKind.User, "p");
            kept.Apply(Capped(name));
            kept.Apply(Chunk("agent_message_chunk", "OK"));
            kept.End("sess_1");
        }
        var saved = All(kept);
        var resumed = new KeeperTranscript(folder, () => now.AddHours(1));
        resumed.BeginReplay();
        foreach (var (name, said) in new[] { ("B", "NOT OK"), ("C", "OK") })
        {
            resumed.ApplyReplay(Chunk("user_message_chunk", "p"));
            resumed.ApplyReplay(Capped(name));
            resumed.ApplyReplay(Chunk("agent_message_chunk", said));
        }
        resumed.CommitReplay("sess_1");
        var turns = All(resumed);
        Assert.Equal((saved[1].Id, saved[1].At, "OK"), (turns[1].Id, turns[1].At, turns[1].Parts.Single(p => p.Kind == HistoryPartKind.Response).Text));
        Assert.Contains(turns.Skip(2), t => t.Parts.Single(p => p.Kind == HistoryPartKind.Response).Text == "NOT OK");
    }

    [Fact]
    public void A_plan_at_exactly_50_entries_of_512_bytes_is_kept_whole_and_not_cut()
    {
        var kept = new KeeperTranscript(folder, () => now);
        kept.Begin(TurnKind.User, "plan it");
        var full = string.Concat(Enumerable.Repeat("é", 256));
        kept.Apply(Plan([.. Enumerable.Range(0, 50).Select(i => (i == 0 ? full : "step " + i, "low", "pending"))]));
        kept.End("sess_1");
        var part = Assert.Single(Assert.Single(Read(kept)).Parts, p => p.Kind == HistoryPartKind.Plan);
        Assert.Equal((50, full, (bool?)null), (part.Plan!.Count, part.Plan[0].Content, part.Truncated));
    }
}