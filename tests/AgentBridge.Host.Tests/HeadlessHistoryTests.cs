using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// #8288 row 16 (inbox-contract §11.4a): a headless session's history is its keeper's transcript; any other session's is its own.
public sealed class HeadlessHistoryTests
{
    const string Typed = "88888888-8888-4888-8888-888888888881";
    const string Headless = "88888888-8888-4888-8888-888888888882";

    [Fact]
    public async Task Session_history_serves_a_headless_sessions_kept_transcript_and_any_other_session_its_own()
    {
        using var fixture = new Fixture();
        Fixture.Append(fixture.CopilotSession(Typed, 100), Copilot.User("typed", 1), Copilot.Assistant("done", 2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        Listed(fixture, Headless, 101);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var asked = new List<(string, string?, int)>();
        var kept = new HistoryResult { Turns = [new HistoryTurn { Id = "k1", Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = "kept" } }] };
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0"))
        {
            HeadlessHistory = (id, before, limit) => { asked.Add((id, before, limit)); return id == Headless ? kept : null; },
        };
        async Task<HistoryResult> Read(string id, string? before) => (HistoryResult)(await service.HandleAsync(null!, HistoryProtocol.Op,
            JsonSerializer.SerializeToElement(new { id, before, limit = 7 }, ProtocolJson.Options)))!;

        Assert.Equal("kept", (await Read(Headless, "c")).Turns!.Single().Prompt!.Text);
        Assert.Equal("typed", (await Read(Typed, null)).Turns!.Single().Prompt!.Text);
        Assert.Equal([(Headless, "c", 7), (Typed, null, 7)], asked);
    }

    // #8316 review: a reader that is not the person gets a headless page redacted as a typed session's is.
    [Fact]
    public async Task A_headless_page_is_redacted_for_a_reader_that_is_not_the_person()
    {
        using var fixture = new Fixture();
        Listed(fixture, Headless, 101);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var question = new Question { Id = "q1", Kind = QuestionKind.Approval, Message = "run it?", AskedAt = DateTimeOffset.UnixEpoch, Input = "secret" };
        var kept = new HistoryResult
        {
            Turns = [new HistoryTurn { Id = "k1", Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Parts = [new HistoryPart { Id = "q", Kind = HistoryPartKind.Question, At = DateTimeOffset.UnixEpoch, Question = question }] }],
        };
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0")) { HeadlessHistory = (_, _, _) => kept };
        var page = (HistoryResult)(await service.HandleAsync(null!, HistoryProtocol.Op, JsonSerializer.SerializeToElement(new { id = Headless }, ProtocolJson.Options)))!;
        Assert.Null(page.Turns!.Single().Parts.Single().Question!.Input);
    }

    // #8316 review: a session discovery no longer lists is missing, as session.get says, though its keeper kept a transcript.
    [Fact]
    public async Task A_session_no_longer_listed_is_missing_though_its_keeper_kept_a_transcript()
    {
        using var fixture = new Fixture();
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var asked = 0;
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0")) { HeadlessHistory = (_, _, _) => { asked++; return Kept(); } };
        var page = (HistoryResult)(await service.HandleAsync(null!, HistoryProtocol.Op, JsonSerializer.SerializeToElement(new { id = Headless }, ProtocolJson.Options)))!;
        Assert.True(page.Missing);
        Assert.Null(page.Turns);
        Assert.Equal(0, asked);
    }

    // #8316 review: the keeper's transcript is read off the relay's dispatcher, which serves every peer's frames.
    [Fact]
    public async Task The_kept_transcript_is_read_off_the_callers_thread()
    {
        using var fixture = new Fixture();
        Listed(fixture, Headless, 101);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        using var reading = new ManualResetEventSlim();
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0"))
        {
            HeadlessHistory = (_, _, _) => { reading.Wait(TimeSpan.FromSeconds(5)); return Kept(); },
        };
        var pending = service.HandleAsync(null!, HistoryProtocol.Op, JsonSerializer.SerializeToElement(new { id = Headless }, ProtocolJson.Options));
        Assert.False(pending.IsCompleted);
        reading.Set();
        Assert.Equal("kept", ((HistoryResult)(await pending.WaitAsync(TimeSpan.FromSeconds(10)))!).Turns!.Single().Prompt!.Text);
    }

    // #10386: the keeper names a turn apart from activity.turn, so the newest page's last turn says activity's id when it is activity's prompt.
    [Fact]
    public async Task The_newest_pages_last_turn_says_activitys_id_when_it_has_activitys_prompt()
    {
        using var fixture = new Fixture();
        Listed(fixture, Headless, 101);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var live = source.Get(Headless)!.Activity.Turn;
        Assert.NotNull(live);
        HistoryTurn Turn(string id, string text, bool? cut = null) => new() { Id = id, Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = text, Truncated = cut } };
        var kept = new HistoryResult();
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0")) { HeadlessHistory = (_, _, _) => kept };
        async Task<string> Read(string? before = null) => string.Join(",", ((HistoryResult)(await service.HandleAsync(null!, HistoryProtocol.Op,
            JsonSerializer.SerializeToElement(new { id = Headless, before }, ProtocolJson.Options)))!).Turns!.Select(t => t.LiveId ?? "-"));

        kept = new() { Turns = [Turn("k1", "own"), Turn("k2", "own\r\n")] };
        Assert.Equal($"-,{live}", await Read());
        Assert.Equal("-,-", await Read("k3"));
        kept = new() { Turns = [Turn("k1", "ow", cut: true)] };
        Assert.Equal(live, await Read());
        kept = new() { Turns = [Turn("k1", "own"), Turn("k2", "other")] };
        Assert.Equal("-,-", await Read());
        kept = new() { Turns = [Turn("k1", "ow")] };
        Assert.Equal("-", await Read());
    }

