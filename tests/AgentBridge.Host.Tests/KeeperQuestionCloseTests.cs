using Xunit;

// The keeper tells the host when a question closes: only the connection whose host said it takes that and answered the question's open
// `recorded`, never before that answer, once, and tried again only while that connection is the one the session is named on.
[Collection(KeeperQuestionAlone.Name)]
public sealed class KeeperQuestionCloseTests
{
    static readonly AgentBridge.Inbox.Contract.AskedQuestion Asks = KeeperQuestionContentTests.Form();
    static string Close(Guid question) => QuestionKeeper.Five(question)[..^1] + ""","closed":true}""";

    [Theory]
    [InlineData("question-closed")]
    [InlineData("question-resolved")]
    public async Task A_recorded_question_that_closes_or_resolves_is_closed_once_with_its_five_members_and_the_flag(string how)
    {
        var host = new QuestionHost();
        using var keeper = await QuestionKeeper.On(host);
        var (question, bare) = (keeper.Open(Asks), keeper.Open());
        await keeper.Settled();
        keeper.Say(how, question);
        keeper.Say(how, bare);
        keeper.Say(how, question); // said twice: nothing is open to close
        await keeper.Settled();
        Assert.Equal($$"""{"request":"11111111-1111-1111-1111-111111111111","session":"sess_1","question":"{{question:D}}","epoch":"33333333-3333-3333-3333-333333333333","turn":"turn-1","closed":true}""",
            Assert.Single(host.About(question)[1..]));
        Assert.Equal(Close(bare), Assert.Single(host.About(bare)[1..]));
        // A later host is not told again of a close this one answered.
        var later = new QuestionHost();
        await keeper.Name(later);
        Assert.Equal((0, 0), (later.About(question).Length, later.About(bare).Length));
    }

    [Theory]
    [InlineData("""{"result":"committed"}""")]
    [InlineData("""{"result":"committed","questionContent":"true"}""")]
    [InlineData("""{"result":"committed","questionContent":1}""")]
    public async Task A_host_that_did_not_say_it_takes_content_is_sent_nothing_when_a_question_closes(string ack)
    {
        var host = new QuestionHost();
        using var keeper = await QuestionKeeper.On(host, ack);
        var question = keeper.Open(Asks);
        await keeper.Settled();
        keeper.Say("question-closed", question);
        await keeper.Settled();
        Assert.Equal([QuestionKeeper.Five(question)], host.About(question));
    }

    [Fact]
    public async Task A_question_that_closes_while_its_open_is_still_being_tried_stops_the_trying_and_is_sent_nothing()
    {
        var host = new QuestionHost { Fails = true };
        using var keeper = await QuestionKeeper.On(host);
        var question = keeper.Open(Asks);
        await QuestionKeeper.Until(() => keeper.Log.Length > 0);
        keeper.Say("question-closed", question);
        await keeper.Consumed(); // the close has stopped the trying before the host comes back
        host.Fails = false;
        await keeper.Settled();
        await Task.Delay(50); // several of the 10 ms tries the open would have made
        Assert.Empty(host.About(question));
    }

    [Theory]
    [InlineData(QuestionKeeper.Takes, 2), InlineData("""{"result":"committed"}""", 1)]
    public async Task A_close_never_goes_before_its_open_is_answered_and_follows_an_open_that_was_on_its_way_only_to_a_host_that_takes_closes(string ack, int sent)
    {
        var host = new QuestionHost { Hold = new() };
        using var keeper = await QuestionKeeper.On(host, ack);
        var question = keeper.Open(Asks);
        await QuestionKeeper.Until(() => host.About(question).Length == 1);
        keeper.Say("question-closed", question);
        await Task.Delay(50);
        Assert.Single(host.About(question)); // the open is with the host and unanswered: no close yet
        var held = host.Hold!;
        host.Hold = null;
        held.SetResult();
        await QuestionKeeper.Until(() => host.About(question).Length == sent);
        await Task.Delay(50);
        Assert.Equal(sent == 2 ? [Close(question)] : [], host.About(question)[1..]);
    }

    [Fact]
    public async Task A_close_that_fails_is_tried_again_until_the_host_answers_it_and_then_not_again()
    {
        var host = new QuestionHost();
        using var keeper = await QuestionKeeper.On(host);
        var question = keeper.Open(Asks);
        await keeper.Settled();
        host.Fails = true;
        keeper.Say("question-resolved", question);
        await QuestionKeeper.Until(() => keeper.Log.Count(line => line == "keeper: a form's close could not be reported to the host yet (IOException); retrying") >= 2);
        host.Fails = false;
        await QuestionKeeper.Until(() => host.About(question).Length == 2);
        await Task.Delay(50);
        Assert.Equal(Close(question), Assert.Single(host.About(question)[1..]));
        // And a close still being tried goes no further once the keeper stops.
        var last = keeper.Open(Asks);
        await keeper.Settled();
        host.Fails = true;
        keeper.Say("question-closed", last);
        await QuestionKeeper.Until(() => keeper.Log.Length > 2);
        keeper.Dispose();
        await Task.Delay(50);
        var said = keeper.Log.Length;
        await Task.Delay(50);
        Assert.Equal(said, keeper.Log.Length);
    }

