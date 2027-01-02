using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Xunit;

// #1628: every turn the person starts stays its own entry, in order, whether the live session said it
// first or a page did.
public sealed class SessionHistoryRepliesTests
{
    static readonly DateTimeOffset T0 = new(2026, 11, 9, 20, 0, 0, TimeSpan.Zero);

    static HistoryTurn Turn(int n) => new() { Id = $"t{n}", At = T0.AddSeconds(n * 2), Prompt = new HistoryPrompt { Text = $"ok {n}" } };

    static FakeHost Serving(Func<int> count)
    {
        var host = new FakeHost();
        host.Capabilities.Add(HistoryProtocol.Capability);
        host.On(HistoryProtocol.Op, (JsonElement d) =>
        {
            var end = count();
            var from = Math.Max(0, end - HistoryLimits.DefaultTurns);
            return new HistoryResult { Turns = [.. Enumerable.Range(from + 1, end - from).Select(Turn)], Start = new HistoryStart { At = T0 } };
        });
        return host;
    }

    static async Task<SessionHistory> OpenAsync(FakeHost host)
    {
        host.Start();
        var connection = host.Connect();
        await connection.WhenConnectedAsync().WaitAsync(FakeHost.Patience);
        return new SessionHistory(connection, "s1");
    }

    static int[] Numbers(SessionHistory h) => [.. h.Turns.Select(t => int.Parse(t.Id[1..]))];

    static Session Snapshot(string turn, string prompt, string? reply = null, string? answered = null, int seconds = 0, UserMessageFrom? from = null) =>
        Make.Session(updated: T0.AddSeconds(seconds)) with
        {
            Activity = new Activity { Turn = turn, UserMessage = prompt, UserMessageFrom = from, Response = reply, ResponseTurn = answered },
        };

    static SessionCardViewModel Card(HostConnection connection, Session session) =>
        new(session, new CardContext
        {
            Host = connection, Deliveries = new Deliveries(connection, new LockedDispatcher()),
            Folds = new FoldStore(null), Capabilities = () => connection.Capabilities,
        });

    static HistoryTurn Notice(string id, string text, int seconds) => new()
    {
        Id = id, At = T0.AddSeconds(seconds), Kind = TurnKind.Notification,
        Prompt = new HistoryPrompt { Text = "Command finished", From = UserMessageFrom.Notification },
        Parts = [new HistoryPart { Id = id + ":reply", At = T0.AddSeconds(seconds + 1), Kind = HistoryPartKind.Response, Text = text }],
    };

    // #3649: a reply with no id may update only an id-less last part; if the last reply part has an id, it starts a new part.
    static Session Said(string? id, string text) =>
        Snapshot("t1", "Question", text, "t1") with { Activity = Snapshot("t1", "Question", text, "t1").Activity with { ResponseId = id } };

    static string[] Replies(SessionHistory history) =>
        [.. history.Turns.Single(t => t.Id == "t1").Parts.Where(p => p.Kind == HistoryPartKind.Response).Select(p => p.Text ?? "")];