    // Q35 (#10719): activity's prompt is the start of the keeper's only when the host cut it, not when it is whole and merely long.
    [Theory]
    [InlineData(-4)]
    [InlineData(0)]
    public async Task A_whole_long_prompt_is_not_the_start_of_a_longer_kept_one(int under)
    {
        using var fixture = new Fixture();
        var whole = new string('a', Limits.UserMessage + under);
        Listed(fixture, Headless, 101, whole);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var live = source.Get(Headless)!.Activity.Turn;
        HistoryTurn Turn(string text) => new() { Id = "k1", Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = text } };
        var kept = new HistoryResult();
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0")) { HeadlessHistory = (_, _, _) => kept };
        async Task<string?> Read() => ((HistoryResult)(await service.HandleAsync(null!, HistoryProtocol.Op,
            JsonSerializer.SerializeToElement(new { id = Headless }, ProtocolJson.Options)))!).Turns![0].LiveId;

        kept = new() { Turns = [Turn(whole + "b")] };
        Assert.Null(await Read());
        kept = new() { Turns = [Turn(whole)] };
        Assert.Equal(live, await Read());
    }

    [Fact]
    public async Task A_prompt_the_host_cut_is_the_start_of_the_kept_one()
    {
        using var fixture = new Fixture();
        var full = new string('a', Limits.UserMessage) + "tail";
        Listed(fixture, Headless, 101, full);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var live = source.Get(Headless)!.Activity.Turn;
        Assert.NotEqual(full, source.Get(Headless)!.Activity.UserMessage);
        var kept = new HistoryResult { Turns = [new HistoryTurn { Id = "k1", Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = full } }] };
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0")) { HeadlessHistory = (_, _, _) => kept };
        var page = (HistoryResult)(await service.HandleAsync(null!, HistoryProtocol.Op, JsonSerializer.SerializeToElement(new { id = Headless }, ProtocolJson.Options)))!;
        Assert.Equal(live, page.Turns![0].LiveId);
    }

    // Q35 (#10719): the keeper names its turn's replies by place, so the page names them by the ids activity gives them, in order, the latest with
    // activity's whole words: a reply the keeper has only begun is that reply, and two replies of the same words stay two.
    [Fact]
    public async Task The_live_turns_replies_are_named_by_place_as_activity_names_them()
    {
        using var fixture = new Fixture();
        Listed(fixture, Headless, 101, "own", Copilot.Assistant("same", 2, tools: ["c1"]), Copilot.ToolStart("c1", "powershell", new { }, 3), Copilot.Assistant("same, and more", 4));
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var activity = source.Get(Headless)!.Activity;
        HistoryPart Reply(string id, string text) => new() { Id = id, Kind = HistoryPartKind.Response, At = DateTimeOffset.UnixEpoch, Text = text };
        var tool = new HistoryPart { Id = "c1", Kind = HistoryPartKind.Tool, At = DateTimeOffset.UnixEpoch, Tool = new ToolCall { Id = "c1", Name = "powershell", Status = ToolStatus.Done, StartedAt = DateTimeOffset.UnixEpoch } };
        var kept = new HistoryResult();
        var service = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0")) { HeadlessHistory = (_, _, _) => kept };
        async Task<IReadOnlyList<HistoryPart>> Read() => ((HistoryResult)(await service.HandleAsync(null!, HistoryProtocol.Op,
            JsonSerializer.SerializeToElement(new { id = Headless }, ProtocolJson.Options)))!).Turns![0].Parts;
        HistoryTurn Turn(params HistoryPart[] parts) => new() { Id = "k1", Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = "own" }, Parts = parts };

        kept = new() { Turns = [Turn(Reply("r1", "same"), tool, Reply("r3", "same"))] };
        var parts = await Read();
        Assert.Equal(activity.ResponseId, parts[2].Id);
        Assert.Equal("same, and more", parts[2].Text);
        Assert.NotEqual("r1", parts[0].Id);
        Assert.NotEqual(parts[0].Id, parts[2].Id);
        kept = new() { Turns = [Turn(Reply("r1", "same"))] };
        Assert.Equal(parts[0].Id, (await Read()).Single().Id);
        kept = new() { Turns = [Turn(Reply("r1", "same"), tool, Reply("r3", "same"), Reply("r4", "?"))] };
        // More replies than activity's: only one of a main reply's exact words is named, the later of two (#10793 review).
        Assert.Equal(["r1", "c1", activity.ReplyIds![0]!, "r4"], (await Read()).Select(p => p.Id));
    }

    // #10386: a steer (an inbox delivery) the runtime took mid-turn starts activity's next turn, so the page names the keeper's steer turn
    // as activity's, holding what was said after it: the reply is drawn once, under the steer, not also above it in the turn it went into.
    [Fact]
    public void A_steer_taken_mid_turn_is_the_live_turn_and_holds_its_reply()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "transcripts-" + Guid.NewGuid().ToString("N"));
        try
        {
            var now = DateTimeOffset.UnixEpoch;
            JsonElement Chunk(string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text } });
            var kept = new AgentBridge.Inbox.Keeper.KeeperTranscript(folder, () => now);
            kept.Begin(TurnKind.User, "own");
            kept.Apply(Chunk("before"));
            kept.Steered("sess_1", "From: S59\n\nsteer", UserMessageFrom.Agent);
            now = now.AddSeconds(2);
            kept.Apply(Chunk("after"), "sess_1");
            kept.Flush();
            var activity = new Activity { Turn = "t2", UserMessage = "From: S59\n\nsteer", ResponseTurn = "t2", ResponseId = "e1", ReplyIds = ["e1"], Response = "after" };
            var page = SessionService.Live(AgentBridge.Inbox.Keeper.KeeperTranscript.Read(folder, "sess_1", null, 20), activity).Turns!;
            Assert.Equal([null, "t2"], page.Select(t => t.LiveId));
            Assert.Equal<string?>(["before"], page[0].Parts.Select(p => p.Text));
            Assert.Equal([("e1", "after")], page[1].Parts.Select(p => (p.Id, p.Text)));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // A person's message typed while the turn runs is steered in: it is the person's own prompt, never a notification, and the live turn
    // even when the runtime's record of it adds a line for each attached file, so a client draws it once, as the person's.
    [Fact]
    public void A_persons_steer_with_a_file_is_the_persons_live_turn()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "transcripts-" + Guid.NewGuid().ToString("N"));
        try
        {
            var kept = new AgentBridge.Inbox.Keeper.KeeperTranscript(folder, () => DateTimeOffset.UnixEpoch);
            kept.Begin(TurnKind.User, "own");
            kept.Steered("sess_1", "what is the state?", null);
            kept.End("sess_1");
            kept.Flush();
            var activity = new Activity { Turn = "t2", UserMessage = "what is the state?\n[Resource link: file:///C:/a/attachments/1-image.png]\r\n" };
            var steer = SessionService.Live(AgentBridge.Inbox.Keeper.KeeperTranscript.Read(folder, "sess_1", null, 20), activity).Turns![^1];
            Assert.Equal((TurnKind.User, (UserMessageFrom?)null, "t2"), (steer.Kind, steer.Prompt!.From, steer.LiveId));
            Assert.Null(SessionService.Live(new HistoryResult { Turns = [steer with { LiveId = null }] }, activity with { UserMessage = "[Resource link: file:///a.png]\nwhat is the state?" }).Turns![0].LiveId);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // #10776 review: the host cuts activity's prompt to its limit, which can end it partway through a file's line; only that line goes,
    // and words that differ before the cut never match.
    [Theory]
    [InlineData(2010)]
    [InlineData(2042)]
    public void A_prompt_cut_partway_through_a_files_line_is_still_the_kept_one(int length)
    {
        var words = new string('a', length);
        var said = Limits.KeepStart(words + "\n[Resource link: file:///C:/a/attachments/1-image.png]", Limits.UserMessage)!;
        Assert.DoesNotContain("]", said);
        var activity = new Activity { Turn = "t", UserMessage = said, UserMessageCut = true };
        HistoryResult Page(string text) => new() { Turns = [new HistoryTurn { Id = "k1", Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = text } }] };
        Assert.Equal("t", SessionService.Live(Page(words), activity).Turns![0].LiveId);
        Assert.Null(SessionService.Live(Page("b" + words[1..]), activity).Turns![0].LiveId);
    }

    static HistoryTurn Said(string id, string prompt, params string[] replies) => new()
    {
        Id = id, Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = prompt },
        Parts = [.. replies.Select((r, i) => new HistoryPart { Id = $"r{i}", Kind = HistoryPartKind.Response, At = DateTimeOffset.UnixEpoch, Text = r })],
    };

    // #10719 review: a reply skimmed is the main agent's own; one whose whole words the host lacks is not the live one finished.
    [Fact]
    public void The_live_reply_takes_the_main_agents_own_words_and_none_it_lacks()
    {
        var activity = new Activity { Turn = "t", UserMessage = "own", ResponseTurn = "t", ResponseId = "e2", ReplyIds = ["e2"], Own = new OwnActivity { Response = "whole reply" } };
        var part = SessionService.Live(new HistoryResult { Turns = [Said("k1", "own", "whole")] }, activity).Turns![0].Parts.Single();
        Assert.Equal(("e2", "whole reply"), (part.Id, part.Text));
        part = SessionService.Live(new HistoryResult { Turns = [Said("k1", "own", "whole")] }, activity with { Own = null }).Turns![0].Parts.Single();
        Assert.Equal(("r0", "whole"), (part.Id, part.Text));
    }

    // #10719 review: the live reply's whole words can outgrow the page the keeper fitted; it then holds the newest turns that fit.
    [Fact]
    public void A_page_its_live_reply_outgrows_holds_its_newest_turns_that_fit()
    {
        var turns = Enumerable.Range(0, 30).Select(i => Said($"o{i}", new string('p', 4000))).Append(Said("k9", "own", "w")).Reverse().ToList();
        var page = new HistoryResult { Turns = [.. turns.Take(HistoryBudget.FitsInPage(turns)).Reverse()], Before = "o0" };
        var activity = new Activity { Turn = "t", UserMessage = "own", ResponseTurn = "t", ResponseId = "e2", ReplyIds = ["e2"], Response = new string('w', Limits.Response) };
        var live = SessionService.Live(page, activity);
        Assert.Equal(new string('w', Limits.Response), live.Turns![^1].Parts.Single().Text);
        Assert.Equal(live.Turns.Count, HistoryBudget.FitsInPage([.. live.Turns.Reverse()]));
        Assert.True(live.Turns.Count < page.Turns.Count);
        Assert.Equal(live.Turns[0].Id, live.Before);
    }

    // Q35 R2 (#10719): the keeper joins replies with no tool between them into one part, which no reply's id names.
    [Fact]
    public async Task Replies_the_keeper_joined_are_not_named_by_place()
    {
        using var fixture = new Fixture();
        Listed(fixture, Headless, 102, "own", Copilot.Assistant("one", 2), Copilot.Assistant("two", 3));
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var part = SessionService.Live(new HistoryResult { Turns = [Said("k1", "own", "one two")] }, source.Get(Headless)!.Activity).Turns![0].Parts.Single();
        Assert.Equal(("r0", "one two"), (part.Id, part.Text));
    }

    // S59: the keeper's turn also holds what a delegate said (the runtime streams its words as the session's), so it has more replies than
    // the main agent wrote. The main agent's reply is still named as activity names it, and the delegate's words keep the keeper's name.
    [Fact]
    public async Task A_reply_is_named_as_activity_names_it_when_the_keeper_also_holds_a_delegates_words()
    {
        using var fixture = new Fixture();
        Listed(fixture, Headless, 103, "grade these", Copilot.Assistant("", 2, tools: ["w1"]), Copilot.TurnEnd(3), Copilot.TurnStart(4),
            Copilot.User("fix these", 5, agentId: "sub"), Copilot.TurnStart(5, agentId: "sub"), Copilot.Assistant("Found 3 more problems.", 6),
            Copilot.TurnEnd(7), Copilot.Assistant("Tests first.", 8, agentId: "sub"));
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var activity = source.Get(Headless)!.Activity;
        var parts = SessionService.Live(new HistoryResult { Turns = [Said("k1", "grade these", "Found 3 more problems.", "Tests first.")] }, activity)
            .Turns![0].Parts.Select(p => (p.Id, p.Text));
        Assert.Equal([(activity.ResponseId!, "Found 3 more problems."), ("r1", "Tests first.")], parts);
    }

    static Activity MainSaid(params string[] replies) => new()
    {
        Turn = "t", UserMessage = "own", ResponseTurn = "t", ResponseId = $"m{replies.Length}", ReplyIds = [.. replies.Select((_, i) => $"m{i + 1}")],
        Response = replies[^1], ReplyPrints = [.. replies.Select(AgentBridge.Host.Core.Parsing.SessionState.PrintOf)],
    };

    static List<(string Id, string? Text)> Replies(HistoryTurn kept, Activity activity) => [.. SessionService.Live(new HistoryResult { Turns = [kept] }, activity)
        .Turns![0].Parts.Where(p => p.Kind == HistoryPartKind.Response).Select(p => (p.Id, p.Text))];

    // #10793 review: a delegate's early reply of the same words as a later main one loses to it, so the main reply before that is named too.
    [Fact]
    public void A_delegates_early_reply_of_a_main_replys_words_does_not_take_its_name()
    {
        Assert.Equal([("r0", "Done."), ("m1", "First"), ("m2", "Done.")], Replies(Kept("Done.", "First", "Done."), MainSaid("First", "Done.")));
    }

    // #10793 review: a delegate's reply after the main agent's, of the same words, still leaves each main reply named once and no words lost.
    [Fact]
    public void A_delegates_later_reply_of_a_main_replys_words_leaves_each_main_reply_named_once()
    {
        var replies = Replies(Kept("First", "Done.", "Done."), MainSaid("First", "Done."));
        Assert.Equal(["First", "Done.", "Done."], replies.Select(r => r.Text));
        Assert.Equal(("m1", "First"), replies[0]);
        Assert.Single(replies, r => r.Id == "m2");
        Assert.Equal(3, replies.Select(r => r.Id).Distinct().Count());
    }

    // #10793 review: a completed final main reply over the keeper's limit is named too, keeping the keeper's end of it and its cut.
    [Fact]
    public void A_final_main_reply_over_the_keepers_limit_is_named_and_stays_cut()
    {
        var longer = string.Concat(Enumerable.Repeat("long words ", 2000)) + "end.";
        var end = Limits.KeepEnd(longer, HistoryLimits.Response).Text!;
        var turn = Kept("Delegate said.", end);
        turn = turn with { Parts = [.. turn.Parts.Select(p => p.Text == end ? p with { Truncated = true } : p)] };
        var activity = MainSaid(longer) with { Response = end, ResponseTruncated = true };
        var part = SessionService.Live(new HistoryResult { Turns = [turn] }, activity).Turns![0].Parts.Single(p => p.Text == end);
        Assert.Equal(("m1", true), (part.Id, part.Truncated == true));
        Assert.Equal(("r0", "Delegate said."), Replies(turn, activity)[0]);
    }

    static HistoryTurn Kept(params string[] replies) => Said("k1", "own", replies) with
    {
        Parts = [.. Said("k1", "own", replies).Parts.SelectMany((p, i) => new[] { p, new HistoryPart { Id = $"c{i}", Kind = HistoryPartKind.Tool, At = p.At } })],
    };

    // Q42 on #10793: a delegate's reply that ends as the main agent's does is not the main agent's.
    [Fact]
    public void A_delegates_reply_ending_as_the_main_agents_does_keeps_its_name_and_words()
    {
        var parts = SessionService.Live(new HistoryResult { Turns = [Kept("Delegate finished: Done.", "Done.")] }, MainSaid("Done."))
            .Turns![0].Parts.Where(p => p.Kind == HistoryPartKind.Response).Select(p => (p.Id, p.Text));
        Assert.Equal([("r0", "Delegate finished: Done."), ("m1", "Done.")], parts);
    }

    // A delegate's reply of the very same words as the main agent's: one of them is named as activity names it, and no words are lost.
    [Fact]
    public void A_delegates_reply_of_the_main_agents_very_words_names_one_and_loses_none()
    {
        var parts = SessionService.Live(new HistoryResult { Turns = [Kept("Done.", "Done.")] }, MainSaid("Done."))
            .Turns![0].Parts.Where(p => p.Kind == HistoryPartKind.Response).ToList();
        Assert.Equal(["Done.", "Done."], parts.Select(p => p.Text));
        Assert.Single(parts, p => p.Id == "m1");
        Assert.Equal(2, parts.Select(p => p.Id).Distinct().Count());
    }

    // #10793 review: a completed main reply over the keeper's limit holds only its end there; it and a later short one are still named.
    [Fact]
    public async Task A_main_reply_over_the_keepers_limit_and_a_later_one_are_both_named()
    {
        var longer = string.Concat(Enumerable.Repeat("long words ", 2000)) + "end.";
        using var fixture = new Fixture();
        Listed(fixture, Headless, 104, "own", Copilot.Assistant(longer, 2, tools: ["a"]), Copilot.Assistant("Delegate said.", 3, agentId: "sub"),
            Copilot.Assistant("Short.", 4));
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var activity = source.Get(Headless)!.Activity;
        var kept = Limits.KeepEnd(longer, HistoryLimits.Response).Text!;
        var parts = SessionService.Live(new HistoryResult { Turns = [Kept(kept, "Delegate said.", "Short.")] }, activity)
            .Turns![0].Parts.Where(p => p.Kind == HistoryPartKind.Response).Select(p => (p.Id, p.Text)).ToList();
        Assert.Equal([(activity.ReplyIds![0]!, kept), ("r1", "Delegate said."), (activity.ResponseId!, "Short.")], parts);
    }

    // Q35 R2 (#10719): a turn the live reply outgrows is cut, and the page says it is partial.
    [Fact]
    public void A_turn_its_live_reply_outgrows_makes_the_page_partial()
    {
        var activity = new Activity { Turn = "t", UserMessage = "own", ResponseTurn = "t", ResponseId = "e3", ReplyIds = ["e1", "e2", "e3"], Response = new string('w', Limits.Response) };
        var live = SessionService.Live(new HistoryResult { Turns = [Said("k1", "own", new string('a', 16000), new string('b', 16000), "w")], Start = new() }, activity);
        Assert.True(live.Turns![0].Truncated);
        Assert.True(live.Partial);
    }

    static void Listed(Fixture fixture, string id, int pid, string said = "own", params string[] replies)
    {
        Fixture.Append(fixture.CopilotSession(id, pid), [Copilot.User(said, 1), .. replies, Copilot.TurnEnd(9)]);
        fixture.Processes.Run(AgentKind.Copilot, pid);
    }

    static HistoryResult Kept() => new() { Turns = [new HistoryTurn { Id = "k1", Kind = TurnKind.User, At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = "kept" } }] };
}