    [Fact]
    public async Task A_close_is_owed_only_to_the_connection_that_recorded_the_open_so_a_reconnect_drops_it_and_closes_nothing_it_did_not_record()
    {
        var (first, second, rolledBack) = (new QuestionHost(), new QuestionHost(), new QuestionHost());
        using var keeper = await QuestionKeeper.On(first);
        var (unconfirmed, replayed, refused) = (keeper.Open(Asks), keeper.Open(Asks), keeper.Open(Asks));
        await keeper.Settled();
        first.Fails = true;
        keeper.Say("question-closed", unconfirmed);
        await QuestionKeeper.Until(() => keeper.Log.Length > 0);
        // The session is named on another connection, perhaps another host process: the close owed to the first is dropped, not sent on.
        second.Fails = true;
        await Assert.ThrowsAsync<IOException>(() => keeper.Name(second));
        keeper.Current = new QuestionHost(); // somewhere for Settled's marker to go while both are away
        keeper.Say("question-closed", refused); // closed while the new host has recorded nothing: dropped
        await keeper.Settled();
        second.Fails = first.Fails = false;
        await keeper.Name(second);
        keeper.Say("question-closed", replayed); // recorded again by this host: closed on it
        await keeper.Settled();
        await Task.Delay(50);
        Assert.Equal((1, 0, 1, 0), (first.About(unconfirmed).Length, second.About(unconfirmed).Length, first.About(refused).Length, second.About(refused).Length));
        Assert.Equal([first.About(replayed)[0], Close(replayed)], second.About(replayed));
        // A host that no longer says it takes closes (a rollback) is sent none, though the host before recorded the open.
        var (open, owed) = (keeper.Open(), keeper.Open());
        await keeper.Settled();
        second.Fails = true;
        keeper.Say("question-closed", owed); // being tried on the host that recorded it when the rollback is named
        await QuestionKeeper.Until(() => keeper.Log.Count(line => line.Contains("close could not be reported")) > 1);
        // second stays away: a retry that got through before the rollback is named would send the owed close regardless.
        await keeper.Name(rolledBack, """{"result":"committed"}""");
        keeper.Say("question-closed", open);
        await keeper.Settled();
        await Task.Delay(50);
        Assert.Equal([QuestionKeeper.Five(open), QuestionKeeper.Five(open)], [.. second.About(open), .. rolledBack.About(open)]);
        Assert.Equal((1, 0), (second.About(owed).Length, rolledBack.About(owed).Length));
    }

    [Fact]
    public async Task An_old_connection_answering_its_open_after_a_reconnect_replayed_it_does_not_take_the_close_from_the_new_one()
    {
        var (first, second) = (new QuestionHost { Hold = new() }, new QuestionHost());
        using var keeper = await QuestionKeeper.On(first);
        var question = keeper.Open(Asks);
        await QuestionKeeper.Until(() => first.About(question).Length == 1);
        await keeper.Name(second); // replayed and recorded on the new connection while the old one's answer is still on its way
        var held = first.Hold!;
        first.Hold = null;
        held.SetResult();
        await Task.Delay(50);
        keeper.Say("question-closed", question);
        await QuestionKeeper.Until(() => second.About(question).Length == 2);
        await Task.Delay(50);
        Assert.Equal((1, Close(question)), (first.About(question).Length, second.About(question)[1]));
    }

    [Fact]
    public async Task A_question_whose_open_the_host_refused_is_not_closed_and_a_refused_close_is_logged_once_and_not_sent_again()
    {
        var refusesOpens = new QuestionHost(text => text.Contains("\"asked\"") ? new { result = "refused", reason = "wrong-keeper" } : null);
        using var keeper = await QuestionKeeper.On(refusesOpens);
        var never = keeper.Open(Asks);
        await keeper.Settled();
        keeper.Say("question-closed", never);
        await keeper.Settled();
        Assert.Single(refusesOpens.About(never));

        var refusesCloses = new QuestionHost(text => text.Contains("\"closed\"") ? new { result = "refused", reason = "bad-argument" } : null);
        await keeper.Name(refusesCloses);
        var question = keeper.Open(Asks);
        await keeper.Settled();
        keeper.Say("question-closed", question);
        await keeper.Settled();
        await Task.Delay(50);
        Assert.Equal(Close(question), Assert.Single(refusesCloses.About(question)[1..]));
        Assert.Equal(["keeper: the host refused a form's report (wrong-keeper)", "keeper: the host refused a form's close (bad-argument)"], keeper.Log);
    }

    [Fact]
    public async Task An_adapter_that_cannot_say_what_it_asks_still_closes_its_questions_on_a_host_that_takes_closes_and_on_no_other()
    {
        foreach (var (ack, closes) in new[] { ("""{"result":"committed"}""", 0), (QuestionKeeper.Takes, 1) })
        {
            var host = new QuestionHost();
            using var keeper = await QuestionKeeper.On(host, ack, new PlainAdapter());
            var question = keeper.Open();
            await keeper.Settled();
            keeper.Say("question-closed", question);
            await keeper.Settled();
            Assert.Equal([QuestionKeeper.Five(question), .. Enumerable.Repeat(Close(question), closes)], host.About(question));
        }
    }
}