    [Fact]
    public async Task An_id_less_reply_after_an_identified_one_is_a_new_part_never_a_rewrite_of_it()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(Said("a", "First reply."));
        history.Observe(Said(null, "Second reply."));
        Assert.Equal(["First reply.", "Second reply."], Replies(history));
        Assert.Equal(["a"], history.Turns.Single().Parts.Where(p => p.Kind == HistoryPartKind.Response).Select(p => p.Id).Take(1));
    }

    [Fact]
    public async Task Id_less_streaming_updates_stay_in_one_part()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(Said(null, "Par"));
        history.Observe(Said(null, "Partial answer"));
        Assert.Equal(["Partial answer"], Replies(history));
    }

    static Session SaidRef(string? id, string text, string? reference) =>
        Said(id, text) with { Activity = Said(id, text).Activity with { ResponseRef = reference } };

    [Theory]
    [InlineData(null)]
    [InlineData("r1")]
    public async Task The_current_card_renders_all_ref_identified_replies_while_history_omits_its_live_turn(string? reference)
    {
        await using var connection = HostConnection.ForProfile("not-connected", new LockedDispatcher());
        var card = Card(connection, SaidRef(null, "First", reference));
        try
        {
            _ = card.Stored;
            card.Update(SaidRef(null, "First", "r1"));
            card.Update(SaidRef(null, "Second", "r2"));
            Assert.Equal(["First", "Second"], Replies(card.Stored!));
            Assert.Empty(HistoryDraw.Rows(card.Stored!.Turns, card.UserMessage, liveTurn: card.LiveTurn));
            Assert.Equal("First\n\nSecond", card.Response);
            card.Update(SaidRef(null, "Second grows", "r2"));
            Assert.Equal("First\n\nSecond grows", card.Response);
            card.Update(SaidRef(null, "Legacy", null));
            Assert.Equal(["First", "Legacy"], Replies(card.Stored));
            Assert.Equal("Legacy", card.Response);
        }
        finally { card.Detach(); }
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData("First reply.", "Second reply, after the tools.")]
    [InlineData("Done.", "Done.")]
    public async Task Different_refs_are_two_replies_even_with_equal_words_and_the_same_ref_replays_or_grows_in_place(string first, string second)
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(SaidRef(null, first, "r1"));
        history.Observe(SaidRef(null, second, "r2"));
        Assert.Equal([first, second], Replies(history));
        Assert.Equal(2, history.Turns.Single().Parts.Select(p => p.Id).Distinct().Count());
        history.Observe(SaidRef(null, second, "r2"));
        Assert.Equal([first, second], Replies(history));
        history.Observe(SaidRef(null, second + " And a little more.", "r2"));
        Assert.Equal([first, second + " And a little more."], Replies(history));
    }
    [Fact]
    [Trait("Category", "Network")]
    public async Task Without_a_response_ref_an_id_less_reply_is_the_legacy_single_slot_as_before()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(SaidRef(null, "Partial", null));
        history.Observe(SaidRef(null, "Complete answer", null));
        Assert.Equal(["Complete answer"], Replies(history));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_response_ref_changes_nothing_for_a_reply_that_has_an_id()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(SaidRef("a", "one", "r1"));
        history.Observe(SaidRef("a", "one two", "r2"));
        Assert.Equal(["one two"], Replies(history));
        history.Observe(SaidRef("b", "Another", "r2"));
        Assert.Equal(["one two", "Another"], Replies(history));
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData("")]
    [InlineData(" More.")]
    public async Task A_live_part_seen_without_a_ref_is_updated_by_the_first_reply_that_has_one_and_then_a_new_ref_is_a_new_part(string suffix)
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(SaidRef(null, "First reply, as an older host said it.", null));
        history.Observe(SaidRef(null, "First reply, as an older host said it." + suffix, "r1"));
        Assert.Equal(["First reply, as an older host said it." + suffix], Replies(history));
        history.Observe(SaidRef(null, "A different reply.", "r2"));
        Assert.Equal(["First reply, as an older host said it." + suffix, "A different reply."], Replies(history));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_page_that_stores_both_id_less_replies_keeps_each_once_under_its_own_id()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(SaidRef(null, "First reply.", "r1"));
        history.Observe(SaidRef(null, "Second reply, after the tools.", "r2"));
        host.On(HistoryProtocol.Op, (JsonElement d) => new HistoryResult
        {
            Turns = [new HistoryTurn { Id = "t1", At = T0, Prompt = new HistoryPrompt { Text = "Question" }, Parts = [
                new HistoryPart { Id = "a", Kind = HistoryPartKind.Response, Text = "First reply.", At = T0 },
                new HistoryPart { Id = "b", Kind = HistoryPartKind.Response, Text = "Second reply, after the tools.", At = T0.AddSeconds(1) }] }],
            Start = new HistoryStart { At = T0 },
        });
        await history.LoadNewestAsync();
        Assert.Equal(["a", "b"], history.Turns.Single(t => t.Id == "t1").Parts.Where(p => p.Kind == HistoryPartKind.Response).Select(p => p.Id));
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData("r2", "Second grows", "First\n\nSecond grows", false)]
    [InlineData("r3", "Second", "First\n\nSecond\n\nSecond", false)]
    [InlineData("r2", "Cut", "First\n\nSecond", true)]
    public async Task Adopted_reply_refs_distinguish_streaming_growth_from_a_new_reply_with_the_same_words(string reference, string text, string expected, bool truncated)
    {
        await using var host = Serving(() => 0);
        host.Start();
        await using var connection = host.Connect();
        await connection.WhenConnectedAsync().WaitAsync(FakeHost.Patience);
        var card = Card(connection, SaidRef(null, "First", "r1"));
        try
        {
            _ = card.Stored;
            card.Update(SaidRef(null, "Second", "r2"));
            host.On(HistoryProtocol.Op, _ => new HistoryResult { Turns = [new HistoryTurn { Id = "t1", At = T0, Parts = [
                new HistoryPart { Id = "a", Kind = HistoryPartKind.Response, Text = "First", At = T0 },
                new HistoryPart { Id = "b", Kind = HistoryPartKind.Response, Text = "Second", At = T0.AddSeconds(1) }] }] });
            await card.Stored!.LoadNewestAsync();
            var update = SaidRef(null, text, reference);
            card.Update(update with { Activity = update.Activity with { ResponseTruncated = truncated } });
            Assert.Equal(expected.Split("\n\n"), Replies(card.Stored));
            Assert.Equal(expected, card.Response);
            Assert.Equal(["a", "b"], card.Stored.Turns.Single().Parts.Take(2).Select(p => p.Id));
        }
        finally { card.Detach(); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task The_card_shows_replies_only_up_to_the_current_ref_when_history_stores_a_later_one()
    {
        await using var host = Serving(() => 0);
        host.Start();
        await using var connection = host.Connect();
        await connection.WhenConnectedAsync().WaitAsync(FakeHost.Patience);
        var card = Card(connection, SaidRef(null, "First", "r1"));
        try
        {
            _ = card.Stored;
            card.Update(SaidRef(null, "Second", "r2"));
            host.On(HistoryProtocol.Op, _ => new HistoryResult { Turns = [new HistoryTurn { Id = "t1", At = T0, Parts = [
                new HistoryPart { Id = "a", Kind = HistoryPartKind.Response, Text = "First", At = T0 },
                new HistoryPart { Id = "b", Kind = HistoryPartKind.Response, Text = "Second", At = T0.AddSeconds(1) },
                new HistoryPart { Id = "c", Kind = HistoryPartKind.Response, Text = "Deferred", At = T0.AddSeconds(2) }] }] });
            await card.Stored!.LoadNewestAsync();
            card.Update(SaidRef(null, "Second", "r2"));
            Assert.Equal("First\n\nSecond", card.Response);
        }
        finally { card.Detach(); }
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData("r2")]
    [InlineData(null)]
    public async Task The_card_shows_identified_replies_only_up_to_the_current_one_when_history_stores_a_later_one(string? reference)
    {
        await using var host = Serving(() => 0);
        host.Start();
        await using var connection = host.Connect();
        await connection.WhenConnectedAsync().WaitAsync(FakeHost.Patience);
        var card = Card(connection, SaidRef("a", "First", reference is null ? null : "r1"));
        try
        {
            _ = card.Stored;
            card.Update(SaidRef("b", "Second", reference));
            host.On(HistoryProtocol.Op, _ => new HistoryResult { Turns = [new HistoryTurn { Id = "t1", At = T0, Parts = [
                new HistoryPart { Id = "a", Kind = HistoryPartKind.Response, Text = "First", At = T0 },
                new HistoryPart { Id = "b", Kind = HistoryPartKind.Response, Text = "Second", At = T0.AddSeconds(1) },
                new HistoryPart { Id = "c", Kind = HistoryPartKind.Response, Text = "Deferred", At = T0.AddSeconds(2) }] }] });
            await card.Stored!.LoadNewestAsync();
            card.Update(SaidRef("b", "Second", reference));
            Assert.Equal("First\n\nSecond", card.Response);
        }
        finally { card.Detach(); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_current_ref_the_adopted_page_does_not_hold_shows_the_live_reply_not_later_stored_ones()
    {
        await using var host = Serving(() => 0);
        host.Start();
        await using var connection = host.Connect();
        await connection.WhenConnectedAsync().WaitAsync(FakeHost.Patience);
        var card = Card(connection, SaidRef(null, "First", "r1"));
        try
        {
            _ = card.Stored;
            host.On(HistoryProtocol.Op, _ => new HistoryResult { Turns = [new HistoryTurn { Id = "t1", At = T0, Truncated = true, Parts = [
                new HistoryPart { Id = "a", Kind = HistoryPartKind.Response, Text = "First, as stored", At = T0 },
                new HistoryPart { Id = "c", Kind = HistoryPartKind.Response, Text = "Deferred", At = T0.AddSeconds(2) }] }] });
            await card.Stored!.LoadNewestAsync();
            Assert.Equal("", card.Stored.RepliesFor("t1", "r1"));
            Assert.Equal("First", card.Response);
        }
        finally { card.Detach(); }
    }

    // Replies observed while a page request is held run before the page is merged.
    static async Task LoadWhileSaying(FakeHost host, SessionHistory history, HistoryTurn page, Action during)
    {
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HistoryProtocol.Op, async _ => {
            captured.TrySetResult();
            await release.Task;
            return new HistoryResult { Turns = [page] };
        });
        var loading = history.LoadNewestAsync();
        try
        {
            await captured.Task.WaitAsync(FakeHost.Patience);
            during();
            release.SetResult();
            await loading;
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_ref_only_reply_that_grows_into_two_stored_replies_during_a_page_request_is_not_duplicated()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(SaidRef(null, "One", "r1"));
        await LoadWhileSaying(host, history, new HistoryTurn { Id = "t1", At = T0, Parts = [
            new HistoryPart { Id = "a", Kind = HistoryPartKind.Response, Text = "One", At = T0 },
            new HistoryPart { Id = "b", Kind = HistoryPartKind.Response, Text = "Two", At = T0.AddSeconds(1) }] },
            () => history.Observe(SaidRef(null, "One\n\nTwo", "r1")));
        Assert.Equal(["One", "Two"], Replies(history));
        Assert.Equal("One\n\nTwo", history.RepliesFor("t1", "r1"));
        history.Observe(SaidRef(null, "Next", "r2"));
        Assert.Equal(["One", "Two", "Next"], Replies(history));
        Assert.Equal("One\n\nTwo\n\nNext", history.RepliesFor("t1", "r2"));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_ref_only_reply_promoted_and_grown_during_a_page_request_takes_the_page_time_so_a_truncated_update_cannot_cut_it()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(SaidRef(null, "Done.", "r1"));
        await LoadWhileSaying(host, history, new HistoryTurn { Id = "t1", At = T0, Parts = [
            new HistoryPart { Id = "a", Kind = HistoryPartKind.Response, Text = "Done.", At = T0 }] },
            () => history.Observe(SaidRef("a", "Done. More.", "r1")));
        Assert.Equal(["Done. More."], Replies(history));
        Assert.Equal(T0, history.Turns.Single().Parts.Single(p => p.Id == "a").At);
        var cut = SaidRef("a", "Cut", "r1");
        history.Observe(cut with { Activity = cut.Activity with { ResponseTruncated = true } });
        Assert.Equal(["Done. More."], Replies(history));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_identified_reply_keeps_its_ref_so_an_id_less_reply_is_told_apart_or_updates_it()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(SaidRef("a", "Done.", "r1"));
        history.Observe(SaidRef(null, "Done.", "r2"));
        Assert.Equal(["Done.", "Done."], Replies(history));

        await using var other = Serving(() => 0);
        var same = await OpenAsync(other);
        same.Observe(SaidRef("a", "Done.", "r1"));
        same.Observe(SaidRef(null, "Done. More.", "r1"));
        Assert.Equal(["Done. More."], Replies(same));
        Assert.Equal(["a"], same.Turns.Single().Parts.Select(p => p.Id));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_ref_only_reply_that_gains_its_id_is_promoted_not_duplicated()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(SaidRef(null, "Done.", "r1"));
        history.Observe(SaidRef("a", "Done.", "r1"));
        Assert.Equal(["Done."], Replies(history));
        Assert.Equal(["a"], history.Turns.Single().Parts.Select(p => p.Id));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_live_slot_freed_at_the_reply_cap_is_not_reused_while_a_page_request_holds_its_old_meaning()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        for (var n = 1; n <= HistoryLimits.TextsPerTurn; n++) { history.Observe(SaidRef(null, $"Reply {n}", $"r{n}")); }
        var page = new HistoryTurn { Id = "t1", At = T0, Parts = [.. Enumerable.Range(1, HistoryLimits.TextsPerTurn)
            .Select(n => new HistoryPart { Id = $"s{n}", Kind = HistoryPartKind.Response, Text = $"Reply {n}", At = T0.AddSeconds(n) })] };
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HistoryProtocol.Op, async _ => {
            captured.SetResult();
            await release.Task;
            return new HistoryResult { Turns = [page] };
        });
        var loading = history.LoadNewestAsync();
        try
        {
            await captured.Task.WaitAsync(FakeHost.Patience);
            history.Observe(SaidRef(null, "Reply 51", "r51"));
            history.Observe(SaidRef(null, "Reply 52", "r52"));
            release.SetResult();
            await loading;
            var parts = history.Turns.Single().Parts.Where(p => p.Kind == HistoryPartKind.Response).ToArray();
            Assert.DoesNotContain(parts, p => p.Id == "s1" && p.Text == "Reply 52");
            Assert.Equal(["Reply 51", "Reply 52"], parts.TakeLast(2).Select(p => p.Text));
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false, true)]
    public async Task Replies_received_during_a_page_request_survive_adoption_and_truncation(bool unseenOlder, bool grow, bool textless = false)
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        if (!textless)
        {
            history.Observe(SaidRef(null, "First", "r1"));
            history.Observe(SaidRef(null, "Second", "r2"));
        }
        var page = new HistoryTurn { Id = "t1", At = T0, Parts = [
            new HistoryPart { Id = "b", Kind = HistoryPartKind.Response, Text = "First", At = T0 },
            new HistoryPart { Id = "c", Kind = HistoryPartKind.Response, Text = "Second", At = T0 }] };
        if (textless) { page = page with { Parts = [new HistoryPart { Id = "empty", Kind = HistoryPartKind.Response, At = T0 }] }; }
        if (unseenOlder)
        {
            host.On(HistoryProtocol.Op, _ => new HistoryResult { Turns = [page] });
            await history.LoadNewestAsync();
            page = page with { Parts = [new HistoryPart { Id = "a", Kind = HistoryPartKind.Response, Text = "Done.", At = T0 }, .. page.Parts] };
        }
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HistoryProtocol.Op, async _ => {
            captured.SetResult();
            await release.Task;
            return new HistoryResult { Turns = [page] };
        });
        var loading = history.LoadNewestAsync();
        try
        {
            await captured.Task.WaitAsync(FakeHost.Patience);
            history.Observe(SaidRef(null, textless ? "First" : grow ? "Second grows" : unseenOlder ? "Done." : "Second", textless ? "r1" : grow ? "r2" : "r3"));
            release.SetResult();
            await loading;
            if (textless)
            {
                host.On(HistoryProtocol.Op, _ => new HistoryResult { Turns = [page with { Parts = [new HistoryPart { Id = "a", Kind = HistoryPartKind.Response, Text = "First", At = T0 }] }] });
                await history.LoadNewestAsync();
                Assert.Equal(["First"], Replies(history));
                return;
            }
            Assert.Equal(grow ? ["First", "Second grows"] : unseenOlder ? ["Done.", "First", "Second", "Done."] : ["First", "Second", "Second"], Replies(history));
            var update = SaidRef(null, grow ? "Cut" : "Done. More.", grow ? "r2" : "r3");
            history.Observe(update with { Activity = update.Activity with { ResponseTruncated = grow } });
            if (grow) { Assert.Equal(["First", "Second grows"], Replies(history)); }
            if (unseenOlder) { Assert.Equal("Done.", history.Turns.Single().Parts.Single(p => p.Id == "a").Text); }
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Page_adoption_aligns_only_unambiguous_replies_when_the_earlier_stored_reply_was_not_held(bool ambiguous)
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(SaidRef(null, ambiguous ? "Done." : "First", "r1"));
        history.Observe(SaidRef(null, "Done.", "r2"));
        host.On(HistoryProtocol.Op, _ => new HistoryResult { Turns = [new HistoryTurn { Id = "t1", At = T0, Parts = [
            new HistoryPart { Id = "a", Kind = HistoryPartKind.Response, Text = "Done.", At = T0 },
            new HistoryPart { Id = "b", Kind = HistoryPartKind.Response, Text = ambiguous ? "Done." : "First", At = T0 },
            new HistoryPart { Id = "c", Kind = HistoryPartKind.Response, Text = "Done.", At = T0 }] }] });
        await history.LoadNewestAsync();
        history.Observe(SaidRef(null, "Done. More.", "r2"));
        Assert.Equal(ambiguous ? ["Done.", "Done.", "Done.", "Done.", "Done. More."] : ["Done.", "First", "Done. More."], Replies(history));
        Assert.Equal("Done.", history.Turns.Single().Parts.Single(p => p.Id == "a").Text);
        if (ambiguous) { Assert.Equal("Done.", history.Turns.Single().Parts.Single(p => p.Id == "c").Text); }
    }

    [Fact]
    public async Task The_same_id_updates_one_part()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(Said("a", "one"));
        history.Observe(Said("a", "one two"));
        Assert.Equal(["one two"], Replies(history));
    }

    [Fact]
    public async Task An_id_less_reply_then_an_identified_one_keeps_both_and_a_second_id_less_reply_after_that_is_a_third_part()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(Said(null, "First reply."));
        history.Observe(Said("b", "Second reply."));
        Assert.Equal(["First reply.", "Second reply."], Replies(history));
        history.Observe(Said(null, "Third reply."));
        Assert.Equal(["First reply.", "Second reply.", "Third reply."], Replies(history));
        Assert.Equal(3, history.Turns.Single().Parts.Select(p => p.Id).Distinct().Count());
    }
    [Fact]
    public async Task An_id_less_restatement_of_the_last_reply_is_that_reply_not_a_new_part()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(Said("a", "Same words."));
        history.Observe(Said(null, "Same words."));
        Assert.Equal(["Same words."], Replies(history));
        Assert.Equal(["a"], history.Turns.Single().Parts.Where(p => p.Kind == HistoryPartKind.Response).Select(p => p.Id));
    }

    [Fact]
    public async Task A_stored_page_replaces_an_id_less_live_part_once_it_says_the_same_words_without_duplicating_it()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(Said("a", "First reply."));
        history.Observe(Said(null, "Second reply."));
        Assert.Equal(2, history.Turns.Single().Parts.Count(p => p.Kind == HistoryPartKind.Response));
        host.On(HistoryProtocol.Op, (JsonElement d) => new HistoryResult
        {
            Turns = [new HistoryTurn { Id = "t1", At = T0, Prompt = new HistoryPrompt { Text = "Question" }, Parts = [
                new HistoryPart { Id = "a", Kind = HistoryPartKind.Response, Text = "First reply.", At = T0 },
                new HistoryPart { Id = "b", Kind = HistoryPartKind.Response, Text = "Second reply.", At = T0.AddSeconds(1) }] }],
            Start = new HistoryStart { At = T0 },
        });
        await history.LoadNewestAsync();
        Assert.Equal(["a", "b"], history.Turns.Single(t => t.Id == "t1").Parts.Where(p => p.Kind == HistoryPartKind.Response).Select(p => p.Id));
        Assert.Equal(["First reply.", "Second reply."], Replies(history));
    }

    [Fact]
    public async Task A_stored_page_keeps_an_id_less_live_part_its_words_are_not_in()
    {
        await using var host = Serving(() => 0);
        var history = await OpenAsync(host);
        history.Observe(Said("a", "First reply."));
        history.Observe(Said(null, "Second reply, not stored yet."));
        host.On(HistoryProtocol.Op, (JsonElement d) => new HistoryResult
        {
            Turns = [new HistoryTurn { Id = "t1", At = T0, Prompt = new HistoryPrompt { Text = "Question" }, Parts = [
                new HistoryPart { Id = "a", Kind = HistoryPartKind.Response, Text = "First reply.", At = T0 }] }],
            Start = new HistoryStart { At = T0 },
        });
        await history.LoadNewestAsync();
        Assert.Equal(["First reply.", "Second reply, not stored yet."], Replies(history));
    }
    [Fact]
    public async Task Codex_live_revisions_after_history_replace_the_same_part_without_accepting_stale_snapshots()
    {
        await using var host = Serving(() => 0);
        host.Start();
        await using var connection = host.Connect();
        await connection.WhenConnectedAsync().WaitAsync(FakeHost.Patience);
        var partial = Snapshot("owner", "Question", "Partial answer", "owner") with { Agent = AgentKind.Codex };
        partial = partial with { Activity = partial.Activity with { ResponseId = "answer" } };
        var card = Card(connection, partial);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _ = card.Stored;
            host.On(HistoryProtocol.Op, _ => new HistoryResult
            {
                Turns = [new HistoryTurn { Id = "owner", At = T0, Parts = [
                    new HistoryPart { Id = "answer", Kind = HistoryPartKind.Response, Text = "Partial answer", At = T0 }] }],
            });
            await card.Stored!.LoadNewestAsync();
            var complete = partial with { UpdatedAt = T0.AddSeconds(2), Activity = partial.Activity with { Response = "Complete answer" } };
            card.Update(complete);
            Assert.Equal("Complete answer", card.Response);
            card.Update(partial with { UpdatedAt = T0.AddSeconds(1) });
            Assert.Equal("Complete answer", card.Response);
            card.Update(complete with { UpdatedAt = T0.AddSeconds(3), Activity = complete.Activity with { Response = "Cut", ResponseTruncated = true } });
            Assert.Equal("Complete answer", card.Response);
            Assert.Equal("answer", Assert.Single(card.Stored.Turns.Single().Parts).Id);
            host.OnAsync(HistoryProtocol.Op, async _ =>
            {
                captured.SetResult();
                await release.Task;
                return new HistoryResult { Turns = [new HistoryTurn { Id = "owner", At = T0, Parts = [
                    new HistoryPart { Id = "answer", Kind = HistoryPartKind.Response, Text = "Partial answer", At = T0 }] }] };
            });
            var loading = card.Stored.LoadNewestAsync();
            await captured.Task.WaitAsync(FakeHost.Patience);
            card.Update(complete with { UpdatedAt = T0.AddSeconds(4), Activity = complete.Activity with { Response = "Complete revised answer" } });
            release.SetResult();
            await loading;
            Assert.Equal("Complete revised answer", card.Response);
        }
        finally { release.TrySetResult(); card.Detach(); }
    }

    [Fact]
    public async Task Finished_history_parts_replace_live_slots_by_identity_including_an_answer_present_when_opening()
    {
        await using var host = Serving(() => 0);
        host.Start();
        await using var connection = host.Connect();
        await connection.WhenConnectedAsync().WaitAsync(FakeHost.Patience);
        var first = Snapshot("owner", "Question", "Same answer", "owner");
        first = first with { Activity = first.Activity with { ResponseId = "first" } };
        var card = Card(connection, first);
        try
        {
            _ = card.Stored;
            card.Update(first with { Activity = first.Activity with { ResponseId = "second" } });
            var parts = new[] { "first", "second" }.Select(id => new HistoryPart
            {
                Id = id, Kind = HistoryPartKind.Response, Text = "Same answer", At = T0,
            }).ToArray();
            host.On(HistoryProtocol.Op, (JsonElement _) => new HistoryResult
            {
                Turns = [new HistoryTurn { Id = "owner", At = T0, Parts = parts }],
            });
            await card.Stored!.LoadNewestAsync();
            card.Update(card.Session);
            Assert.Equal("Same answer\n\nSame answer", card.Response);
            Assert.Equal(["first", "second"], card.Stored.Turns.Single().Parts.Select(p => p.Id));
            Assert.All(card.Stored.Turns.Single().Parts, p => Assert.Equal(T0, p.At));
            card.Update(card.Session with { Activity = card.Session.Activity with { Response = "Stale partial", ResponseTruncated = true } });
            Assert.Equal("Same answer\n\nSame answer", card.Response);
            host.On(HistoryProtocol.Op, (JsonElement _) => new HistoryResult
            {
                Turns = [new HistoryTurn { Id = "owner", At = T0, Parts = [parts[0]] }],
            });
            await card.Stored.LoadNewestAsync();
            Assert.Equal("Same answer\n\nSame answer", card.Response);
        }
        finally { card.Detach(); }
    }

    [Fact]
    public async Task Codex_accepted_truncated_revisions_reject_older_snapshots()
    {
        await using var connection = HostConnection.ForProfile("not-connected", new LockedDispatcher());
        var initial = Snapshot("owner", "Question", "Partial old", "owner", 1) with { Agent = AgentKind.Codex };
        initial = initial with { Activity = initial.Activity with { ResponseId = "answer", ResponseTruncated = true } };
        var card = Card(connection, initial);
        try
        {
            _ = card.Stored;
            card.Update(initial with { UpdatedAt = T0.AddSeconds(2), Activity = initial.Activity with { Response = "Partial new" } });
            Assert.Equal("Partial new", card.Stored!.Turns.Single().Parts.Single().Text);
            card.Update(initial);
            Assert.Equal("Partial new", card.Stored.Turns.Single().Parts.Single().Text);
        }
        finally { card.Detach(); }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    public async Task Codex_delayed_pages_preserve_each_revised_item_even_when_the_last_item_is_unchanged(bool reviseSecond, bool budget, bool completeFirst)
    {
        await using var host = Serving(() => 0);
        host.Start();
        await using var connection = host.Connect();
        await connection.WhenConnectedAsync().WaitAsync(FakeHost.Patience);
        Session Say(string id, string text, int seconds) => Snapshot("owner", "Question", text, "owner", seconds) with
        { Agent = AgentKind.Codex, Activity = new Activity { Turn = "owner", ResponseTurn = "owner", ResponseId = id, Response = text,
            ResponseTruncated = completeFirst && id == "first" && seconds < 2 } };
        var card = Card(connection, Say("first", "First old", 0));
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var page = new HistoryResult { Turns = [new HistoryTurn { Id = "owner", At = T0, Parts = [
            new HistoryPart { Id = "first", Kind = HistoryPartKind.Response, At = T0, Text = "First old", Truncated = completeFirst ? true : null },
            new HistoryPart { Id = "second", Kind = HistoryPartKind.Response, At = T0, Text = "Second old" }] }] };
        try
        {
            _ = card.Stored;
            card.Update(Say("second", "Second old", 1));
            host.On(HistoryProtocol.Op, _ => page);
            await card.Stored!.LoadNewestAsync();
            var historyTurn = page.Turns!.Single();
            var delayed = budget ? page with { Turns = [historyTurn with { Parts = [historyTurn.Parts[1]], Truncated = true, PartsMore = 1 }] } : page;
            host.OnAsync(HistoryProtocol.Op, async _ => { captured.SetResult(); await release.Task; return delayed; });
            var loading = card.Stored.LoadNewestAsync();
            await captured.Task.WaitAsync(FakeHost.Patience);
            card.Update(Say("first", completeFirst ? "First old" : "First new", 2));
            card.Update(Say("second", reviseSecond ? "Second new" : "Second old", 3));
            release.SetResult();
            await loading;
            Assert.Equal([completeFirst ? "First old" : "First new", reviseSecond ? "Second new" : "Second old"], card.Stored.Turns.Single().Parts.Select(p => p.Text));
            Assert.Equal(["first", "second"], card.Stored.Turns.Single().Parts.Select(p => p.Id));
            Assert.All(card.Stored.Turns.Single().Parts, p => Assert.False(p.Truncated == true));
        }
        finally { release.TrySetResult(); card.Detach(); }
    }

    [Fact]
    public async Task A_notification_turn_that_ran_before_the_owners_queued_answer_leaves_each_reply_under_its_own_prompt()
    {
        await using var connection = HostConnection.ForProfile("not-connected", new LockedDispatcher());
        var answer = new string('a', 800);
        var card = Card(connection, Snapshot("owner", "Owner question"));
        try
        {
            card.Update(Snapshot("owner", "Owner question", answer, "owner"));
            card.Update(Snapshot("schedule", "Scheduled check", answer, "owner", 3, UserMessageFrom.Schedule));
            card.Update(Snapshot("schedule", "Scheduled check", "Scheduled reply", "schedule", 4, UserMessageFrom.Schedule));
            var scheduled = Snapshot("schedule", "Scheduled check", "Scheduled reply", "schedule", 8, UserMessageFrom.Schedule);
            card.Update(scheduled with { Activity = scheduled.Activity with { Notice = Notice("notice", "Notification reply", 8) } });
            card.Update(scheduled with { Activity = scheduled.Activity with { Notice = Notice("notice", "Notification reply", 8) with { Prompt = null, Parts = [], Truncated = true } } });
            Assert.Equal("Notification reply", Assert.Single(card.Stored!.Turns.Single(t => t.Id == "notice").Parts).Text);
            var followup = Snapshot("followup", "Next question", "Fourth reply", "followup", 10);
            card.Update(followup with { Activity = followup.Activity with { Notice = Notice("notice", "Notification reply", 8) } });

            var rows = HistoryDraw.Rows(card.Stored!.Turns, null);
            Assert.Equal(["owner", "schedule", "notice", "followup"], rows.Select(r => r.Id));
            Assert.Equal([answer, "Scheduled reply", "Notification reply", "Fourth reply"], rows.Select(r => Assert.Single(r.Blocks).Text));
            Assert.Equal("Owner question", rows[0].Prompt);
            Assert.False(rows[1].Disclosure!.Open);
            Assert.False(rows[2].Disclosure!.Open);
        }
        finally { card.Detach(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_notification_reply_stays_with_its_turn_while_the_owner_is_queued_and_after_the_owner_is_answered(bool opening)
    {
        await using var connection = HostConnection.ForProfile("not-connected", new LockedDispatcher());
        var earlier = Snapshot("earlier", "Earlier question", "Earlier answer", "earlier");
        var notification = Notice("notice", "Notification reply", 1);
        var queued = Snapshot("owner", "Owner question", "Earlier answer", "earlier", 3);
        queued = queued with { Activity = queued.Activity with { Notice = notification } };
        var card = Card(connection, opening ? queued : earlier);
        try
        {
            if (!opening)
            {
                card.Update(earlier with { Activity = earlier.Activity with { Notice = notification } });
                Assert.False(card.HasVoice);
                Assert.False(card.HasUserMessage);
                Assert.Empty(card.UserMessage);
                Assert.Equal(["earlier", "notice"], HistoryDraw.Rows(card.Stored!.Turns, card.UserMessage, liveTurn: card.LiveTurn).Select(r => r.Id));
                card.Update(queued);
            }
            var notice = HistoryDraw.Rows(card.Stored!.Turns, card.UserMessage, liveTurn: card.LiveTurn)[1];
            Assert.Equal("notice", notice.Id);
            Assert.Equal("Notification reply", Assert.Single(notice.Blocks).Text);
            Assert.False(card.HasVoice);
            Assert.Empty(card.Stored.Turns.Single(t => t.Id == "owner").Parts);

            card.Update(Snapshot("owner", "Owner question", "Owner answer", "owner", 2));
            Assert.True(card.HasVoice);
            Assert.Equal("Owner answer", card.Response);
            Assert.Equal("Notification reply", HistoryDraw.Rows(card.Stored.Turns, card.UserMessage, liveTurn: card.LiveTurn)[1].Blocks[0].Text);
        }
        finally { card.Detach(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Category", "Network")]
    public async Task A_delayed_page_preserves_newer_live_words_but_not_budget_only_metadata(bool empty, bool budget)
    {
        await using var host = Serving(() => 0);
        host.Start();
        await using var connection = host.Connect();
        await connection.WhenConnectedAsync().WaitAsync(FakeHost.Patience);
        var original = Snapshot("owner", "Owner question", "Old", "owner");
        if (budget) { original = original with { Activity = original.Activity with { Notice = Notice("notice", "Old", 0) } }; }
        var card = Card(connection, original);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = Notice(budget ? "notice" : "owner", budget ? "New from history" : "Old", 0) with { Kind = budget ? TurnKind.Notification : TurnKind.User, Prompt = null };
        var page = new HistoryResult { Turns = [empty ? old with { Parts = [] } : old] };
        host.OnAsync(HistoryProtocol.Op, async _ => { captured.SetResult(); await release.Task; return page; });
        try
        {
            var loading = card.Stored!.LoadNewestAsync();
            await captured.Task.WaitAsync(FakeHost.Patience);
            if (budget) { card.Update(original with { Activity = original.Activity with { Notice = original.Activity.Notice! with { Prompt = null, Parts = [], Truncated = true } } }); }
            else
            {
                card.Update(Snapshot("owner", "Owner question", "Complete newer answer", "owner", 2));
                card.Update(Snapshot("queued", "Next question", "Complete newer answer", "owner", 3));
            }
            release.SetResult();
            await loading;
            var row = HistoryDraw.Rows(card.Stored.Turns, card.UserMessage).Single(r => r.Id == old.Id);
            var expected = budget ? "New from history" : "Complete newer answer";
            Assert.Equal(expected, Assert.Single(row.Blocks).Text);
            if (!budget) { Assert.Equal("Owner question", row.Prompt); Assert.Null(row.Reply); }
            host.On(HistoryProtocol.Op, _ => new HistoryResult { Turns = [Notice(old.Id, expected, 0) with { Kind = old.Kind, Prompt = new HistoryPrompt { Text = budget ? "Command finished" : "Owner question", From = budget ? UserMessageFrom.Notification : null } }] });
            await card.Stored.LoadNewestAsync();
            Assert.Equal(T0.AddSeconds(1), HistoryDraw.Rows(card.Stored.Turns, card.UserMessage).Single(r => r.Id == old.Id).Reply!.At);
        }
        finally { release.TrySetResult(); card.Detach(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_empty_or_delegate_only_snapshot_does_not_clear_a_held_main_agent_reply(bool delegated)
    {
        await using var connection = HostConnection.ForProfile("not-connected", new LockedDispatcher());
        var card = Card(connection, Snapshot("owner", "Owner question", "Owner answer", "owner"));
        try
        {
            var next = Snapshot("owner", "Owner question", delegated ? "Delegate text" : null, "owner");
            card.Update(next with { Activity = next.Activity with { Source = delegated ? new ActivitySource { Response = "worker" } : null } });
            Assert.Equal("Owner answer", Assert.Single(HistoryDraw.Rows(card.Stored!.Turns, null)).Blocks[0].Text);
            Assert.Equal("Owner answer", card.Response);
            Assert.True(card.HasVoice);
            var row = Assert.Single(HistoryDraw.Rows(card.Stored.Turns, null));
            Assert.Null(row.PromptUnder);
            Assert.Null(row.Reply);
        }
        finally { card.Detach(); }
    }

    [Theory]
    [InlineData(UserMessageFrom.Person)]
    [InlineData(UserMessageFrom.Schedule)]
    public async Task A_budget_trimmed_live_prompt_stays_visible_with_its_original_origin(UserMessageFrom from)
    {
        await using var connection = HostConnection.ForProfile("not-connected", new LockedDispatcher());
        var original = Snapshot("owner", "Original prompt", "Owner answer", "owner", from: from);
        var card = Card(connection, original);
        try
        {
            card.Update(original with { Activity = original.Activity with { UserMessage = null } });
            Assert.Equal("Original prompt", card.UserMessage);
            Assert.Equal(from == UserMessageFrom.Person, card.HasUserMessage);
            Assert.Equal(from == UserMessageFrom.Schedule, card.HasPrompt);
        }
        finally { card.Detach(); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_reply_loaded_from_history_refreshes_the_live_response_without_another_session_update()
    {
        await using var host = Serving(() => 0);
        host.Start();
        await using var connection = host.Connect();
        await connection.WhenConnectedAsync().WaitAsync(FakeHost.Patience);
        var card = Card(connection, Snapshot("owner", "Owner question", answered: "owner"));
        try
        {
            card.Update(card.Session with { Activity = card.Session.Activity with { Notice = Notice("notice", "Notice reply", 0) } });
            var rendered = "";
            card.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(card.Response)) { rendered = card.Response; }
            };
            host.On(HistoryProtocol.Op, _ => new HistoryResult
            {
                Turns = [Notice("notice", "Notice reply", 0), new HistoryTurn
                {
                    Id = "owner", At = T0, Prompt = new HistoryPrompt { Text = "Owner question" },
                    Parts = [new HistoryPart { Id = "answer", At = T0, Kind = HistoryPartKind.Response, Text = "Stored answer" }],
                }],
            });
            await card.Stored!.LoadNewestAsync();
            Assert.Equal("Stored answer", rendered);
            Assert.True(card.HasVoice);
        }
        finally { card.Detach(); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Five_turns_the_live_session_said_in_ten_seconds_stay_five_entries_after_the_page_that_has_them()
    {
        var count = 25;
        await using var host = Serving(() => count);
        var history = await OpenAsync(host);
        await history.LoadNewestAsync();

        for (var n = 26; n <= 30; n++) { Assert.True(history.AddLive(Turn(n))); }
        Assert.Equal(Enumerable.Range(6, 25), Numbers(history));
        count = 30;
        await history.LoadNewestAsync();

        Assert.Equal(Enumerable.Range(6, 25), Numbers(history));
        Assert.All(history.Turns, t => Assert.Equal($"ok {t.Id[1..]}", t.Prompt!.Text));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Live_turns_the_host_page_has_not_reached_stay_after_it_and_in_order()
    {
        var count = 25;
        await using var host = Serving(() => count);
        var history = await OpenAsync(host);
        for (var n = 28; n <= 30; n++) { history.AddLive(Turn(n)); }

        await history.LoadNewestAsync();

        Assert.Equal([.. Enumerable.Range(6, 20), 28, 29, 30], Numbers(history));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_turn_the_live_session_skipped_is_put_in_its_place_by_the_next_page()
    {
        var count = 25;
        await using var host = Serving(() => count);
        var history = await OpenAsync(host);
        await history.LoadNewestAsync();
        history.AddLive(Turn(28));

        count = 28;
        await history.LoadNewestAsync();

        Assert.Equal(Enumerable.Range(6, 23), Numbers(history));
    }

    // #4581: a turn's replies (one after a notice the agent woke to, which is no prompt) stay apart in the
    // live exchange as on the PWA, each earlier one ended by the time it was sent, where they ran together.
    [Fact]
    [Trait("Category", "Network")]
    public async Task The_live_turns_replies_are_kept_apart_each_earlier_one_ended_by_its_time()
    {
        await using var host = Serving(() => 0);
        host.Start();
        await using var connection = host.Connect();
        await connection.WhenConnectedAsync().WaitAsync(FakeHost.Patience);
        var live = Snapshot("owner", "Question", "Here is where things stand.", "owner");
        live = live with { Activity = live.Activity with { ResponseId = "second" } };
        var card = Card(connection, live);
        try
        {
            _ = card.Stored;
            host.On(HistoryProtocol.Op, (JsonElement _) => new HistoryResult
            {
                Turns = [new HistoryTurn { Id = "owner", At = T0, Parts = [
                    new HistoryPart { Id = "first", Kind = HistoryPartKind.Response, Text = "The watcher is running again.", At = T0.AddSeconds(1) },
                    new HistoryPart { Id = "second", Kind = HistoryPartKind.Response, Text = "Here is where things stand.", At = T0.AddMinutes(5) }] }],
            });
            await card.Stored!.LoadNewestAsync();
            card.Update(card.Session);
            Assert.Equal("The watcher is running again.\n\nHere is where things stand.", card.Response);
            Assert.Equal([("The watcher is running again.", (DateTimeOffset?)T0.AddSeconds(1)), ("Here is where things stand.", T0.AddMinutes(5))], card.Replies);

            var clock = new MessageClock(T0.AddMinutes(6), TimeZoneInfo.Utc, System.Globalization.CultureInfo.InvariantCulture);
            var drawn = ConversationBlocks.Replies([.. card.Replies.Select(r => MarkdownModel.Parse(r.Text))], [.. card.Replies.Select(r => r.At)], clock);
            Assert.Equal(["The watcher is running again.", clock.Stamp(T0.AddSeconds(1)).Exact, "Here is where things stand."], drawn.Select(ConversationBlocks.TextOf));
            Assert.Equal(T0.AddSeconds(1), Assert.IsType<MdReplyEnd>(drawn[1]).Stamp?.At);
            Assert.True(ConversationBlocks.Same(drawn[1], ConversationBlocks.Replies([[], []], [T0.AddSeconds(1), null], MessageClock.Local)[0]));
            Assert.Equal(["Only reply."], ConversationBlocks.Replies([MarkdownModel.Parse("Only reply.")], [null], clock).Select(ConversationBlocks.TextOf));
        }
        finally { card.Detach(); }
    }

    // #4581: a reply part held with no time yet (a provisional one) has none, never the year 1 drawn as its time.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_live_reply_with_no_time_yet_has_none()
    {
        await using var host = Serving(() => 0);
        host.Start();
        await using var connection = host.Connect();
        await connection.WhenConnectedAsync().WaitAsync(FakeHost.Patience);
        var live = Snapshot("owner", "Question", "Second.", "owner");
        live = live with { Activity = live.Activity with { ResponseId = "second" } };
        var card = Card(connection, live);
        try
        {
            _ = card.Stored;
            host.On(HistoryProtocol.Op, (JsonElement _) => new HistoryResult
            {
                Turns = [new HistoryTurn { Id = "owner", At = T0, Parts = [
                    new HistoryPart { Id = "first", Kind = HistoryPartKind.Response, Text = "First.", At = default },
                    new HistoryPart { Id = "second", Kind = HistoryPartKind.Response, Text = "Second.", At = T0.AddMinutes(5) }] }],
            });
            await card.Stored!.LoadNewestAsync();
            card.Update(card.Session);
            Assert.Equal([("First.", (DateTimeOffset?)null), ("Second.", T0.AddMinutes(5))], card.Replies);
        }
        finally { card.Detach(); }
    }
}
